using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services.Detection;

/// <summary>
/// Decodes a recording with FFmpeg into frames for the detector: a few per second, scaled to fit the model's
/// input (top-left) and padded with grey. Can follow a file that is still being recorded.
/// </summary>
public static partial class FrameReader
{
    /// <summary>
    /// A decoded frame: <see cref="Width"/> x <see cref="Height"/> BGR pixels, and with a <see cref="CloseUp"/>
    /// that part of the picture again in more detail (<see cref="CloseUp.OutWidth"/> x <see cref="CloseUp.OutHeight"/>).
    /// </summary>
    public sealed record Frame(double Seconds, byte[] Pixels, int Width, int Height, byte[]? CloseUpPixels = null);

    /// <summary>
    /// Part of the picture that is also read at full detail (or as close to it as the model's input allows): where
    /// it is in the video, in pixels, and the size it's delivered at.
    /// </summary>
    public sealed record CloseUp(int X, int Y, int Width, int Height, int OutWidth, int OutHeight)
    {
        /// <summary>The area as shares of the picture (exactly what was read, after rounding to whole pixels).</summary>
        public NormBox AreaIn(int videoWidth, int videoHeight) =>
            new((float)X / videoWidth, (float)Y / videoHeight, (float)Width / videoWidth, (float)Height / videoHeight);

        /// <summary>The close-up for <paramref name="area"/> (shares of the picture) in a video of this size; null for none.</summary>
        public static CloseUp? For(NormBox? area, int videoWidth, int videoHeight)
        {
            if (area is not { } a || videoWidth < 32 || videoHeight < 32) return null;
            int x = Math.Clamp((int)Math.Round(a.X * videoWidth / 2) * 2, 0, videoWidth - 16);
            int y = Math.Clamp((int)Math.Round(a.Y * videoHeight / 2) * 2, 0, videoHeight - 16);
            int w = Math.Clamp((int)Math.Round(a.W * videoWidth / 2) * 2, 16, videoWidth - x);
            int h = Math.Clamp((int)Math.Round(a.H * videoHeight / 2) * 2, 16, videoHeight - y);
            w -= w % 2;
            h -= h % 2;
            double scale = Math.Min(1.0, Math.Min((double)ObjectDetector.InputSize / w, (double)ObjectDetector.InputSize / h));
            int ow = Math.Max(2, (int)Math.Floor(w * scale / 2) * 2), oh = Math.Max(2, (int)Math.Floor(h * scale / 2) * 2);
            return new CloseUp(x, y, w, h, ow, oh);
        }
    }

    /// <summary>The video's size in pixels, or null if FFmpeg can't read it (yet).</summary>
    public static async Task<(int Width, int Height)?> ProbeSizeAsync(string ffmpeg, string file, CancellationToken ct)
    {
        var info = await ProbeAsync(ffmpeg, file, ct).ConfigureAwait(false);
        return info is { } i ? (i.Width, i.Height) : null;
    }

    /// <summary>Size in pixels and length (0 if not known, e.g. still being recorded), or null if unreadable.</summary>
    public static async Task<(int Width, int Height, double Seconds)?> ProbeAsync(string ffmpeg, string file, CancellationToken ct)
    {
        var psi = Start(ffmpeg, ["-hide_banner", "-i", file]);
        using var process = Process.Start(psi);
        if (process == null) return null;
        ChildProcessJob.TryAdd(process);
        using var kill = ct.Register(() => Kill(process));
        _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = await process.StandardError.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var m = SizeRegex().Match(stderr);
        if (!m.Success) return null;
        double seconds = 0;
        var d = DurationRegex().Match(stderr);
        if (d.Success)
        {
            var parts = d.Groups[1].Value.Split(':'); // hours can be over 24
            seconds = int.Parse(parts[0], CultureInfo.InvariantCulture) * 3600 + int.Parse(parts[1], CultureInfo.InvariantCulture) * 60
                      + double.Parse(parts[2], CultureInfo.InvariantCulture);
        }
        return (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), seconds);
    }

    /// <summary>
    /// Frames of <paramref name="file"/> from <paramref name="start"/> seconds on, <paramref name="fps"/> per second,
    /// scaled to <paramref name="width"/> x <paramref name="height"/>, plus the <paramref name="closeUp"/> if given.
    /// For a file still being recorded this reads up to what has been written so far (the half-written end is
    /// skipped; read again from where this left off later). <paramref name="lowPriority"/> runs FFmpeg below normal
    /// priority, so it only uses what the rest of the PC leaves over.
    /// </summary>
    public static async IAsyncEnumerable<Frame> ReadAsync(string ffmpeg, string file, int width, int height,
        double fps, double start, CloseUp? closeUp, bool lowPriority, [EnumeratorCancellation] CancellationToken ct)
    {
        string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error", "-hwaccel", "auto" };
        if (start > 0) args.AddRange(["-ss", F(start)]);
        args.AddRange(["-i", file]);

        // With a close-up, each frame comes out as the scaled picture with the close-up below it (one stream, so the
        // two always belong to the same moment).
        int outWidth = width, outHeight = height;
        if (closeUp is { } c)
        {
            outWidth = Math.Max(width, c.OutWidth);
            outHeight = height + c.OutHeight;
            args.AddRange([
                "-filter_complex",
                $"[0:v:0]fps={F(fps)},split=2[a][b];[a]scale={width}:{height},pad={outWidth}:{height}:0:0[m];" +
                $"[b]crop={c.Width}:{c.Height}:{c.X}:{c.Y},scale={c.OutWidth}:{c.OutHeight},pad={outWidth}:{c.OutHeight}:0:0[c];" +
                "[m][c]vstack=inputs=2[out]",
                "-map", "[out]",
            ]);
        }
        else
        {
            args.AddRange(["-map", "0:v:0", "-vf", $"fps={F(fps)},scale={width}:{height}"]);
        }
        args.AddRange(["-an", "-f", "rawvideo", "-pix_fmt", "bgr24", "-"]);

        var psi = Start(ffmpeg, args);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg didn't start.");
        ChildProcessJob.TryAdd(process);
        if (lowPriority)
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch { /* already finished, or not allowed: it just runs at normal priority */ }
        }
        using var kill = ct.Register(() => Kill(process));
        _ = process.StandardError.ReadToEndAsync(CancellationToken.None);

        var stream = process.StandardOutput.BaseStream;
        int frameBytes = outWidth * outHeight * 3;
        for (long index = 0; ; index++)
        {
            var pixels = new byte[frameBytes];
            int read = 0;
            while (read < frameBytes)
            {
                int n;
                try
                {
                    n = await stream.ReadAsync(pixels.AsMemory(read, frameBytes - read), CancellationToken.None).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    n = 0;
                }
                if (n <= 0) yield break;
                read += n;
            }
            if (ct.IsCancellationRequested) yield break;
            if (closeUp is not { } cu)
            {
                yield return new Frame(start + index / fps, pixels, width, height);
                continue;
            }
            yield return new Frame(start + index / fps, Rows(pixels, outWidth, 0, width, height), width, height,
                Rows(pixels, outWidth, height, cu.OutWidth, cu.OutHeight));
        }
    }

    /// <summary>Copies <paramref name="rows"/> rows of <paramref name="columns"/> pixels, starting at row <paramref name="from"/>.</summary>
    private static byte[] Rows(byte[] pixels, int stride, int from, int columns, int rows)
    {
        if (stride == columns && from == 0 && pixels.Length == columns * rows * 3) return pixels;
        var part = new byte[columns * rows * 3];
        for (int y = 0; y < rows; y++)
            Buffer.BlockCopy(pixels, ((from + y) * stride) * 3, part, y * columns * 3, columns * 3);
        return part;
    }

    private static ProcessStartInfo Start(string ffmpeg, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }

    [GeneratedRegex(@"Video:.*?,\s*(\d{2,5})x(\d{2,5})")]
    private static partial Regex SizeRegex();

    [GeneratedRegex(@"Duration:\s*(\d+:\d{2}:\d{2}(?:\.\d+)?)")]
    private static partial Regex DurationRegex();
}
