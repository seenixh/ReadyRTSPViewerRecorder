using RtspRecorder.Services.Detection;
using RtspRecorder.Services.Onvif;

namespace RtspRecorder.Services.Web;

/// <summary>
/// What the web server needs from the app. Every member may be called from any thread (the app moves the work to
/// its UI thread where needed).
/// </summary>
internal interface IWebApp
{
    Task<WebStatus> StatusAsync();
    Task<RecordingsContext> RecordingsContextAsync();

    /// <summary>Null when recording started (or already was), otherwise why it couldn't.</summary>
    Task<string?> StartRecordingAsync(string who);
    Task StopRecordingAsync(string who);

    /// <summary>Null when applied, otherwise why not.</summary>
    Task<string?> ApplySettingsAsync(WebSettingsUpdate update, string who);

    /// <summary>Queues recordings (file names in the recordings folder) to be checked for people and vehicles.</summary>
    Task<string> CheckRecordingsAsync(IReadOnlyList<string> fileNames, string who);
    Task StopChecksAsync();

    // Moving the camera (see CameraControl): null when done, otherwise why not.
    Task<string?> MoveCameraAsync(CameraMove move, string hold, string who);
    Task<string?> StopCameraAsync(string hold);
    Task<string?> CameraGoToAsync(string? preset, string who);

    Task<LiveSource?> LiveSourceAsync();
    Task<string?> FfmpegAsync();

    /// <summary>What a clip of <paramref name="from"/>..<paramref name="to"/> is made from, and its file name.</summary>
    Task<(IReadOnlyList<ClipMaker.Source> Sources, string FileName)> ClipSourcesAsync(DateTime from, DateTime to);

    // Thread-safe reads of what detection found.
    IReadOnlyList<DetectedEvent>? EventsFor(string path);
    string CheckStateOf(string path);
    bool Shows(DetectionCategory category);

    void Log(string message);
}

/// <summary>The recordings folder and the current recording's files (read on the UI thread).</summary>
internal sealed record RecordingsContext(string Folder, bool Recording, IReadOnlyList<SessionFile> Session);

internal sealed record SessionFile(string Path, DateTime Started, DateTime? Ended, bool Active);

/// <summary>How the web page's JSON is written (shared with the viewer app, which reads it).</summary>
internal static class WebJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>The start of the viewer app's User-Agent (Ready RTSP Viewer, connected to this PC).</summary>
    public const string ViewerAppAgent = "ReadyRTSPViewer/";
}

// ------------------------------------------------------------------ JSON sent to the page

internal sealed record WebStatus(
    string App, string Version, long Now, WebCamera Camera, WebRecording Recording, WebDisk Disk,
    WebDetection Detection, WebRecordingSettings Settings, WebPrune Prune, WebViewer Viewer, long Changes,
    string Update, string Project);

/// <summary>How far the viewer's skip buttons jump (seconds), as set in the desktop viewer.</summary>
internal sealed record WebViewer(double Back, double Forward);

/// <summary>Move: what the camera can do when it comes to moving (null: it can't, or this PC has an older version).</summary>
internal sealed record WebCamera(bool Configured, string? Host, bool Ffmpeg, PtzInfo? Move = null);

internal sealed record WebRecording(
    bool Active, bool Stopping, string State, string Text, long? Since, string? File, long? FileSince,
    double? NextFileIn, double? NextFileProgress, string? Bitrate, string? Session, string? Error);

internal sealed record WebDisk(string Free, bool Low, string Folder);

internal sealed record WebDetection(
    bool Enabled, bool People, bool Vehicles, bool Animals, int Sensitivity, bool Gpu, string Status,
    string ScanStatus, bool Scanning, bool CloseUp);

internal sealed record WebRecordingSettings(
    bool Editable, string Format, bool Split, double Length, string Unit, bool AlignToClock, bool Audio, bool AutoStart);

internal sealed record WebPrune(bool Enabled, int Days);

internal sealed record WebRecordings(long From, long To, long Now, List<WebFile> Files);

/// <summary>A recording on the timeline. Check: "checked", "working", "outdated", "partial" or "none".</summary>
internal sealed record WebFile(
    string Name, long Start, long End, long Size, bool Active, string Check, string Summary, List<WebEvent> Events);

/// <summary>Something that moved: category (person / vehicle / animal), seconds into the file, how many.</summary>
/// <summary>
/// One find: category, start and end (seconds into the file), how many, and (1.11 on) the moment it was seen best and
/// where in the picture (x, y, w, h as shares), for its picture.
/// </summary>
internal sealed record WebEvent(string C, double S, double E, int N, double? T = null, double[]? B = null);

// ------------------------------------------------------------------ JSON sent by the page

internal sealed class WebSettingsUpdate
{
    public WebDetectionUpdate? Detection { get; set; }
    public WebRecordingUpdate? Recording { get; set; }
}

internal sealed class WebDetectionUpdate
{
    public bool? Enabled { get; set; }
    public bool? People { get; set; }
    public bool? Vehicles { get; set; }
    public bool? Animals { get; set; }
    public int? Sensitivity { get; set; }
    public bool? Gpu { get; set; }
}

internal sealed class WebRecordingUpdate
{
    public string? Format { get; set; }
    public bool? Split { get; set; }
    public double? Length { get; set; }
    public string? Unit { get; set; }
    public bool? AlignToClock { get; set; }
    public bool? Audio { get; set; }
    public bool? AutoStart { get; set; }
}

internal sealed class WebLogin
{
    public string? Password { get; set; }
    public bool Remember { get; set; }
}

/// <summary>A button that moves the camera is held (sent again and again), or let go; Hold names the press.</summary>
internal sealed class WebMoveRequest
{
    public double Pan { get; set; }
    public double Tilt { get; set; }
    public double Zoom { get; set; }
    public string? Hold { get; set; }
}

/// <summary>Go to a position saved in the camera; no preset: its home position.</summary>
internal sealed class WebGoToRequest
{
    public string? Preset { get; set; }
}

internal sealed class WebCheckRequest
{
    public List<string>? Files { get; set; }
}

/// <summary>
/// Times on the page are the PC's clock time, sent as milliseconds since 1970 as if that clock time were UTC: the
/// page shows them in UTC, so a phone in another time zone still sees the times the recordings were made at.
/// </summary>
internal static class WebTime
{
    public static long Ms(DateTime local) =>
        (long)(DateTime.SpecifyKind(local, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalMilliseconds;

    public static DateTime FromMs(long ms) =>
        DateTime.SpecifyKind(DateTime.UnixEpoch.AddMilliseconds(ms), DateTimeKind.Local);
}
