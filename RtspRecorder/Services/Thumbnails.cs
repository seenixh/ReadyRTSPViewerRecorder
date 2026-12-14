using System.Globalization;
using RtspRecorder.Services.Detection;

namespace RtspRecorder.Services;

/// <summary>
/// Small pictures of what was found, for the Activity lists (the viewer's and the web page's) and alerts: the moment
/// the model was most sure, zoomed in around what it saw, with a box around it. Made by FFmpeg from the recording at
/// low priority, and kept in the recordings folder's Detections\Pictures folder (deleted along with the recording).
/// </summary>
public static class Thumbnails
{
    /// <summary>Width of the pictures in the lists.</summary>
    public const int ListWidth = 320;

    /// <summary>Width of the picture sent with an alert.</summary>
    public const int AlertWidth = 640;

    // A couple at a time: a long list asks for many at once, and recording comes first.
    private static readonly SemaphoreSlim Gate = new(2);

    /// <summary>The moment to show: when the model was most sure, else (results from before 1.11) a moment after it started.</summary>
    public static double TimeOf(DetectedEvent e) =>
        e.BestAt ?? e.Start + Math.Min(1.0, Math.Max(0, e.End - e.Start) / 2);

    /// <summary>What to zoom in on: only a box from that moment (results from before 1.11 don't say when theirs was).</summary>
    public static NormBox? BoxOf(DetectedEvent e) => e.BestAt != null && e.Box.W > 0 && e.Box.H > 0 ? e.Box : null;

    /// <summary>
    /// A JPEG of <paramref name="videoPath"/> at <paramref name="seconds"/>, zoomed in on <paramref name="box"/> if given.
    /// Read from the cache when it was made before. Null if the recording has no picture there (yet).
    /// </summary>
    public static async Task<byte[]?> GetAsync(string ffmpeg, string videoPath, double seconds, NormBox? box, CancellationToken ct)
    {
        seconds = Math.Max(0, seconds);
        var cache = CachePath(videoPath, seconds, box);
        var cached = await ReadAsync(cache, ct).ConfigureAwait(false);
        if (cached != null) return cached;

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            cached = await ReadAsync(cache, ct).ConfigureAwait(false); // made meanwhile
            if (cached != null) return cached;
            var jpeg = await MakeAsync(ffmpeg, videoPath, seconds, box, ListWidth, ct).ConfigureAwait(false);
            if (jpeg == null) return null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                var tmp = cache + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                await File.WriteAllBytesAsync(tmp, jpeg, ct).ConfigureAwait(false);
                File.Move(tmp, cache, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Made again next time.
            }
            return jpeg;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>A picture made now and not kept (for an alert), <paramref name="width"/> pixels wide.</summary>
    public static async Task<byte[]?> MakeAsync(string ffmpeg, string videoPath, double seconds, NormBox? box, int width, CancellationToken ct)
    {
        string filter = $"select='gte(t,{FfmpegRun.Num(seconds)})'";
        if (box is { } b)
        {
            var (x, y, size) = ZoomFor(b);
            // The same share of the width and the height, so the picture keeps the video's shape.
            filter += $",crop=w=trunc(iw*{N(size)}/2)*2:h=trunc(ih*{N(size)}/2)*2:x=trunc(iw*{N(x)}):y=trunc(ih*{N(y)})";
            filter += $",scale={width}:-2";
            // The box, as shares of the part zoomed in on.
            filter += $",drawbox=x=iw*{N((b.X - x) / size)}:y=ih*{N((b.Y - y) / size)}:w=iw*{N(b.W / size)}:h=ih*{N(b.H / size)}" +
                      ":color=0xFFC83D@0.9:t=2";
        }
        else
        {
            filter += $",scale={width}:-2";
        }

        var output = await FfmpegRun.RunAsync(ffmpeg,
        [
            "-hide_banner", "-nostats", "-loglevel", "error",
            // A second before, keeping the file's own times (like the player counts them).
            "-ss", FfmpegRun.Num(Math.Max(0, seconds - 1)), "-copyts", "-start_at_zero", "-i", videoPath,
            "-map", "0:v:0", "-frames:v", "1", "-vf", filter,
            "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", "4", "-pix_fmt", "yuvj420p", "-",
        ], ct).ConfigureAwait(false);
        return output.ExitCode == 0 && output.Stdout.Length > 100 ? output.Stdout : null;
    }

    /// <summary>
    /// The part of the picture to show around <paramref name="box"/>: a square share of the width and height (so the
    /// same shape as the video) with room around the box, but never closer than a quarter of the picture.
    /// </summary>
    public static (double X, double Y, double Size) ZoomFor(NormBox box)
    {
        double size = Math.Clamp(Math.Max(box.W, box.H) * 1.8, 0.25, 1.0);
        double x = Math.Clamp(box.CenterX - size / 2, 0, 1 - size);
        double y = Math.Clamp(box.CenterY - size / 2, 0, 1 - size);
        return (x, y, size);
    }

    /// <summary>Where a picture is kept: one per moment and box, in the recording's own pictures folder.</summary>
    public static string CachePath(string videoPath, double seconds, NormBox? box)
    {
        var name = ((long)Math.Round(seconds * 1000)).ToString(CultureInfo.InvariantCulture);
        name += box is { } b ? $"_{Milli(b.X)}-{Milli(b.Y)}-{Milli(b.W)}-{Milli(b.H)}" : "_whole";
        return Path.Combine(DetectionStore.PicturesFolderFor(videoPath), name + ".jpg");
    }

    private static string Milli(float v) => ((int)Math.Round(Math.Clamp(v, 0, 1) * 1000)).ToString(CultureInfo.InvariantCulture);

    private static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    private static async Task<byte[]?> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
