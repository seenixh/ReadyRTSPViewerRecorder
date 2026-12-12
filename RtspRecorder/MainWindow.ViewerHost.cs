using System.Collections.ObjectModel;
using System.Windows.Input;
using LibVLCSharp.Shared;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;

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
    string IViewerHost.FfmpegHint => "(see the Settings tab)";
    DateTime IViewerHost.ClockStart(RecordingFile file) => RecordingFile.TimeFromName(file.FileName) ?? file.Started;

    TimeSpan? IViewerHost.ActivityRange
    {
        get => ActivityRange;
        set => ActivityRange = value;
    }

    IDetectionView IViewerHost.Detections => _detections;
    bool IViewerHost.Shows(DetectionCategory category) => _settings.Detection.Shows(category);
    void IViewerHost.ScanForDetections(RecordingFile file) => ScanForDetections(file);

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
