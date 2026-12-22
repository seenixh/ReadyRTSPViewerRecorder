using System.Collections.ObjectModel;
using System.Windows.Input;
using LibVLCSharp.Shared;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using RtspRecorder.Services.Onvif;

namespace RtspRecorder;

// The viewer on this PC: it reads the recordings folder and plays the files directly.
public partial class MainWindow : IViewerHost
{
    LibVLC IViewerHost.LibVlc => _libVlc;
    AppSettings IViewerHost.Settings => _settings;
    bool IViewerHost.IsRemote => false;
    string IViewerHost.ViewerTitle => "Viewer — Ready RTSP Viewer/Recorder";

    bool IViewerHost.IsConnected => IsConnected;
    string? IViewerHost.LiveLocation => CurrentStreamUrl;
    RtspTransport IViewerHost.Transport => Transport;

    string IViewerHost.NotConnectedText(bool haveRecordings) => haveRecordings
        ? "Not connected. Click Connect to watch live, or use the timeline to replay the recording."
        : "Not connected. Click Connect to watch the stream, or open Files to play a recording.";

    void IViewerHost.ToggleConnection() => ToggleConnection();
    bool IViewerHost.HasSettings => true;
    void IViewerHost.OpenSettings() => OpenSettingsWindow();

    PtzInfo? IViewerHost.CameraMoves => CameraMoves;
    Task<string?> IViewerHost.MoveCameraAsync(CameraMove move, string hold) => Steering.MoveAsync(move, hold);
    Task<string?> IViewerHost.StopCameraAsync(string hold) => Steering.StopAsync(hold);
    Task<string?> IViewerHost.CameraGoToAsync(string? preset) => Steering.GoToAsync(preset);

    bool IViewerHost.IsRecording => IsRecording;
    bool IViewerHost.IsStoppingRecording => IsStoppingRecording;
    void IViewerHost.ToggleRecording() => ToggleRecording();
    (TimeSpan Remaining, double Progress)? IViewerHost.NextFileCountdown() => NextFileCountdown();
    IReadOnlyList<RecordingFile> IViewerHost.CurrentRecordingFiles => CurrentRecordingFiles;

    ObservableCollection<RecordingFile> IViewerHost.FolderFiles => FolderFiles;
    string IViewerHost.RecordingsFolder => RecordingsFolder;
    void IViewerHost.RefreshFolderFiles() => RefreshFolderFiles();

    IReadOnlyList<(string Path, DateTime Start, DateTime End, long Size)> IViewerHost.ListRecordings()
    {
        var folder = RecordingsFolder;
        var list = new List<(string, DateTime, DateTime, long)>();
        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var info in new DirectoryInfo(folder).EnumerateFiles())
                {
                    if (!IsVideoFile(info.Name)) continue;
                    var start = RecordingFile.TimeFromName(info.Name) ?? info.CreationTime;
                    list.Add((info.FullName, start, info.LastWriteTime, info.Length));
                }
            }
        }
        catch (Exception ex)
        {
            Log($"Viewer: couldn't list {folder}: {ex.Message}");
        }
        return list;
    }

    DateTime? IViewerHost.LastWrite(RecordingFile file)
    {
        try { return File.Exists(file.Path) ? File.GetLastWriteTime(file.Path) : null; }
        catch { return null; }
    }

    bool IViewerHost.Exists(RecordingFile file) => File.Exists(file.Path);
    (string Location, FromType Type) IViewerHost.MediaFor(RecordingFile file) => (file.Path, FromType.FromPath);
    string IViewerHost.FfmpegInput(RecordingFile file) => file.Path;
    string? IViewerHost.FfmpegPath => FfmpegPath;
    string IViewerHost.FfmpegHint => "(see Settings, Recording)";
    DateTime IViewerHost.ClockStart(RecordingFile file) => RecordingFile.TimeFromName(file.FileName) ?? file.Started;

    TimeSpan? IViewerHost.ActivityRange
    {
        get => ActivityRange;
        set => ActivityRange = value;
    }

    IDetectionView IViewerHost.Detections => _detections;
    bool IViewerHost.Shows(DetectionCategory category) => _settings.Detection.Shows(category);
    void IViewerHost.ScanForDetections(RecordingFile file) => ScanForDetections(file);

    Task<byte[]?> IViewerHost.PictureAsync(RecordingFile file, DetectedEvent found, CancellationToken ct) =>
        FfmpegPath is { } ffmpeg
            ? Thumbnails.GetAsync(ffmpeg, file.Path, Thumbnails.TimeOf(found), Thumbnails.BoxOf(found), ct)
            : Task.FromResult<byte[]?>(null);

    string IViewerHost.ClipFolder => ClipFolder;

    /// <summary>Clips go in a Clips folder inside the recordings folder (never deleted by the app).</summary>
    internal string ClipFolder => Path.Combine(RecordingsFolder, "Clips");

    async Task<(string? Path, string? Error)> IViewerHost.SaveClipAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        if (FfmpegPath is not { } ffmpeg) return (null, "Saving a clip needs FFmpeg (see Settings, Recording).");
        var parts = ClipMaker.PartsFor(ClipSources(), from, to);
        if (parts.Count == 0) return (null, "Nothing was recorded then.");
        var path = ClipMaker.FreePath(ClipFolder, ClipMaker.FileName(FilePrefix, from));
        var error = await ClipMaker.SaveAsync(ffmpeg, parts, path, ct);
        if (error != null) return (null, error);
        Log($"Saved a clip ({Format.Duration(to - from)}): {path}");
        return (path, null);
    }

    /// <summary>The recordings a clip can be made from, with the clock times each covers.</summary>
    private List<ClipMaker.Source> ClipSources()
    {
        var session = new Dictionary<string, RecordingFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in _sessionFiles) session[file.Path] = file;
        var list = new List<ClipMaker.Source>();
        foreach (var (path, start, lastWrite, _) in ((IViewerHost)this).ListRecordings())
        {
            var end = lastWrite;
            if (session.TryGetValue(path, out var f))
            {
                // The file being written: only what's on disk (the newest seconds aren't yet).
                end = f.IsActive ? DateTime.Now - TimeSpan.FromSeconds(4) : f.Ended ?? lastWrite;
            }
            if (end > start) list.Add(new ClipMaker.Source(path, start, end));
        }
        return list;
    }

    string IViewerHost.SnapshotFolder => SnapshotFolder;
    string IViewerHost.FilePrefix => FilePrefix;
    KeyGesture? IViewerHost.ViewerGesture => ViewerGesture;
    KeyGesture? IViewerHost.FullscreenViewerGesture => FullscreenViewerGesture;
    void IViewerHost.OnFullscreenViewerShortcut() => OnFullscreenViewerShortcut();
    void IViewerHost.Log(string message) => Log(message);

    event Action? IViewerHost.StreamStateChanged
    {
        add => StreamStateChanged += value;
        remove => StreamStateChanged -= value;
    }

    event Action<string>? IViewerHost.DetectionsChanged
    {
        add => DetectionsChanged += value;
        remove => DetectionsChanged -= value;
    }

    // The main window shows its own messages.
    event Action<string>? IViewerHost.StatusMessage { add { } remove { } }
}
