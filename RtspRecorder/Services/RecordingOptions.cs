namespace RtspRecorder.Services;

public enum ContainerFormat
{
    Mp4,
    Mkv,
    Ts,
}

public enum RtspTransport
{
    /// <summary>Recording tries TCP first and switches to UDP if the server rejects TCP; the preview uses UDP with TCP fallback.</summary>
    Auto,
    Tcp,
    Udp,
}

public enum SegmentUnit
{
    Seconds,
    Minutes,
    Hours,
}

/// <summary>Everything the recorder needs to know to start one recording session.</summary>
public sealed record RecordingOptions
{
    /// <summary>Full stream URL, including credentials if any.</summary>
    public required string Url { get; init; }

    public required string OutputFolder { get; init; }

    public string FilePrefix { get; init; } = "camera";

    public ContainerFormat Format { get; init; } = ContainerFormat.Mp4;

    /// <summary>Length of each file. <c>null</c> records everything into a single file.</summary>
    public TimeSpan? SegmentLength { get; init; }

    /// <summary>Split on wall-clock multiples of <see cref="SegmentLength"/> (e.g. 10:00, 10:15, 10:30).</summary>
    public bool AlignToClock { get; init; }

    public bool IncludeAudio { get; init; } = true;

    public RtspTransport Transport { get; init; } = RtspTransport.Auto;

    /// <summary>
    /// The date/time and text to draw on the video. When set, the video is re-encoded to H.264 instead of being
    /// copied. It can change while recording: see <see cref="FfmpegRecorder.ChangeOverlay"/>.
    /// </summary>
    public OverlayDrawing? Overlay { get; init; }

    /// <summary>Which H.264 encoder to use when <see cref="Overlay"/> is set.</summary>
    public OverlayEncoder Encoder { get; init; } = OverlayEncoder.Auto;

    public static string Extension(ContainerFormat format) => format switch
    {
        ContainerFormat.Mkv => "mkv",
        ContainerFormat.Ts => "ts",
        _ => "mp4",
    };

    /// <summary>Removes characters that are not valid in a file name (and '%', which FFmpeg treats as a pattern).</summary>
    public static string SanitizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return "recording";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(prefix.Trim().Where(c => !invalid.Contains(c) && c != '%').ToArray());
        return cleaned.Length == 0 ? "recording" : cleaned;
    }
}
