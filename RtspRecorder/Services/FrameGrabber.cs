using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace RtspRecorder.Services;

/// <summary>
/// Decodes exact frames of a recording with FFmpeg. The video player (LibVLC 3) can only step forward one frame;
/// stepping back is done by showing the earlier frame as a still picture decoded here.
/// Times are seconds from the start of the file, as the player counts them.
/// </summary>
public static partial class FrameGrabber
{
    private static readonly Dictionary<string, double> FrameRates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The first frame at or after <paramref name="seconds"/>, and its exact time. Null if there's none.</summary>
    public static async Task<(double Seconds, BitmapSource Picture)?> GrabAsync(string ffmpeg, string file, double seconds, CancellationToken ct)
    {
        var (stdout, stderr) = await RunAsync(ffmpeg,
        [
            "-hide_banner", "-nostats",
            .. SeekBefore(seconds), "-i", file,
            "-map", "0:v:0", "-frames:v", "1", "-vf", $"{SelectFrom(seconds)},showinfo",
            "-f", "image2pipe", "-c:v", "bmp", "-",
        ], ct).ConfigureAwait(false);

        var times = FrameTimes(stderr);
        if (stdout.Length == 0 || times.Count == 0) return null;
        return (times[0], Bitmap(stdout));
    }

    /// <summary>
    /// A small picture of the recording at about <paramref name="seconds"/> (the frame FFmpeg lands on, not
    /// necessarily the exact one), <paramref name="height"/> pixels high. Null if there's none.
    /// </summary>
    public static async Task<BitmapSource?> PictureAsync(string ffmpeg, string file, double seconds, int height, CancellationToken ct)
    {
        var (stdout, _) = await RunAsync(ffmpeg,
        [
            "-hide_banner", "-nostats", "-loglevel", "error",
            "-ss", Num(Math.Max(0, seconds)), "-i", file,
            "-map", "0:v:0", "-frames:v", "1", "-vf", $"scale=-2:{height}",
            "-f", "image2pipe", "-c:v", "bmp", "-",
        ], ct).ConfigureAwait(false);
        return stdout.Length == 0 ? null : Bitmap(stdout);
    }

    /// <summary>A BMP from FFmpeg as a frozen bitmap that any thread can use.</summary>
    private static BitmapSource Bitmap(byte[] bmp)
    {
        // Copied into a plain bitmap: a decoded frame stays tied to this (background) thread's decoder.
        var decoded = new BmpBitmapDecoder(new MemoryStream(bmp), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        int stride = decoded.PixelWidth * ((decoded.Format.BitsPerPixel + 7) / 8);
        var pixels = new byte[stride * decoded.PixelHeight];
        decoded.CopyPixels(pixels, stride, 0);
        var picture = BitmapSource.Create(decoded.PixelWidth, decoded.PixelHeight, 96, 96, decoded.Format, decoded.Palette, pixels, stride);
        picture.Freeze();
        return picture;
    }

    /// <summary>
    /// Small grey versions of the frames from <paramref name="from"/> on (at most <paramref name="count"/>), with
    /// their times. Used to find which frame the player is showing, by comparing with a snapshot.
    /// </summary>
    public static async Task<List<(double Seconds, byte[] Gray)>> GrabThumbnailsAsync(string ffmpeg, string file,
        double from, int count, int width, int height, CancellationToken ct)
    {
        var (stdout, stderr) = await RunAsync(ffmpeg,
        [
            "-hide_banner", "-nostats",
            .. SeekBefore(from), "-i", file,
            "-map", "0:v:0", "-frames:v", count.ToString(CultureInfo.InvariantCulture),
            "-vf", $"{SelectFrom(from)},showinfo,scale={width}:{height},format=gray",
            "-f", "rawvideo", "-",
        ], ct).ConfigureAwait(false);

        var times = FrameTimes(stderr);
        int size = width * height;
        var result = new List<(double, byte[])>();
        for (int i = 0; i < times.Count && (i + 1) * size <= stdout.Length; i++)
            result.Add((times[i], stdout.AsSpan(i * size, size).ToArray()));
        return result;
    }

    /// <summary>Frames per second of the file's video (from FFmpeg's description of it), or null.</summary>
    public static async Task<double?> FrameRateAsync(string ffmpeg, string file, CancellationToken ct)
    {
        lock (FrameRates)
        {
            if (FrameRates.TryGetValue(file, out var known)) return known;
        }
        var (_, stderr) = await RunAsync(ffmpeg, ["-hide_banner", "-i", file], ct).ConfigureAwait(false);
        var match = FpsRegex().Match(stderr);
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps)
            || fps is < 1 or > 300)
            return null;
        lock (FrameRates) FrameRates[file] = fps;
        return fps;
    }

    private static List<double> FrameTimes(string stderr)
    {
        var times = new List<double>();
        foreach (Match m in PtsTimeRegex().Matches(stderr))
            if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) times.Add(t);
        return times;
    }

    private static async Task<(byte[] Stdout, string Stderr)> RunAsync(string ffmpeg, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg didn't start.");
        ChildProcessJob.TryAdd(process);
        using var kill = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        });

        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var buffer = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer, CancellationToken.None).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (buffer.ToArray(), stderr);
    }

    /// <summary>
    /// Jumps to a second before <paramref name="seconds"/>. Seeking straight to it can land on the keyframe just
    /// after it: frames shown just before a keyframe are often decoded after it (B-frames) and would be skipped.
    /// Timestamps are kept, counted from the start of the file like the player does.
    /// </summary>
    private static string[] SeekBefore(double seconds) =>
        ["-ss", Num(Math.Max(0, seconds - 1)), "-copyts", "-start_at_zero"];

    /// <summary>Lets through only frames at or after <paramref name="seconds"/>.</summary>
    private static string SelectFrom(double seconds) => $"select='gte(t,{Num(Math.Max(0, seconds))})'";

    private static string Num(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\bpts_time:\s*(-?[0-9.]+)")]
    private static partial Regex PtsTimeRegex();

    [GeneratedRegex(@"Video:.*?,\s*([0-9.]+)\s*fps")]
    private static partial Regex FpsRegex();
}
