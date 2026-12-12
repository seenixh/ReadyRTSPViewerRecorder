using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;

namespace RtspRecorder.Services.Web;

/// <summary>Where the live picture comes from: the camera's address (with its credentials) and FFmpeg.</summary>
internal sealed record LiveSource(string Url, RtspTransport Transport, string Ffmpeg);

/// <summary>Starting FFmpeg for the web page's streams (killed with the app, like the recorder's).</summary>
internal static class WebFfmpeg
{
    public static Process Start(string ffmpeg, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        var process = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg didn't start.");
        ChildProcessJob.TryAdd(process);
        return process;
    }

    /// <summary>The input part of a camera's command line (same timeouts as the recorder).</summary>
    public static List<string> CameraInput(string url, bool useTcp)
    {
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "warning" };
        if (url.StartsWith("rtsp", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-rtsp_transport", useTcp ? "tcp" : "udp", "-timeout", "10000000"]);
        args.AddRange(["-i", url]);
        return args;
    }

    public static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Already gone.
        }
    }

    /// <summary>The fragmented MP4 that browsers play with Media Source Extensions.</summary>
    public static readonly string[] FragmentedMp4 =
        ["-f", "mp4", "-movflags", "+frag_keyframe+empty_moov+default_base_moof"];
}

/// <summary>
/// The live picture for every browser watching, from one connection to the camera: FFmpeg repackages the camera's
/// video (not re-encoded, so it costs little) as fragmented MP4. A browser that joins gets the start of the
/// stream and the pictures since the last keyframe, so it can show the picture straight away. FFmpeg runs only
/// while someone is watching.
/// </summary>
internal sealed class LiveStream : IDisposable
{
    private static readonly TimeSpan StopWhenUnwatchedFor = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WaitForPicture = TimeSpan.FromSeconds(25);
    private const long MaxCachedBytes = 48L * 1024 * 1024;

    private readonly Func<Task<LiveSource?>> _source;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly List<Client> _clients = [];
    private readonly List<byte[]> _sinceKeyframe = [];
    private readonly Timer _idleTimer;
    private long _cachedBytes;
    private byte[]? _init;
    private string _codecs = "";
    private TaskCompletionSource<bool> _ready = NewReady();
    private CancellationTokenSource? _runCts;
    private Task? _run;
    private DateTime _unwatchedSince = DateTime.MaxValue;
    private volatile string? _error;
    private bool _disposed;

    public LiveStream(Func<Task<LiveSource?>> source, Action<string> log)
    {
        _source = source;
        _log = log;
        _idleTimer = new Timer(_ => StopIfUnwatched(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private sealed class Client
    {
        public readonly Channel<byte[]> Queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(160)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        public bool Attached;
        public bool WaitingForKeyframe;
        public int Skipped;
    }

    public async Task ServeAsync(HttpContext context)
    {
        var client = new Client();
        Task<bool> ready;
        lock (_lock)
        {
            if (_disposed) return;
            _clients.Add(client);
            _unwatchedSince = DateTime.MaxValue;
            EnsureRunning();
            ready = _ready.Task;
        }

        var aborted = context.RequestAborted;
        try
        {
            await Task.WhenAny(ready, Task.Delay(WaitForPicture, aborted)).ConfigureAwait(false);
            if (aborted.IsCancellationRequested) return;
            if (!ready.IsCompleted || !ready.Result)
            {
                await WebServer.WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    _error ?? "The camera's picture didn't arrive in time.").ConfigureAwait(false);
                return;
            }

            string codecs;
            lock (_lock)
            {
                if (_init == null)
                {
                    client.Queue.Writer.TryComplete(); // the stream restarted in the meantime
                }
                else
                {
                    client.Queue.Writer.TryWrite(_init);
                    foreach (var fragment in _sinceKeyframe) client.Queue.Writer.TryWrite(fragment);
                    client.Attached = true;
                }
                codecs = _codecs;
            }

            context.Response.ContentType = "video/mp4";
            context.Response.Headers["X-Codecs"] = codecs;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.StartAsync(aborted).ConfigureAwait(false);
            var body = context.Response.Body;
            await foreach (var chunk in client.Queue.Reader.ReadAllAsync(aborted).ConfigureAwait(false))
            {
                await body.WriteAsync(chunk, aborted).ConfigureAwait(false);
                await body.FlushAsync(aborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The browser left.
        }
        catch (IOException)
        {
            // The connection dropped.
        }
        finally
        {
            lock (_lock)
            {
                _clients.Remove(client);
                if (_clients.Count == 0) _unwatchedSince = DateTime.UtcNow;
            }
        }
    }

    private void EnsureRunning()
    {
        if (_run is { IsCompleted: false }) return;
        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        _run = Task.Run(() => RunAsync(token));
    }

    private void StopIfUnwatched()
    {
        lock (_lock)
        {
            if (_clients.Count > 0 || _run is not { IsCompleted: false }) return;
            if (DateTime.UtcNow - _unwatchedSince < StopWhenUnwatchedFor) return;
            _runCts?.Cancel();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        bool? useTcp = null;
        while (!ct.IsCancellationRequested)
        {
            var source = await _source().ConfigureAwait(false);
            if (source == null)
            {
                _error = "There's no camera address on the PC yet, or FFmpeg isn't installed there.";
                Finish(ok: false);
                return;
            }
            useTcp ??= source.Transport != RtspTransport.Udp;

            var started = DateTime.UtcNow;
            bool rejectedTcp = false;
            bool gotPicture = false;
            Process? process = null;
            try
            {
                var args = WebFfmpeg.CameraInput(source.Url, useTcp.Value);
                // Video as it is; camera audio (often G.711, which MP4 can't hold) as AAC.
                args.AddRange(["-map", "0:v:0", "-map", "0:a:0?", "-c:v", "copy", "-c:a", "aac", "-b:a", "96k"]);
                args.AddRange(WebFfmpeg.FragmentedMp4);
                // Short fragments: the picture reaches the browser within a fraction of a second.
                args.AddRange(["-frag_duration", "250000", "pipe:1"]);
                process = WebFfmpeg.Start(source.Ffmpeg, args);
                var proc = process;
                using var kill = ct.Register(() => WebFfmpeg.Kill(proc));

                _ = Task.Run(async () =>
                {
                    while (await proc.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                    {
                        if (FfmpegRecorder.DescribeKnownError(line) is { } known)
                        {
                            _error = known;
                            if (known.Contains("(461)")) rejectedTcp = true;
                        }
                    }
                }, CancellationToken.None);

                var reader = new Mp4FragmentReader(process.StandardOutput.BaseStream);
                if (await reader.ReadInitAsync(ct).ConfigureAwait(false))
                {
                    gotPicture = true;
                    failures = 0;
                    _error = null;
                    lock (_lock)
                    {
                        _init = reader.Init;
                        _codecs = reader.Codecs;
                        ClearCache();
                        _ready.TrySetResult(true);
                    }
                    _log($"Web: live picture started ({reader.Codecs}).");

                    while (await reader.ReadFragmentAsync(ct).ConfigureAwait(false) is { } fragment)
                        Deliver(fragment);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped: nobody is watching.
            }
            catch (Exception ex)
            {
                _error = "The live picture stopped: " + ex.Message;
            }
            finally
            {
                if (process != null)
                {
                    WebFfmpeg.Kill(process);
                    process.Dispose();
                }
            }

            // Everyone watching reconnects to the next run (its timestamps start again).
            Finish(ok: gotPicture);
            if (ct.IsCancellationRequested) break;

            lock (_lock)
            {
                if (_clients.Count == 0) break;
            }

            if (rejectedTcp && useTcp == true && source.Transport == RtspTransport.Auto)
            {
                useTcp = false;
                continue;
            }
            if (DateTime.UtcNow - started > TimeSpan.FromMinutes(1)) failures = 0;
            failures++;
            _error ??= "The camera stopped sending the picture.";
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, 2 * failures)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        _log("Web: live picture stopped (nobody is watching).");
    }

    private void Deliver(Mp4Fragment fragment)
    {
        lock (_lock)
        {
            if (fragment.StartsWithKeyframe) ClearCache();
            if (_cachedBytes < MaxCachedBytes)
            {
                _sinceKeyframe.Add(fragment.Bytes);
                _cachedBytes += fragment.Bytes.Length;
            }

            foreach (var client in _clients)
            {
                if (!client.Attached) continue;
                // A browser that can't keep up skips ahead to the next keyframe rather than falling ever further behind.
                if (client.WaitingForKeyframe && !fragment.StartsWithKeyframe) continue;
                if (client.Queue.Writer.TryWrite(fragment.Bytes))
                {
                    client.WaitingForKeyframe = false;
                    client.Skipped = 0;
                }
                else
                {
                    client.WaitingForKeyframe = true;
                    if (++client.Skipped > 400) client.Queue.Writer.TryComplete(); // stuck: let it reconnect
                }
            }
        }
    }

    private void ClearCache()
    {
        _sinceKeyframe.Clear();
        _cachedBytes = 0;
    }

    /// <summary>Ends this run for everyone: waiting browsers are told whether a picture came.</summary>
    private void Finish(bool ok)
    {
        lock (_lock)
        {
            _ready.TrySetResult(ok);
            _ready = NewReady();
            _init = null;
            ClearCache();
            foreach (var client in _clients)
                if (client.Attached) client.Queue.Writer.TryComplete();
        }
    }

    private static TaskCompletionSource<bool> NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _runCts?.Cancel();
        }
        _idleTimer.Dispose();
    }
}

/// <summary>
/// The live picture as a series of JPEGs (multipart/x-mixed-replace), for browsers that can't play the camera's
/// video format. Costs more (FFmpeg decodes and re-compresses every picture), so it's only used when needed.
/// </summary>
internal sealed class JpegLiveStream : IDisposable
{
    private const string Boundary = "rrvrframe";
    private static readonly TimeSpan StopWhenUnwatchedFor = TimeSpan.FromSeconds(10);

    private readonly Func<Task<LiveSource?>> _source;
    private readonly object _lock = new();
    private readonly List<Channel<byte[]>> _clients = [];
    private readonly Timer _idleTimer;
    private CancellationTokenSource? _runCts;
    private Task? _run;
    private DateTime _unwatchedSince = DateTime.MaxValue;
    private bool _disposed;

    public JpegLiveStream(Func<Task<LiveSource?>> source)
    {
        _source = source;
        _idleTimer = new Timer(_ => StopIfUnwatched(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public async Task ServeAsync(HttpContext context)
    {
        // Only the newest picture matters: a slow browser gets fewer pictures, not older ones.
        var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_lock)
        {
            if (_disposed) return;
            _clients.Add(queue);
            _unwatchedSince = DateTime.MaxValue;
            if (_run is not { IsCompleted: false })
            {
                _runCts = new CancellationTokenSource();
                var token = _runCts.Token;
                _run = Task.Run(() => RunAsync(token));
            }
        }

        var aborted = context.RequestAborted;
        try
        {
            context.Response.ContentType = "multipart/x-mixed-replace; boundary=" + Boundary;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.StartAsync(aborted).ConfigureAwait(false);
            var body = context.Response.Body;
            await foreach (var jpeg in queue.Reader.ReadAllAsync(aborted).ConfigureAwait(false))
            {
                var header = Encoding.ASCII.GetBytes($"--{Boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n");
                await body.WriteAsync(header, aborted).ConfigureAwait(false);
                await body.WriteAsync(jpeg, aborted).ConfigureAwait(false);
                await body.WriteAsync("\r\n"u8.ToArray(), aborted).ConfigureAwait(false);
                await body.FlushAsync(aborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            lock (_lock)
            {
                _clients.Remove(queue);
                if (_clients.Count == 0) _unwatchedSince = DateTime.UtcNow;
            }
        }
    }

    private void StopIfUnwatched()
    {
        lock (_lock)
        {
            if (_clients.Count > 0 || _run is not { IsCompleted: false }) return;
            if (DateTime.UtcNow - _unwatchedSince < StopWhenUnwatchedFor) return;
            _runCts?.Cancel();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var source = await _source().ConfigureAwait(false);
            if (source == null) break;
            Process? process = null;
            try
            {
                var args = WebFfmpeg.CameraInput(source.Url, source.Transport != RtspTransport.Udp);
                args.AddRange(["-map", "0:v:0", "-an", "-vf", "fps=8,scale='min(1280,iw)':-2", "-c:v", "mjpeg", "-q:v", "6",
                    "-f", "image2pipe", "pipe:1"]);
                process = WebFfmpeg.Start(source.Ffmpeg, args);
                var proc = process;
                using var kill = ct.Register(() => WebFfmpeg.Kill(proc));
                _ = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                await ReadJpegsAsync(process.StandardOutput.BaseStream, Deliver, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Retried below.
            }
            finally
            {
                if (process != null)
                {
                    WebFfmpeg.Kill(process);
                    process.Dispose();
                }
            }
            if (ct.IsCancellationRequested) break;
            lock (_lock)
            {
                if (_clients.Count == 0) break;
            }
            failures++;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, 2 * failures)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Deliver(byte[] jpeg)
    {
        lock (_lock)
        {
            foreach (var client in _clients) client.Writer.TryWrite(jpeg);
        }
    }

    /// <summary>Splits FFmpeg's stream of JPEGs at their start (FF D8) and end (FF D9) markers.</summary>
    private static async Task ReadJpegsAsync(Stream stream, Action<byte[]> onJpeg, CancellationToken ct)
    {
        var buffer = new byte[1024 * 1024];
        int count = 0, scanned = 0;
        while (true)
        {
            if (count == buffer.Length)
            {
                if (buffer.Length >= 16 * 1024 * 1024) count = scanned = 0; // garbage: start over
                else Array.Resize(ref buffer, buffer.Length * 2);
            }
            int read = await stream.ReadAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
            if (read == 0) return;
            count += read;

            while (true)
            {
                int start = IndexOf(buffer, 0, count, 0xD8);
                if (start < 0)
                {
                    count = scanned = 0;
                    break;
                }
                int end = IndexOf(buffer, Math.Max(start + 2, scanned), count, 0xD9);
                if (end < 0)
                {
                    scanned = Math.Max(start + 2, count - 1);
                    break;
                }
                onJpeg(buffer.AsSpan(start, end + 2 - start).ToArray());
                int rest = count - (end + 2);
                Array.Copy(buffer, end + 2, buffer, 0, rest);
                count = rest;
                scanned = 0;
            }
        }

        // Position of an FF xx marker in buffer[from..to), or -1.
        static int IndexOf(byte[] data, int from, int to, byte marker)
        {
            for (int i = from; i + 1 < to; i++)
                if (data[i] == 0xFF && data[i + 1] == marker) return i;
            return -1;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _runCts?.Cancel();
        }
        _idleTimer.Dispose();
    }
}

/// <summary>
/// Plays a recording in the browser from a given point: FFmpeg repackages it (video copied, audio as AAC) as
/// fragmented MP4, as fast as the browser takes it. The exact time the stream starts at (the keyframe at or
/// before the requested point) is sent in the X-Start header, so the browser can show the right clock time.
/// </summary>
internal static partial class RecordingStream
{
    public static async Task ServeAsync(HttpContext context, string ffmpeg, string path, double seconds)
    {
        var aborted = context.RequestAborted;
        var start = Num(Math.Max(0, seconds));
        // The second output writes a checksum line for the first video packet to stderr: its timestamp is where
        // the stream really starts (FFmpeg jumps to the keyframe before the requested point).
        string[] args =
        [
            "-hide_banner", "-nostats", "-loglevel", "error",
            "-ss", start, "-copyts", "-start_at_zero", "-i", path,
            "-map", "0:v:0", "-map", "0:a:0?", "-c:v", "copy", "-c:a", "aac", "-b:a", "128k",
            .. WebFfmpeg.FragmentedMp4, "-frag_duration", "1000000", "pipe:1",
            "-map", "0:v:0", "-c:v", "copy", "-frames:v", "1", "-f", "framecrc", "pipe:2",
        ];

        Process process;
        try
        {
            process = WebFfmpeg.Start(ffmpeg, args);
        }
        catch (Exception ex)
        {
            await WebServer.WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "Couldn't start FFmpeg: " + ex.Message).ConfigureAwait(false);
            return;
        }

        using (process)
        using (aborted.Register(() => WebFfmpeg.Kill(process)))
        {
            var firstPacket = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errors = new StringBuilder();
            _ = Task.Run(async () =>
            {
                double timeBase = 0;
                while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                {
                    if (TimeBaseRegex().Match(line) is { Success: true } tb)
                    {
                        timeBase = double.Parse(tb.Groups[1].Value, CultureInfo.InvariantCulture) /
                                   double.Parse(tb.Groups[2].Value, CultureInfo.InvariantCulture);
                    }
                    else if (PacketRegex().Match(line) is { Success: true } packet && timeBase > 0)
                    {
                        firstPacket.TrySetResult(long.Parse(packet.Groups[1].Value, CultureInfo.InvariantCulture) * timeBase);
                    }
                    else if (!line.StartsWith('#') && errors.Length < 2000)
                    {
                        errors.AppendLine(line);
                    }
                }
                firstPacket.TrySetResult(null);
            }, CancellationToken.None);

            try
            {
                var stdout = process.StandardOutput.BaseStream;
                var reader = new Mp4FragmentReader(stdout);
                if (!await reader.ReadInitAsync(aborted).ConfigureAwait(false))
                {
                    await process.WaitForExitAsync(aborted).ConfigureAwait(false);
                    var why = errors.ToString().Trim();
                    await WebServer.WriteErrorAsync(context, StatusCodes.Status500InternalServerError,
                        why.Length > 0 ? "Couldn't play this recording: " + why : "Couldn't play this recording.").ConfigureAwait(false);
                    return;
                }

                await Task.WhenAny(firstPacket.Task, Task.Delay(TimeSpan.FromSeconds(10), aborted)).ConfigureAwait(false);
                double startsAt = firstPacket.Task.IsCompleted && firstPacket.Task.Result is { } t ? t : Math.Max(0, seconds);

                context.Response.ContentType = "video/mp4";
                context.Response.Headers["X-Codecs"] = reader.Codecs;
                context.Response.Headers["X-Start"] = Num(startsAt);
                context.Response.Headers.CacheControl = "no-store";
                var body = context.Response.Body;
                await body.WriteAsync(reader.Init, aborted).ConfigureAwait(false);
                await stdout.CopyToAsync(body, 256 * 1024, aborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The browser moved on (another point, another file) or left.
            }
            catch (IOException)
            {
            }
            finally
            {
                WebFfmpeg.Kill(process);
            }
        }
    }

    private static string Num(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^#tb 0:\s*(\d+)/(\d+)")]
    private static partial Regex TimeBaseRegex();

    [GeneratedRegex(@"^\s*0,\s*(-?\d+),\s*(-?\d+),")]
    private static partial Regex PacketRegex();
}
