using System.Diagnostics;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

/// <summary>
/// Changing the date/time and text overlay while recording. A recording can run for weeks, so changes can't wait for
/// the next one. Nearly everything is changed by commands to the running FFmpeg: no gap, and no new file. Only a new
/// font, or an overlay where there was none, needs FFmpeg started again.
/// </summary>
public sealed partial class FfmpegRecorder
{
    /// <summary>How long the settings have to be left alone before FFmpeg is started again for them (it misses a few seconds).</summary>
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _overlaySignal = new(0);
    private readonly object _typing = new();
    private volatile OverlayDrawing? _wantedOverlay; // as it's set now
    private volatile OverlayDrawing? _startOverlay;  // what FFmpeg is started with (now, or when it reconnects)
    private volatile bool _drawsOverlay;
    private volatile bool _overlayRestart;
    private volatile bool _fileOpened;
    private volatile bool _filtersRebuilt;
    private TaskCompletionSource<bool>? _reply;

    /// <summary>The running recording has the overlay in it (and is re-encoded), even if nothing of it is shown now.</summary>
    public bool DrawsOverlay => _drawsOverlay;

    /// <summary>
    /// The overlay is set differently now: the recording changes within seconds. The texts' files have to be there.
    /// </summary>
    public void ChangeOverlay(OverlayDrawing overlay)
    {
        if (overlay.Same(_wantedOverlay)) return;
        _wantedOverlay = overlay;
        _overlaySignal.Release();
    }

    /// <summary>Runs beside FFmpeg: makes it draw the overlay as wanted, whenever that changes.</summary>
    private async Task KeepOverlayAsync(Process process, OverlayDrawing? started, RecordingOptions options, CancellationToken ct)
    {
        var running = started?.Start();
        bool takesCommands = true;
        OverlayDrawing? refused = null;
        try
        {
            while (true)
            {
                await _overlaySignal.WaitAsync(ct).ConfigureAwait(false);
                if (!_fileOpened) continue; // (its filters may not be there yet; it's signalled again when they are)
                if (_filtersRebuilt)
                {
                    // The camera changed its picture: FFmpeg made its filters again, as it was started.
                    _filtersRebuilt = false;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    running = started?.Start();
                }

                while (_wantedOverlay is { } wanted && !ReferenceEquals(wanted, refused))
                {
                    var changes = wanted.ChangesFrom(running);
                    if (changes is { Count: 0 })
                    {
                        _startOverlay = wanted;
                        break;
                    }

                    if (changes != null && running != null && takesCommands)
                    {
                        _startOverlay = wanted;
                        bool all = true;
                        foreach (var change in changes)
                        {
                            if (!ReferenceEquals(wanted, _wantedOverlay)) { all = false; break; } // changed again meanwhile
                            if (!await CommandAsync(process, change, ct).ConfigureAwait(false))
                            {
                                Log("This FFmpeg didn't take the overlay's change while recording, so it's started again for it.");
                                takesCommands = all = false;
                                break;
                            }
                            running[OverlayDrawing.Key(change.Block, change.Option)] = change.Value;
                        }
                        if (all) Log("The overlay in the recording was changed, without interrupting the recording.");
                        continue;
                    }

                    if (options.SegmentLength == null)
                    {
                        Log("This change to the overlay needs a new file, so it applies the next time you start recording (recordings aren't split into files).");
                        refused = wanted;
                        break;
                    }

                    await Task.Delay(RestartDelay, ct).ConfigureAwait(false);
                    if (!ReferenceEquals(wanted, _wantedOverlay)) continue; // (still being changed)
                    if (await DrawProblemAsync(wanted, ct).ConfigureAwait(false) is { } problem)
                    {
                        Log("FFmpeg can't draw the overlay as it's set now, so the recording carries on as it was: " + problem);
                        refused = wanted;
                        break;
                    }
                    if (!ReferenceEquals(wanted, _wantedOverlay)) continue;

                    _startOverlay = wanted;
                    _overlayRestart = true;
                    Log("The overlay was changed in a way that needs a new file, so the recording carries on in one (it misses a few seconds).");
                    RequestGracefulStop(process);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // FFmpeg ended.
        }
        catch (Exception ex)
        {
            // Whatever it is, the recording goes on.
            Log("Couldn't change the overlay in the recording: " + ex.Message);
        }
    }

    /// <summary>
    /// Types one command into FFmpeg and waits for its answer. One at a time: it reads what's typed about twice a
    /// second, so many at once would hold up a stop.
    /// </summary>
    private async Task<bool> CommandAsync(Process process, OverlayCommand command, CancellationToken ct)
    {
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _reply, reply);
        try
        {
            Type(process, command.Line);
            return await reply.Task.WaitAsync(CommandTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false; // no answer, or FFmpeg is gone
        }
        finally
        {
            Volatile.Write(ref _reply, null);
        }
    }

    private void Type(Process process, string text)
    {
        lock (_typing)
        {
            process.StandardInput.Write(text);
            process.StandardInput.Flush();
        }
    }

    /// <summary>
    /// Tries the overlay on a blank picture, so one that can't be drawn (say, a font FFmpeg can't read) never stops a
    /// running recording. Null when it works.
    /// </summary>
    private async Task<string?> DrawProblemAsync(OverlayDrawing overlay, CancellationToken ct)
    {
        if (!overlay.ShowsAnything) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await FfmpegRun.RunAsync(_ffmpegPath,
                ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=1920x1080:r=25", "-frames:v", "2",
                 "-vf", overlay.Filter, "-f", "null", "-"], timeout.Token).ConfigureAwait(false);
            return result.ExitCode == 0 ? null
                : result.Stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? $"exit code {result.ExitCode}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ex.Message;
        }
    }

    /// <summary>FFmpeg's side of the commands. True for lines that say nothing else (they'd only fill the log).</summary>
    private bool OnCommandLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith("Enter command:", StringComparison.Ordinal)) return true;
        if (line.Contains("Reconfiguring filter graph", StringComparison.Ordinal))
        {
            _filtersRebuilt = true;
            _overlaySignal.Release();
            return false;
        }
        var match = CommandReplyRegex().Match(line);
        if (!match.Success) return false;
        bool worked = match.Groups["ret"].Value == "0";
        Volatile.Read(ref _reply)?.TrySetResult(worked);
        return worked;
    }

    [GeneratedRegex(@"Command reply for stream -?\d+: ret:(?<ret>-?\d+)")]
    private static partial Regex CommandReplyRegex();
}
