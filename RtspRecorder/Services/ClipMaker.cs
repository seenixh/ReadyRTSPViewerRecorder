using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

/// <summary>
/// Saves part of the recordings as a clip of its own (an MP4 that plays anywhere), and cuts recordings into the parts
/// worth keeping. The video is copied, not re-encoded: it's quick, it costs the PC very little, and the picture is
/// exactly as recorded. A copy can only start on a keyframe, so a clip starts at the keyframe just before the time
/// asked for (usually a second or two before).
/// </summary>
public static partial class ClipMaker
{
    /// <summary>The longest clip that can be saved.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromHours(1);

    /// <summary>A recording and the clock times it covers.</summary>
    public sealed record Source(string Path, DateTime Start, DateTime End);

    /// <summary>Seconds <see cref="From"/>..<see cref="To"/> of one recording.</summary>
    public sealed record Part(string Path, double From, double To);

    /// <summary>The parts of the recordings that cover <paramref name="from"/>..<paramref name="to"/>, in order, not overlapping.</summary>
    public static List<Part> PartsFor(IEnumerable<Source> files, DateTime from, DateTime to)
    {
        var parts = new List<Part>();
        var covered = from;
        foreach (var f in files.OrderBy(f => f.Start))
        {
            var start = f.Start > covered ? f.Start : covered;
            var end = f.End < to ? f.End : to;
            if (end - start < TimeSpan.FromSeconds(0.2)) continue;
            parts.Add(new Part(f.Path, (start - f.Start).TotalSeconds, (end - f.Start).TotalSeconds));
            covered = end;
        }
        return parts;
    }

    /// <summary>"camera_clip_2026-12-14_15-20-05.mp4": named after when it starts.</summary>
    public static string FileName(string prefix, DateTime start) =>
        $"{RecordingOptions.SanitizePrefix(prefix)}_clip_{start:yyyy-MM-dd_HH-mm-ss}.mp4";

    /// <summary>A name in <paramref name="folder"/> that isn't taken yet (adds " (2)", " (3)" … if it is).</summary>
    public static string FreePath(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 2; File.Exists(path) && i < 1000; i++) path = Path.Combine(folder, $"{stem} ({i}){ext}");
        return path;
    }

    /// <summary>
    /// Joins the parts into one MP4 at <paramref name="output"/> (written next to it first, then renamed, so a clip
    /// that didn't finish is never left behind). Null when saved, otherwise why not.
    /// </summary>
    public static async Task<string?> SaveAsync(string ffmpeg, IReadOnlyList<Part> parts, string output, CancellationToken ct)
    {
        if (parts.Count == 0) return "Nothing was recorded then.";
        var list = Path.Combine(Path.GetTempPath(), $"rtsprecorder-clip-{Guid.NewGuid():N}.ffconcat");
        var partial = output + ".part";
        try
        {
            var text = new StringBuilder("ffconcat version 1.0\n");
            foreach (var p in parts)
            {
                text.Append("file '").Append(p.Path.Replace('\\', '/').Replace("'", @"'\''")).Append("'\n");
                if (p.From > 0.05) text.Append("inpoint ").Append(FfmpegRun.Num(p.From)).Append('\n');
                text.Append("outpoint ").Append(FfmpegRun.Num(p.To)).Append('\n');
            }
            await File.WriteAllTextAsync(list, text.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);

            var result = await FfmpegRun.RunAsync(ffmpeg,
            [
                "-hide_banner", "-nostats", "-loglevel", "error", "-y",
                "-f", "concat", "-safe", "0", "-i", list,
                "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy",
                "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", "-f", "mp4", partial,
            ], ct).ConfigureAwait(false);
            if (result.ExitCode != 0 || !File.Exists(partial) || new FileInfo(partial).Length < 1024)
                return "FFmpeg couldn't make it: " + FfmpegRun.Why(result.Stderr);
            File.Move(partial, output, overwrite: false);
            return null;
        }
        catch (OperationCanceledException)
        {
            return "Cancelled.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            return ex.Message;
        }
        finally
        {
            TryDelete(list);
            TryDelete(partial);
        }
    }

    /// <summary>
    /// When (seconds into the file) the keyframe at or before <paramref name="seconds"/> is: where a copy that starts
    /// there really begins. Null if it can't be read.
    /// </summary>
    public static async Task<double?> KeyframeAtOrBeforeAsync(string ffmpeg, string path, double seconds, CancellationToken ct)
    {
        if (seconds <= 0) return 0;
        var result = await FfmpegRun.RunAsync(ffmpeg,
        [
            "-hide_banner", "-nostats", "-loglevel", "error",
            "-ss", FfmpegRun.Num(seconds), "-copyts", "-start_at_zero", "-i", path,
            "-map", "0:v:0", "-c", "copy", "-frames:v", "1", "-f", "framecrc", "-",
        ], ct).ConfigureAwait(false);

        double timeBase = 0;
        foreach (var line in Encoding.UTF8.GetString(result.Stdout).Split('\n'))
        {
            if (TimeBaseRegex().Match(line) is { Success: true } tb)
            {
                timeBase = double.Parse(tb.Groups[1].Value, CultureInfo.InvariantCulture) /
                           double.Parse(tb.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            else if (PacketRegex().Match(line) is { Success: true } packet && timeBase > 0)
            {
                // The keyframe's presentation time.
                return Math.Max(0, long.Parse(packet.Groups[2].Value, CultureInfo.InvariantCulture) * timeBase);
            }
        }
        return null;
    }

    /// <summary>
    /// Copies seconds <paramref name="from"/>..<paramref name="to"/> of a recording into <paramref name="output"/>, in
    /// the same kind of file (<paramref name="extension"/>: mp4, mkv or ts). <paramref name="from"/> should be a keyframe
    /// (<see cref="KeyframeAtOrBeforeAsync"/>): the copy starts exactly there. Null when done, otherwise why not.
    /// </summary>
    public static async Task<string?> CutAsync(string ffmpeg, string path, double from, double to, string output, string extension,
        CancellationToken ct)
    {
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error", "-y" };
        // Just after the keyframe: the jump lands on it (not on the one before), and nothing before it is kept.
        if (from > 0) args.AddRange(["-ss", FfmpegRun.Num(from + 0.001)]);
        args.AddRange(["-i", path, "-t", FfmpegRun.Num(Math.Max(0.5, to - from)),
            "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-avoid_negative_ts", "make_zero"]);
        args.AddRange(extension.ToLowerInvariant() switch
        {
            "mkv" => ["-f", "matroska"],
            "ts" => ["-f", "mpegts"],
            _ => ["-movflags", "+faststart", "-f", "mp4"],
        });
        args.Add(output);

        try
        {
            var result = await FfmpegRun.RunAsync(ffmpeg, args, ct).ConfigureAwait(false);
            if (result.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length < 1024)
                return "FFmpeg couldn't cut it: " + FfmpegRun.Why(result.Stderr);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ex.Message;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // A temporary file; Windows tidies the temp folder.
        }
    }

    [GeneratedRegex(@"^#tb 0:\s*(\d+)/(\d+)")]
    private static partial Regex TimeBaseRegex();

    [GeneratedRegex(@"^\s*0,\s*(-?\d+),\s*(-?\d+),")]
    private static partial Regex PacketRegex();
}
