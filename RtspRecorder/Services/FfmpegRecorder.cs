using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

public enum RecorderState
{
    Idle,
    Connecting,
    Recording,
    Reconnecting,
    Stopping,
}

/// <summary>
/// Records a stream to disk with FFmpeg's segment muxer. The video is stream-copied (no re-encoding), so CPU use
/// is minimal and the files are a bit-exact copy of what the camera sends, unless a date/time or text overlay
/// is drawn on it (<see cref="RecordingOptions.Overlay"/>), which needs re-encoding: a graphics card's
/// encoder when one works, x264 otherwise. New files start at the requested interval on the next keyframe,
/// with no gap between files. If the connection drops, FFmpeg is restarted automatically with a back-off
/// until <see cref="StopAsync"/> is called.
/// </summary>
public sealed partial class FfmpegRecorder : IDisposable
{
    private readonly string _ffmpegPath;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private string? _currentFile;
    private volatile bool _serverRejectedTcp;
    private volatile bool _runHadKnownError;
    private volatile bool _encoderFailed;
    private volatile bool _namesChange;
    private volatile string? _currentEncoder;

    public FfmpegRecorder(string ffmpegPath)
    {
        _ffmpegPath = ffmpegPath;
    }

    /// <summary>Raised (on a background thread) when FFmpeg opens a new output file.</summary>
    public event Action<string>? SegmentStarted;

    /// <summary>Raised (on a background thread) when FFmpeg has finished writing a file.</summary>
    public event Action<string>? SegmentCompleted;

    public event Action<RecorderState>? StateChanged;

    public event Action<string>? LogMessage;

    public RecorderState State { get; private set; } = RecorderState.Idle;

    /// <summary>Why the last connection attempt failed, in plain words where the cause is recognised.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// The same, but only when the cause is recognised: never one of FFmpeg's own lines, which can have the camera's
    /// address in them (this goes into alerts).
    /// </summary>
    public string? LastCause { get; private set; }

    /// <summary>Added to the names of recordings made in the hour the clock goes through twice (see <see cref="ClockChange"/>).</summary>
    public const string RepeatSuffix = "_repeat";

    /// <summary>The time zone whose clock changes count (the PC's, except in tests).</summary>
    public TimeZoneInfo? Zone { get; init; }

    /// <summary>
    /// The clocks have gone back, or do in a moment: names need the suffix. A little early, as a file started exactly
    /// when they go back would get the name of the one started an hour before.
    /// </summary>
    private bool SecondTimeRound()
    {
        var now = DateTime.UtcNow;
        var zone = Zone ?? TimeZoneInfo.Local;
        return ClockChange.RepeatAt(now, zone) != null || ClockChange.RepeatAt(now + TimeSpan.FromSeconds(3), zone) != null;
    }

    public bool IsRunning => _runTask is { IsCompleted: false };

    public void Start(RecordingOptions options)
    {
        lock (_sync)
        {
            if (IsRunning) throw new InvalidOperationException("The recorder is already running.");
            Directory.CreateDirectory(options.OutputFolder);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _wantedOverlay = _startOverlay = options.Overlay;
            _runTask = Task.Run(() => RunAsync(options, token));
        }
    }

    /// <summary>Asks FFmpeg to finish the current file cleanly and waits for it to exit.</summary>
    public async Task StopAsync()
    {
        Task? task;
        lock (_sync)
        {
            task = _runTask;
            _cts?.Cancel();
        }
        if (task != null) await task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { StopAsync().Wait(TimeSpan.FromSeconds(15)); }
        catch { /* shutting down anyway */ }
        _cts?.Dispose();
    }

    /// <summary>
    /// Builds the FFmpeg command line. <paramref name="useTcp"/> overrides the transport (used by Auto mode);
    /// by default TCP is used unless the options say UDP.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(RecordingOptions o, bool? useTcp = null, string? encoder = null)
    {
        bool tcp = useTcp ?? o.Transport != RtspTransport.Udp;
        var args = new List<string>
        {
            "-hide_banner",
            "-nostats",
            "-loglevel", "info",
        };

        if (o.Url.StartsWith("rtsp", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange([
                "-rtsp_transport", tcp ? "tcp" : "udp",
                // Socket I/O timeout in microseconds: makes FFmpeg exit (and us reconnect) if the camera goes silent.
                "-timeout", "10000000",
            ]);
        }

        args.AddRange(["-i", o.Url, "-map", "0:v:0"]);

        if (o.IncludeAudio)
        {
            // '?' = optional, so cameras without audio still record. Camera audio is often G.711, which MP4
            // can't hold, so it is converted to AAC (cheap); video is always copied untouched.
            args.AddRange(["-map", "0:a:0?", "-c:a", "aac"]);
        }
        else
        {
            args.Add("-an");
        }

        if (o.Overlay?.Filter is { } filter)
        {
            // Drawing on the picture means re-encoding it. Quick Sync wants its own pixel format.
            var enc = encoder ?? SoftwareEncoder;
            args.AddRange(["-vf", enc == "h264_qsv" ? filter + ",format=nv12" : filter]);
            args.AddRange(EncoderArguments(enc));
            // A keyframe every 2 seconds, so new files start on time.
            args.AddRange(["-force_key_frames", "expr:gte(t,n_forced*2)"]);
        }
        else
        {
            args.AddRange(["-c:v", "copy"]);
        }

        args.AddRange(["-f", "segment"]);

        switch (o.Format)
        {
            case ContainerFormat.Mkv:
                args.AddRange(["-segment_format", "matroska"]);
                break;
            case ContainerFormat.Ts:
                args.AddRange(["-segment_format", "mpegts"]);
                break;
            default:
                // Fragmented MP4: every few seconds of video is self-contained on disk, so a file stays
                // playable even if the PC loses power or the app is killed mid-recording.
                args.AddRange([
                    "-segment_format", "mp4",
                    "-segment_format_options", "movflags=+frag_keyframe+empty_moov+default_base_moof",
                ]);
                break;
        }

        // No splitting = one segment of ~10 years.
        double seconds = o.SegmentLength?.TotalSeconds ?? 315_360_000;
        args.AddRange(["-segment_time", seconds.ToString("0.###", CultureInfo.InvariantCulture)]);
        if (o.AlignToClock && o.SegmentLength != null) args.AddRange(["-segment_atclocktime", "1"]);

        args.AddRange([
            "-reset_timestamps", "1",
            "-strftime", "1",
            OutputPattern(o),
        ]);

        return args;
    }

    public static string OutputPattern(RecordingOptions o)
    {
        var folder = o.OutputFolder.Replace("%", "%%");
        var prefix = RecordingOptions.SanitizePrefix(o.FilePrefix);
        return Path.Combine(folder, $"{prefix}_%Y-%m-%d_%H-%M-%S.{RecordingOptions.Extension(o.Format)}");
    }

    // ------------------------------------------------------------------ H.264 encoders (for the overlay)

    public const string SoftwareEncoder = "libx264";

    /// <summary>Hardware encoders tried in Auto mode, best first. Found to work per FFmpeg path, once per app run.</summary>
    private static readonly string[] HardwareEncoders = ["h264_nvenc", "h264_qsv", "h264_amf"];
    private static readonly Dictionary<string, string> WorkingEncoder = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The encoder used by the current recording when it re-encodes, e.g. "h264_qsv".</summary>
    public string? VideoEncoder { get; private set; }

    // Constant-quality settings that give files of roughly the size a typical camera stream already has.
    private static string[] EncoderArguments(string encoder) => encoder switch
    {
        "h264_nvenc" => ["-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "25", "-b:v", "0", "-forced-idr", "1", "-pix_fmt", "yuv420p"],
        "h264_qsv" => ["-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "27", "-forced_idr", "1"],
        "h264_amf" => ["-c:v", "h264_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "23", "-qp_p", "25", "-pix_fmt", "yuv420p"],
        _ => ["-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-pix_fmt", "yuv420p"],
    };

    public static string DescribeEncoder(string encoder) => encoder switch
    {
        "h264_nvenc" => "the NVIDIA graphics card (NVENC)",
        "h264_qsv" => "Intel Quick Sync",
        "h264_amf" => "the AMD graphics card (AMF)",
        _ => "the CPU (x264)",
    };

    private async Task<string> ChooseEncoderAsync(OverlayEncoder preference, CancellationToken ct)
    {
        if (preference == OverlayEncoder.Software) return SoftwareEncoder;
        lock (WorkingEncoder)
        {
            if (WorkingEncoder.TryGetValue(_ffmpegPath, out var known)) return known;
        }

        Log("Checking for a graphics card that can encode the video…");
        foreach (var encoder in HardwareEncoders)
        {
            if (ct.IsCancellationRequested) return SoftwareEncoder;
            if (await EncoderWorksAsync(encoder, ct).ConfigureAwait(false))
            {
                lock (WorkingEncoder) WorkingEncoder[_ffmpegPath] = encoder;
                return encoder;
            }
        }
        if (!ct.IsCancellationRequested)
        {
            lock (WorkingEncoder) WorkingEncoder[_ffmpegPath] = SoftwareEncoder;
        }
        return SoftwareEncoder;
    }

    /// <summary>Encodes a few blank frames with <paramref name="encoder"/> to see whether this PC supports it.</summary>
    private async Task<bool> EncoderWorksAsync(string encoder, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string[] input = ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=25", "-frames:v", "10"];
        foreach (var arg in input) psi.ArgumentList.Add(arg);
        if (encoder == "h264_qsv")
        {
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("format=nv12");
        }
        foreach (var arg in EncoderArguments(encoder)) psi.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-f", "null", "-" }) psi.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(psi);
            if (process == null) return false;
            ChildProcessJob.TryAdd(process);
            _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ running FFmpeg

    private async Task RunAsync(RecordingOptions options, CancellationToken ct)
    {
        int failures = 0;
        // TCP is preferred (no lost packets, works through firewalls). In Auto mode, a server that answers
        // "461 Unsupported transport" (e.g. VLC's built-in RTSP server) is retried straight away over UDP.
        bool useTcp = options.Transport != RtspTransport.Udp;
        try
        {
            string? encoder = null;
            while (!ct.IsCancellationRequested)
            {
                // The overlay as it's set now (it may have changed since the last run); without one the video is copied.
                var overlay = _startOverlay is { ShowsAnything: true } drawing ? drawing : null;
                if (overlay != null && encoder == null)
                {
                    SetState(RecorderState.Connecting);
                    encoder = await ChooseEncoderAsync(options.Encoder, ct).ConfigureAwait(false);
                    Log($"Date/time or text overlay is on, so the video is re-encoded using {DescribeEncoder(encoder)}.");
                }
                VideoEncoder = overlay != null ? encoder : null;

                SetState(failures == 0 ? RecorderState.Connecting : RecorderState.Reconnecting);
                var started = DateTime.UtcNow;
                _serverRejectedTcp = false;
                _runHadKnownError = false;
                _encoderFailed = false;
                _namesChange = false;
                _overlayRestart = false;
                int exitCode = await RunFfmpegOnceAsync(options with { Overlay = overlay }, useTcp, encoder, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                if (_namesChange || _overlayRestart) continue; // (straight away: nothing went wrong)

                if (_serverRejectedTcp && useTcp && options.Transport == RtspTransport.Auto)
                {
                    useTcp = false;
                    LastError = null;
                    Log("The camera doesn't accept RTSP over TCP, so switching to UDP.");
                    continue;
                }

                if (_encoderFailed && encoder != null && encoder != SoftwareEncoder)
                {
                    Log($"Encoding with {DescribeEncoder(encoder)} didn't work, so switching to {DescribeEncoder(SoftwareEncoder)}.");
                    encoder = SoftwareEncoder;
                    VideoEncoder = encoder;
                    lock (WorkingEncoder) WorkingEncoder[_ffmpegPath] = SoftwareEncoder;
                    LastError = null;
                    continue;
                }

                // A run that lasted a while was a working connection, so restart the back-off.
                if (DateTime.UtcNow - started > TimeSpan.FromMinutes(1)) failures = 0;
                failures++;

                var delay = TimeSpan.FromSeconds(Math.Min(30, 2 * failures));
                Log($"FFmpeg stopped unexpectedly (exit code {exitCode}). Reconnecting in {delay.TotalSeconds:0} s…");
                SetState(RecorderState.Reconnecting);
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log("Recorder error: " + ex.Message);
            LastError = ex.Message;
        }
        finally
        {
            SetState(RecorderState.Idle);
        }
    }

    private async Task<int> RunFfmpegOnceAsync(RecordingOptions options, bool useTcp, string? encoder, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        bool again = SecondTimeRound();
        var named = again
            ? options with { FilePrefix = RecordingOptions.SanitizePrefix(options.FilePrefix) + RepeatSuffix }
            : options;
        foreach (var arg in BuildArguments(named, useTcp, encoder)) psi.ArgumentList.Add(arg);
        _currentEncoder = options.Overlay != null ? encoder : null;
        _drawsOverlay = options.Overlay != null;
        _fileOpened = _filtersRebuilt = false;

        Log("Starting: ffmpeg " + RtspUrl.Mask(string.Join(' ', psi.ArgumentList.Select(QuoteForDisplay))));

        using var process = new Process { StartInfo = psi };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) OnStderrLine(e.Data); };
        process.OutputDataReceived += (_, _) => { }; // nothing is written to stdout; just keep the pipe drained

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            LastError = "Could not start FFmpeg: " + ex.Message;
            Log(LastError);
            return -1;
        }

        ChildProcessJob.TryAdd(process);
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        using var ended = new CancellationTokenSource();
        // (One continuous file gets no new names, so nothing can be overwritten and it isn't split.)
        var names = options.SegmentLength != null ? StopWhenNamesChangeAsync(process, again, ended.Token) : Task.CompletedTask;
        var overlay = KeepOverlayAsync(process, options.Overlay, options, ended.Token);
        using (ct.Register(() =>
               {
                   SetState(RecorderState.Stopping);
                   RequestGracefulStop(process);
               }))
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        ended.Cancel();
        await names.ConfigureAwait(false);
        await overlay.ConfigureAwait(false);

        CompleteCurrentSegment();
        int exitCode = process.ExitCode;
        Log($"FFmpeg exited with code {exitCode}.");
        return exitCode;
    }

    /// <summary>
    /// When the clocks go back, and again when the hour that happens twice is over, FFmpeg finishes its file and is
    /// started again with the other kind of names. It misses a few seconds; carrying on would overwrite recordings.
    /// </summary>
    private async Task StopWhenNamesChangeAsync(Process process, bool again, CancellationToken ct)
    {
        try
        {
            while (SecondTimeRound() == again) await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // it ended by itself
        }
        _namesChange = true;
        Log(again
            ? "The hour the clocks went back is over, so new recordings have their usual names again."
            : $"The clocks go back: recordings made in the hour that happens twice get \"{RepeatSuffix}\" in their names, so none is overwritten.");
        RequestGracefulStop(process);
    }

    private void RequestGracefulStop(Process process)
    {
        try
        {
            if (process.HasExited) return;
            // 'q' on stdin makes FFmpeg flush and close the current file properly.
            Type(process, "q");
        }
        catch
        {
            // Pipe already closed; fall through to the kill timer.
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            try
            {
                if (!process.HasExited)
                {
                    Log("FFmpeg did not stop within 10 s; terminating it.");
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process already gone (or disposed).
            }
        });
    }

    private void OnStderrLine(string line)
    {
        if (OnCommandLine(line)) return;
        var masked = RtspUrl.Mask(line);

        var match = OpeningRegex().Match(line);
        if (match.Success)
        {
            var path = match.Groups["path"].Value;
            CompleteCurrentSegment();
            lock (_sync) _currentFile = path;
            LastError = null;
            LastCause = null;
            SetState(RecorderState.Recording);
            SegmentStarted?.Invoke(path);
            _fileOpened = true;
            _overlaySignal.Release(); // (the overlay may have changed since FFmpeg was started)
        }
        else if (_currentEncoder is { } enc && enc != SoftwareEncoder && EncoderErrorRegex().IsMatch(line))
        {
            // The graphics card's encoder refused (driver, resolution, or in use); the next attempt uses x264.
            _encoderFailed = true;
            LastError = "The graphics card couldn't encode the video; switching to the CPU.";
        }
        else if (DescribeKnownError(line) is { } known)
        {
            // Specific causes win over the generic "Error opening input" lines FFmpeg prints after them.
            if (known.Contains("(461)")) _serverRejectedTcp = true;
            LastError = LastCause = known;
            _runHadKnownError = true;
        }
        else if (!_runHadKnownError && ErrorRegex().IsMatch(line))
        {
            LastError = masked.Trim();
        }

        Log(masked);
    }

    /// <summary>Turns FFmpeg's connection errors into advice. Returns null for anything not recognised.</summary>
    public static string? DescribeKnownError(string line)
    {
        if (StatusRegex(461).IsMatch(line) || line.Contains("Unsupported transport", StringComparison.OrdinalIgnoreCase))
            return "The camera doesn't accept RTSP over TCP (461). Set Transport to Auto or UDP.";
        if (StatusRegex(401).IsMatch(line))
            return "The camera rejected the username or password (401).";
        if (StatusRegex(403).IsMatch(line))
            return "The camera refused access to this stream (403).";
        if (StatusRegex(404).IsMatch(line))
            return "The camera has no stream at that address (404). Check the path in the URL.";
        if (line.Contains("resolve hostname", StringComparison.OrdinalIgnoreCase))
            return "Couldn't find a device with that name. Check the address in the URL.";
        // On Windows, FFmpeg prints these socket errors as raw numbers.
        if (line.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) || line.Contains("Error number -107 "))
            return "The camera refused the connection. Check the address and port.";
        if (line.Contains("timed out", StringComparison.OrdinalIgnoreCase) || line.Contains("Error number -138 "))
            return "The camera didn't respond in time. Check that it's on and reachable.";
        if (line.Contains("Error number -110 ") || line.Contains("Error number -118 "))
            return "The camera's network can't be reached from this PC.";
        if (line.Contains("No space left on device", StringComparison.OrdinalIgnoreCase))
            return "There's no space left on the recordings drive.";
        return null;
    }

    private static Regex StatusRegex(int code) => code switch
    {
        461 => Status461Regex(),
        401 => Status401Regex(),
        403 => Status403Regex(),
        _ => Status404Regex(),
    };

    private void CompleteCurrentSegment()
    {
        string? finished;
        lock (_sync)
        {
            finished = _currentFile;
            _currentFile = null;
        }
        if (finished != null) SegmentCompleted?.Invoke(finished);
    }

    private void SetState(RecorderState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    private void Log(string message) => LogMessage?.Invoke(message);

    private static string QuoteForDisplay(string arg) =>
        arg.Length == 0 || arg.Any(char.IsWhiteSpace) ? "\"" + arg + "\"" : arg;

    [GeneratedRegex(@"(failed:|returned)\s*461\b")]
    private static partial Regex Status461Regex();

    [GeneratedRegex(@"(failed:|returned)\s*401\b|Unauthorized", RegexOptions.IgnoreCase)]
    private static partial Regex Status401Regex();

    [GeneratedRegex(@"(failed:|returned)\s*403\b|Forbidden", RegexOptions.IgnoreCase)]
    private static partial Regex Status403Regex();

    [GeneratedRegex(@"(failed:|returned)\s*404\b|404 Not Found", RegexOptions.IgnoreCase)]
    private static partial Regex Status404Regex();

    [GeneratedRegex(@"Error while opening encoder|Could not open encoder|Error initializing output stream|Generic error in an external library|Error submitting video frame|^\[h264_(nvenc|qsv|amf) @[^\]]*\].*(error|fail|not supported|unsupported)", RegexOptions.IgnoreCase)]
    private static partial Regex EncoderErrorRegex();

    [GeneratedRegex(@"Opening '(?<path>.+)' for writing")]
    private static partial Regex OpeningRegex();

    [GeneratedRegex(@"error|invalid|failed|refused|unauthorized|not found|timed out|\b40[134]\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorRegex();
}
