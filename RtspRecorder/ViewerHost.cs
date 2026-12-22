using System.Collections.ObjectModel;
using System.Windows.Input;
using LibVLCSharp.Shared;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using RtspRecorder.Services.Onvif;

namespace RtspRecorder;

/// <summary>
/// Where the viewer gets its pictures, recordings and marks from: this PC's own recorder (the main window), or a
/// PC running the full app, over the network (the viewer app, <see cref="Services.Remote.RemoteRecorder"/>).
/// </summary>
internal interface IViewerHost
{
    LibVLC LibVlc { get; }

    /// <summary>The viewer's own preferences (volume, jump lengths …).</summary>
    AppSettings Settings { get; }

    /// <summary>Recordings and the live picture come from another PC (the viewer app).</summary>
    bool IsRemote { get; }

    /// <summary>The viewer's window title.</summary>
    string ViewerTitle { get; }

    // ---------------------------------------------------------------- live

    /// <summary>The live picture is wanted (and, for the viewer app, the recorder can be reached).</summary>
    bool IsConnected { get; }

    /// <summary>What the player opens for the live picture, or null.</summary>
    string? LiveLocation { get; }

    RtspTransport Transport { get; }

    /// <summary>What the viewer says while there's no live picture, e.g. "Not connected. Click Connect …".</summary>
    string NotConnectedText(bool haveRecordings);

    void ToggleConnection();

    /// <summary>The app has a Settings page (the full app does; the viewer app's settings are its Connection window,
    /// which Connect already opens).</summary>
    bool HasSettings { get; }

    /// <summary>Opens the Settings page in its own window (or brings that window forward).</summary>
    void OpenSettings();

    // ---------------------------------------------------------------- moving the camera

    /// <summary>What the camera can do when it comes to moving; null when it can't be moved.</summary>
    PtzInfo? CameraMoves { get; }

    /// <summary>A button that moves the camera is held (called again and again until it's let go; <paramref name="hold"/>
    /// names this press). Null, or what went wrong.</summary>
    Task<string?> MoveCameraAsync(CameraMove move, string hold);

    Task<string?> StopCameraAsync(string hold);

    /// <summary>Goes to a position saved in the camera (null: its home position). Null, or what went wrong.</summary>
    Task<string?> CameraGoToAsync(string? preset);

    // ---------------------------------------------------------------- recording

    bool IsRecording { get; }
    bool IsStoppingRecording { get; }
    void ToggleRecording();
    (TimeSpan Remaining, double Progress)? NextFileCountdown();

    /// <summary>The files of the current (or most recent) recording, oldest first.</summary>
    IReadOnlyList<RecordingFile> CurrentRecordingFiles { get; }

    // ---------------------------------------------------------------- recordings

    /// <summary>The recordings list (newest first).</summary>
    ObservableCollection<RecordingFile> FolderFiles { get; }

    /// <summary>Where the recordings are (shown above the list).</summary>
    string RecordingsFolder { get; }

    void RefreshFolderFiles();

    /// <summary>Every recording with when it starts and when it was last written to.</summary>
    IReadOnlyList<(string Path, DateTime Start, DateTime End, long Size)> ListRecordings();

    /// <summary>When a file of the current recording was last written to (for one that ended without saying so).</summary>
    DateTime? LastWrite(RecordingFile file);

    bool Exists(RecordingFile file);

    /// <summary>What the player opens to play a recording.</summary>
    (string Location, FromType Type) MediaFor(RecordingFile file);

    /// <summary>The recording as FFmpeg reads it (for frame-by-frame steps back).</summary>
    string FfmpegInput(RecordingFile file);

    string? FfmpegPath { get; }

    /// <summary>Where to get FFmpeg if it's missing (finishes "Going back frame by frame needs FFmpeg …").</summary>
    string FfmpegHint { get; }

    /// <summary>When a recording starts, from its name or else what's known about the file.</summary>
    DateTime ClockStart(RecordingFile file);

    /// <summary>The timeline's period, kept while the app runs.</summary>
    TimeSpan? ActivityRange { get; set; }

    // ---------------------------------------------------------------- people and vehicles

    IDetectionView Detections { get; }
    bool Shows(DetectionCategory category);
    void ScanForDetections(RecordingFile file);

    /// <summary>A small picture (JPEG) of what was found, for the Activity list; null if there's none (yet).</summary>
    Task<byte[]?> PictureAsync(RecordingFile file, DetectedEvent found, CancellationToken ct);

    // ---------------------------------------------------------------- clips

    /// <summary>Where clips are saved.</summary>
    string ClipFolder { get; }

    /// <summary>Saves <paramref name="from"/>..<paramref name="to"/> as a clip: where it went, or why not.</summary>
    Task<(string? Path, string? Error)> SaveClipAsync(DateTime from, DateTime to, CancellationToken ct);

    // ---------------------------------------------------------------- snapshots, shortcuts, log

    string SnapshotFolder { get; }
    string FilePrefix { get; }
    KeyGesture? ViewerGesture { get; }
    KeyGesture? FullscreenViewerGesture { get; }
    void OnFullscreenViewerShortcut();
    void Log(string message);

    event Action? StreamStateChanged;
    event Action<string>? DetectionsChanged;

    /// <summary>Something to tell whoever is watching (shown at the bottom of the viewer for a moment).</summary>
    event Action<string>? StatusMessage;
}

/// <summary>What was found in each recording (by path), as the viewer reads it.</summary>
internal interface IDetectionView
{
    IReadOnlyList<DetectedEvent>? EventsFor(string videoPath);
    bool IsLoaded(string videoPath);
    bool IsWorkingOn(string videoPath);
    bool IsOutdated(string videoPath);
}
