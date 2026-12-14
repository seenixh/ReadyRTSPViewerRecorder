using RtspRecorder.Services.Detection;

namespace RtspRecorder.Services;

/// <summary>
/// "Keep only activity": once a recording is finished and has been checked to the end, keeps only the parts where
/// something was found (with some time before and after each), as files of their own named after when each starts,
/// and deletes the rest. A file where nothing was found is deleted. The video is copied, not re-encoded. What was
/// found goes with each part. Anything not checked to the end is never touched.
/// </summary>
public static class ActivityTrimmer
{
    /// <summary>Parts this close together are kept as one.</summary>
    private const double JoinGap = 5;

    /// <summary>Not worth cutting when at least this share of the file would be kept anyway, or less than this many seconds would go.</summary>
    private const double KeepWholeShare = 0.85, KeepWholeSeconds = 30;

    /// <summary>A part kept: its file, when it starts (from its name), and how long it is.</summary>
    public sealed record Piece(string Path, DateTime Start, double Seconds, long Size);

    /// <param name="Changed">The recording was cut or deleted.</param>
    /// <param name="InUse">It couldn't be deleted (open in a player): try again later.</param>
    public sealed record Result(bool Changed, IReadOnlyList<Piece> Pieces, double Seconds, double KeptSeconds, long BytesFreed,
        string? Error = null, bool InUse = false);

    /// <param name="relevant">What counts as activity (the kinds shown, outside the areas to ignore).</param>
    /// <param name="padding">Seconds kept before and after each.</param>
    public static async Task<Result> TrimAsync(string ffmpeg, string videoPath, IReadOnlyList<DetectedEvent> relevant, double padding,
        CancellationToken ct)
    {
        var name = Path.GetFileName(videoPath);
        var folder = Path.GetDirectoryName(videoPath) ?? "";
        var extension = Path.GetExtension(videoPath).TrimStart('.');
        if (RecordingFile.TimeFromName(name) is not { } fileStart || !File.Exists(videoPath))
            return new Result(false, [], 0, 0, 0, "It isn't one of this app's recordings (or it's gone).");
        int underscore = Path.GetFileNameWithoutExtension(name).Length - "_yyyy-MM-dd_HH-mm-ss".Length;
        var prefix = underscore > 0 ? name[..underscore] : "camera";
        long size = new FileInfo(videoPath).Length;

        var info = await FrameReader.ProbeAsync(ffmpeg, videoPath, ct).ConfigureAwait(false);
        double length = info?.Seconds ?? 0;
        if (length <= 0) return new Result(false, [], 0, 0, 0, "Its length couldn't be read.");

        // What to keep: each find with some time around it, joined where they're close together.
        var ranges = new List<(double From, double To)>();
        foreach (var e in relevant.OrderBy(e => e.Start))
        {
            double from = Math.Max(0, e.Start - padding), to = Math.Min(length, Math.Max(e.End, e.Start + 1) + padding);
            if (to <= from) continue;
            if (ranges.Count > 0 && from <= ranges[^1].To + JoinGap)
                ranges[^1] = (ranges[^1].From, Math.Max(ranges[^1].To, to));
            else
                ranges.Add((from, to));
        }
        double kept = ranges.Sum(r => r.To - r.From);

        if (ranges.Count == 0)
        {
            if (!TryDelete(videoPath)) return new Result(false, [], length, 0, 0, "It's open in another program.", InUse: true);
            DetectionStore.Delete(videoPath);
            return new Result(true, [], length, 0, size);
        }
        if (kept >= length * KeepWholeShare || length - kept < KeepWholeSeconds)
            return new Result(false, [], length, kept, 0);

        // Cut each part into a file of its own (named ~….part until everything has worked).
        var made = new List<(string Partial, string Final, DateTime Start, double From, double To)>();
        try
        {
            foreach (var (from, to) in ranges)
            {
                double start = from < 1 ? 0 : await ClipMaker.KeyframeAtOrBeforeAsync(ffmpeg, videoPath, from, ct).ConfigureAwait(false) ?? 0;
                var clock = fileStart + TimeSpan.FromSeconds(start);
                var named = new DateTime(clock.Ticks - clock.Ticks % TimeSpan.TicksPerSecond, clock.Kind);
                var final = Path.Combine(folder, $"{prefix}_{named:yyyy-MM-dd_HH-mm-ss}.{extension}");
                if (!string.Equals(final, videoPath, StringComparison.OrdinalIgnoreCase) && File.Exists(final))
                    throw new IOException($"{Path.GetFileName(final)} is there already.");
                var partial = Path.Combine(folder, $"~{Path.GetFileNameWithoutExtension(final)}-{Guid.NewGuid().ToString("N")[..6]}.part");
                var error = await ClipMaker.CutAsync(ffmpeg, videoPath, start, to, partial, extension, ct).ConfigureAwait(false);
                if (error != null)
                {
                    TryDelete(partial);
                    throw new IOException(error);
                }
                made.Add((partial, final, named, start, to));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            foreach (var m in made) TryDelete(m.Partial);
            return new Result(false, [], length, length, 0, ex is OperationCanceledException ? "Stopped." : ex.Message);
        }

        // The parts are ready: the original goes, and they take its place.
        // Everything found, as saved (all kinds, ignored areas included); the events passed in if nothing was saved.
        IReadOnlyList<DetectedEvent> raw = DetectionStore.Load(videoPath)?.Events is { Count: > 0 } saved ? saved : relevant;
        if (!TryDelete(videoPath))
        {
            foreach (var m in made) TryDelete(m.Partial);
            return new Result(false, [], length, length, 0, "It's open in another program.", InUse: true);
        }
        DetectionStore.Delete(videoPath);

        var pieces = new List<Piece>();
        long newBytes = 0;
        foreach (var m in made)
        {
            try
            {
                File.Move(m.Partial, m.Final);
            }
            catch (IOException)
            {
                continue; // can't happen unless something else took the name meanwhile; the part stays as ~….part
            }
            double seconds = m.To - m.From;
            // When it was "last written" is when it ends: lists use that as the end of a recording, and deleting old
            // recordings goes by it.
            try { File.SetLastWriteTime(m.Final, m.Start + TimeSpan.FromSeconds(seconds)); } catch { /* only a date */ }
            long pieceSize = new FileInfo(m.Final).Length;
            newBytes += pieceSize;

            // What was found in this part, on its own clock (everything, including kinds not shown, so changing what's
            // shown later still works).
            var events = raw.Where(e => e.End >= m.From && e.Start <= m.To).Select(e => e with
            {
                Start = Math.Max(0, e.Start - m.From),
                End = Math.Min(seconds, e.End - m.From),
                BestAt = e.BestAt is { } best && best >= m.From && best <= m.To ? best - m.From : null,
            }).ToList();
            DetectionStore.Save(m.Final, new DetectionFile { Complete = true, Events = events });
            pieces.Add(new Piece(m.Final, m.Start, seconds, pieceSize));
        }
        return new Result(true, pieces, length, kept, Math.Max(0, size - newBytes));
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
