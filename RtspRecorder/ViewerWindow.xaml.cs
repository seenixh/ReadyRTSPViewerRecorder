using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using Brush = System.Windows.Media.Brush;
using Size = System.Windows.Size;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace RtspRecorder;

/// <summary>
/// Large viewer with DVR-style controls: watch the stream live, or rewind through the current recording and
/// play it back, then return to live. Replay reads the recording files directly, including the one FFmpeg is
/// still writing, so you can watch something that happened a few seconds ago while recording continues.
/// Older recordings can be played from the recordings list.
/// </summary>
public partial class ViewerWindow : Window
{
    /// <summary>Seeking closer than this to "now" returns to live (the newest seconds aren't on disk yet).</summary>
    private static readonly TimeSpan LiveEdge = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan BigStep = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HideControlsAfter = TimeSpan.FromSeconds(2);
    private static readonly int[] StepPresets = [1, 3, 5, 10, 15, 30, 60, 120, 300, 600];

    private enum Mode
    {
        /// <summary>The live stream.</summary>
        Live,
        /// <summary>The current (or most recent) recording, on its own timeline.</summary>
        Replay,
        /// <summary>A recording picked from the recordings list.</summary>
        File,
    }

    private readonly IViewerHost _host;
    private readonly VlcMediaPlayer _player;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _seekDebounce;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _hideControlsTimer;

    // LibVLC calls run one after another off the UI thread (Play/Stop can block).
    private readonly object _queueLock = new();
    private Task _queue = Task.CompletedTask;

    private Mode _mode = Mode.Live;

    // Every Play request gets a new generation. The player's state is only acted on once the Play call for
    // the current generation has returned, so an "ended" state left over from the previous media is ignored.
    private int _generation;
    private int _startedGeneration = -1;
    private int _handledEndGeneration = -1;

    // Live
    private bool _liveActive;           // a live connection was requested and not stopped
    private bool _livePlaying;          // pictures are arriving
    private int _liveAttempt;
    private DateTime? _liveFrozenAt;     // live was paused at this moment; Play continues from the recording

    // Replay and file playback
    private RecordingFile? _replayFile;
    private DateTime _replayBase;        // wall-clock time at the start of _replayFile
    private bool _replayPaused;
    private bool _replayEnded;
    private DateTime _replayTarget;      // shown until the player reports its own position
    private long _replayExpectedMs;
    private DateTime _replayIssuedAt;
    private long _fileLengthMs;          // length of the file in File mode, once the player knows it
    private bool _pauseWhenPlaying;      // frame-by-frame from live: stop on the first picture

    // Frame by frame. The player steps forward itself; going back shows exact frames decoded by FFmpeg as a
    // still over the video (LibVLC 3 can't step back, and its paused seeks land on keyframes).
    private double? _stillSeconds;       // time in the file of the still frame on screen
    private int _pendingFrameSteps;      // steps asked for while a frame was still being decoded
    private bool _frameStepRunning;
    private CancellationTokenSource? _frameCts;
    private int _playerFrameSteps;       // forward steps the player made since the last seek or pause

    // Jump lengths for the back / forward buttons and ← / →
    private TimeSpan _backStep;
    private TimeSpan _forwardStep;

    // UI
    private bool _dragging;
    private bool _updatingSlider;
    private DateTime _pendingSeek;
    private bool _fullscreen;
    private WindowState _restoreState;
    private WindowStyle _restoreStyle;
    private bool _startFullscreen;
    private ResizeMode _restoreResize;
    private bool _controlsHidden;
    private Point? _lastMousePoint;
    private Window? _overlayWindow;
    private bool _filesOpen;
    private int _openPopups;             // context menus and dialogs: the full-screen controls stay up meanwhile
    private int _tick;
    private bool _clipWindowOpen;

    // How much time the timeline and its activity bar cover: null = the current recording (the default), or the
    // last so many minutes / hours, across all the recordings in the folder.
    private static readonly (string Label, TimeSpan Length)[] RangePresets =
    [
        ("15 minutes", TimeSpan.FromMinutes(15)), ("30 minutes", TimeSpan.FromMinutes(30)),
        ("60 minutes", TimeSpan.FromMinutes(60)), ("120 minutes", TimeSpan.FromMinutes(120)),
        ("6 hours", TimeSpan.FromHours(6)), ("12 hours", TimeSpan.FromHours(12)), ("24 hours", TimeSpan.FromHours(24)),
        ("36 hours", TimeSpan.FromHours(36)), ("48 hours", TimeSpan.FromHours(48)), ("72 hours", TimeSpan.FromHours(72)),
        ("96 hours", TimeSpan.FromHours(96)),
    ];
    private static readonly TimeSpan RescanFolderEvery = TimeSpan.FromSeconds(15);
    private TimeSpan? _range;
    private List<RangeFile> _scanned = [];
    private DateTime _scannedAt = DateTime.MinValue;
    private string? _scannedFolder;
    private bool _preloading;
    private List<RecordingFile> _rangeToCheck = [];

    /// <summary>A recording on the timeline when it covers a period: when it starts and ends, and whether it's part
    /// of the current recording (which replays on its own terms: it keeps up with the file being written).</summary>
    private readonly record struct RangeFile(RecordingFile File, DateTime Start, DateTime End, bool InRecording);

    internal ViewerWindow(IViewerHost main)
    {
        InitializeComponent();
        _host = main;
        Title = main.ViewerTitle;
        if (main.IsRemote)
        {
            // The recordings are on another PC: no folder or file to open here.
            OpenFolderButton.Visibility = Visibility.Collapsed;
            OpenFileExternallyItem.Visibility = Visibility.Collapsed;
            ShowFileInFolderItem.Visibility = Visibility.Collapsed;
            NoFilesText.Text = "No recordings on the recording PC yet.";
        }

        _player = new VlcMediaPlayer(main.LibVlc)
        {
            EnableHardwareDecoding = true,
            // Keep keyboard and mouse with this window so the shortcuts work while the video has the mouse.
            EnableKeyInput = false,
            EnableMouseInput = false,
        };
        _player.Playing += (_, _) => Dispatcher.InvokeAsync(OnPlayerPlaying);

        VolumeSlider.Value = Math.Clamp(main.Settings.ViewerVolume, 0, 125);
        MuteToggle.IsChecked = main.Settings.ViewerMuted;
        UpdateVolumeUi();

        _backStep = TimeSpan.FromSeconds(AppSettings.ClampStep(main.Settings.ViewerBackSeconds));
        _forwardStep = TimeSpan.FromSeconds(AppSettings.ClampStep(main.Settings.ViewerForwardSeconds));
        BackButton.ContextMenu = BuildStepMenu(back: true);
        ForwardButton.ContextMenu = BuildStepMenu(back: false);
        // The jump length can be changed even while the button can't be used.
        ContextMenuService.SetShowOnDisabled(BackButton, true);
        ContextMenuService.SetShowOnDisabled(ForwardButton, true);
        UpdateStepUi();
        SetUpSpeed();
        SetUpMoving();

        FilesListBox.ItemsSource = main.FolderFiles;
        main.FolderFiles.CollectionChanged += OnFolderFilesChanged;
        _filesOpen = main.Settings.ViewerFilesOpen;
        FilesToggle.IsChecked = _filesOpen;
        UpdateFilesPanel();

        LiveOverlay.Settings = main.Settings.Overlay;

        _range = main.ActivityRange;
        RangeButton.ContextMenu = BuildRangeMenu();
        UpdateRangeUi();
        BuildKindToggles();
        UpdateKindsUi();
        SettingsButton.Visibility = main.HasSettings ? Visibility.Visible : Visibility.Collapsed;

        TimelineSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _dragging = true));
        TimelineSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            _dragging = false;
            SeekToSlider();
        }));

        _seekDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _seekDebounce.Tick += (_, _) =>
        {
            _seekDebounce.Stop();
            SeekTo(_pendingSeek);
        };

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusText.Text = "";
        };

        _hideControlsTimer = new DispatcherTimer { Interval = HideControlsAfter };
        _hideControlsTimer.Tick += (_, _) => TryHideControls();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => OnTick();

        _host.StreamStateChanged += OnStreamStateChanged;
        _host.DetectionsChanged += OnDetectionsChanged;
        _host.StatusMessage += ShowStatus;
        Marks.MarkClicked += JumpTo; // (during auto play, it goes on from there)
        Marks.View = _host.Settings.ViewerTimelineView;
        SetUpActivity();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        VideoView.MediaPlayer = _player;
        _timer.Start();
        GoLive();
        WatchPending();
        if (_startFullscreen)
        {
            // After everything else has loaded (the picture's overlay window included).
            _startFullscreen = false;
            Dispatcher.BeginInvoke(() => { if (!_fullscreen) ToggleFullscreen(); }, DispatcherPriority.Background);
        }
    }

    internal bool IsFullscreen => _fullscreen;

    /// <summary>A recording is being played (not the live picture).</summary>
    internal bool IsWatchingRecording => _mode != Mode.Live;

    /// <summary>Switches to full screen (as soon as the window is up, if it isn't yet).</summary>
    internal void EnterFullscreen()
    {
        if (!IsLoaded) _startFullscreen = true;
        else if (!_fullscreen) ToggleFullscreen();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _host.Settings.ViewerVolume = (int)Math.Round(VolumeSlider.Value);
        _host.Settings.ViewerMuted = MuteToggle.IsChecked == true;
        _host.Settings.ViewerFilesOpen = _filesOpen;
        StopMoving();
        _host.Settings.Save();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _seekDebounce.Stop();
        _statusTimer.Stop();
        _hideControlsTimer.Stop();
        _host.StreamStateChanged -= OnStreamStateChanged;
        _host.DetectionsChanged -= OnDetectionsChanged;
        WatchedFinds.Changed -= OnWatchedChanged;
        _host.StatusMessage -= ShowStatus;
        _host.FolderFiles.CollectionChanged -= OnFolderFilesChanged;
        FilesListBox.ItemsSource = null;
        LiveOverlay.Settings = null;
        _frameCts?.Cancel();
        _generation++;

        var stop = Enqueue(() => _player.Stop());
        if (stop.Wait(TimeSpan.FromSeconds(3)))
        {
            VideoView.MediaPlayer = null;
            _player.Dispose();
        }
        base.OnClosed(e);
    }

    // ------------------------------------------------------------------ player plumbing

    private Task Enqueue(Action action)
    {
        lock (_queueLock)
        {
            _queue = _queue.ContinueWith(_ =>
            {
                try { action(); }
                catch (Exception ex) { Dispatcher.InvokeAsync(() => _host.Log("Viewer: " + ex.Message)); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return _queue;
        }
    }

    /// <summary>Starts new media for a new generation (anything still queued for older generations is skipped).</summary>
    private void StartMedia(Func<Media> createMedia)
    {
        int generation = ++_generation;
        LiveOverlay.VideoSize = Size.Empty; // until the new picture's size is known
        float rate = PlayerRate; // (the speed for a recording, 1 for live: the player may keep the last media's)
        Enqueue(() =>
        {
            if (generation != Volatile.Read(ref _generation)) return;
            using (var media = createMedia()) _player.Play(media);
            if (Math.Abs(_player.Rate - rate) > 0.001f) _player.SetRate(rate);
            Dispatcher.InvokeAsync(() =>
            {
                if (generation == _generation) _startedGeneration = generation;
            });
        });
    }

    private void StopMedia()
    {
        _generation++;
        Enqueue(() => _player.Stop());
    }

    private void OnPlayerPlaying()
    {
        if (_mode == Mode.Live)
        {
            if (!_liveActive) return;
            _livePlaying = true;
            _liveAttempt = 0;
            if (_announceLive) ShowNote("LIVE VIEW ACTIVE");
            _announceLive = false;
        }
        else if (_pauseWhenPlaying)
        {
            // Frame by frame was started from live: hold the first picture.
            _pauseWhenPlaying = false;
            _replayPaused = true;
            Enqueue(() => _player.SetPause(true));
        }
        HidePlaceholder();
        ApplyAudio();
        ApplyRate();
        UpdateUi();
    }

    /// <summary>Checks the player's state for the current media: end of a file, or a dropped stream.</summary>
    private void CheckPlayerState()
    {
        if (_startedGeneration != _generation || _handledEndGeneration == _generation) return;

        var state = _player.State;
        if (state is not (VLCState.Ended or VLCState.Error)) return;

        _handledEndGeneration = _generation;
        bool error = state == VLCState.Error;
        if (_mode == Mode.Live) OnLiveLost(error ? "Couldn't play the stream" : "The stream stopped");
        else OnReplayEnded(error);
    }

    // ------------------------------------------------------------------ live

    private void GoLive()
    {
        ClearStill(keepPictureBriefly: true);
        _playerFrameSteps = 0;
        _mode = Mode.Live;
        _liveFrozenAt = null;
        _replayFile = null;
        _replayPaused = false;
        _replayEnded = false;
        _pauseWhenPlaying = false;
        _seekDebounce.Stop();

        var url = _host.IsConnected ? _host.LiveLocation : null;
        if (url == null)
        {
            _liveActive = false;
            _livePlaying = false;
            StopMedia();
            ShowPlaceholder(_host.NotConnectedText(_host.CurrentRecordingFiles.Count > 0 || (_range != null && RangeFiles().Count > 0)));
            UpdateUi();
            return;
        }

        _liveActive = true;
        _livePlaying = false;
        ShowPlaceholder("Connecting…");
        int caching = _host.Settings.NetworkCachingMs;
        bool forceTcp = _host.Transport == RtspTransport.Tcp; // see MainWindow.PlayPreview for why Auto doesn't force TCP
        var libVlc = _host.LibVlc;
        StartMedia(() =>
        {
            var media = new Media(libVlc, url, FromType.FromLocation);
            media.AddOption($":network-caching={caching}");
            if (forceTcp) media.AddOption(":rtsp-tcp");
            return media;
        });
        UpdateUi();
    }

    private async void OnLiveLost(string reason)
    {
        if (_mode != Mode.Live || !_liveActive) return;
        int generation = _generation;
        _livePlaying = false;
        _liveAttempt++;
        int delay = Math.Min(30, 2 * _liveAttempt);
        ShowPlaceholder($"{reason}.\nTrying again in {delay} seconds…");
        UpdateUi();

        await Task.Delay(TimeSpan.FromSeconds(delay));
        if (_mode == Mode.Live && _liveActive && generation == _generation && _host.IsConnected) GoLive();
    }

    private void OnStreamStateChanged()
    {
        _scannedAt = DateTime.MinValue; // files may have started or finished: look at the folder again
        if (_mode == Mode.Live && _liveFrozenAt == null)
        {
            // Follow the main window's connection: Connect/Disconnect here or there.
            if (_host.IsConnected != _liveActive) GoLive();
            // Still no live picture: why may have changed (the viewer app: can't reach the recording PC, password …).
            else if (!_liveActive)
                ShowPlaceholder(_host.NotConnectedText(_host.CurrentRecordingFiles.Count > 0 || (_range != null && RangeFiles().Count > 0)));
        }
        else if (_mode == Mode.Replay && _replayFile != null && IndexOf(_host.CurrentRecordingFiles, _replayFile) < 0)
        {
            // A new recording replaced the one being replayed.
            GoLive();
        }
        UpdateUi();
    }

    // ------------------------------------------------------------------ timeline and replay

    /// <summary>
    /// What the timeline covers: the chosen period, or the current recording, or the file being played from the
    /// list (when there's no period, or the file is older than it).
    /// </summary>
    private (DateTime Start, DateTime End)? Timeline() =>
        RangeShown ? RangeWindow() : _mode == Mode.File ? FileTimeline() : RecordingTimeline();

    /// <summary>
    /// What the slider and the activity bar show: the timeline, or in Lines paged (with more than one page) only the
    /// page's part of it, zoomed in so its finds spread out: the pages follow on from each other, the first from the
    /// timeline's start and the last to its end (worked out with the finds, in <see cref="UpdateDetectionMarks"/>).
    /// </summary>
    private (DateTime Start, DateTime End)? ShownTimeline() => Shown(Timeline());

    private (DateTime Start, DateTime End)? Shown((DateTime Start, DateTime End)? timeline)
    {
        if (timeline is not { } t || _zoom is not { } zoom) return timeline;
        var start = zoom.Start is { } from && from > t.Start ? from : t.Start;
        var end = zoom.End is { } to && to < t.End ? to : t.End;
        return end > start ? (start, end) : t;
    }

    /// <summary>Lines paged: the page's part of the timeline, which the slider and the activity bar show (null: all of
    /// it). A null end is the timeline's own (the first page starts with it, the last ends with it: "Now").</summary>
    private (DateTime? Start, DateTime? End)? _zoom;

    /// <summary>The timeline covers the chosen period (a file played from the list has to be in it).</summary>
    private bool RangeShown => _range != null && (_mode != Mode.File || _replayFile == null || FileInRange(_replayFile));

    /// <summary>The chosen period, up to now.</summary>
    private (DateTime Start, DateTime End) RangeWindow()
    {
        var now = DateTime.Now;
        return (now - (_range ?? TimeSpan.Zero), now);
    }

    private bool FileInRange(RecordingFile file)
    {
        var from = RangeWindow().Start;
        if (ReferenceEquals(file, _replayFile) && _fileLengthMs > 0)
            return _replayBase + TimeSpan.FromMilliseconds(_fileLengthMs) > from;
        foreach (var f in ScannedFiles())
            if (string.Equals(f.File.Path, file.Path, StringComparison.OrdinalIgnoreCase)) return f.End > from;
        return ClockStart(file) > from;
    }

    /// <summary>The recordings in the chosen period, oldest first: the current recording's files and the folder's.</summary>
    private List<RangeFile> RangeFiles() => FilesFrom(RangeWindow().Start);

    /// <summary>The recordings that end after <paramref name="from"/>, oldest first: the current recording's files and the folder's.</summary>
    private List<RangeFile> FilesFrom(DateTime from)
    {
        var list = new List<RangeFile>();
        var session = _host.CurrentRecordingFiles;
        var sessionPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in session)
        {
            sessionPaths.Add(f.Path);
            var end = f.Ended ?? (f.IsActive ? DateTime.Now : _host.LastWrite(f) ?? f.Started);
            if (end > from) list.Add(new RangeFile(f, f.Started, end, InRecording: true));
        }
        foreach (var f in ScannedFiles())
        {
            if (f.End > from && !sessionPaths.Contains(f.File.Path)) list.Add(f);
        }
        list.Sort((a, b) => a.Start.CompareTo(b.Start));
        return list;
    }

    /// <summary>
    /// Every recording in the recordings folder with when it starts (from its name) and ends (when it was last
    /// written to), looked at again every few seconds.
    /// </summary>
    private List<RangeFile> ScannedFiles()
    {
        var folder = _host.RecordingsFolder;
        if (DateTime.Now - _scannedAt < RescanFolderEvery && string.Equals(folder, _scannedFolder, StringComparison.OrdinalIgnoreCase))
            return _scanned;
        _scannedAt = DateTime.Now;
        _scannedFolder = folder;

        // The same objects as before and as the recordings list, so a file keeps its place in the list and plays on.
        var known = new Dictionary<string, RecordingFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in _scanned) known.TryAdd(f.File.Path, f.File);
        foreach (var f in _host.FolderFiles) known[f.Path] = f;

        var list = new List<RangeFile>();
        foreach (var (path, start, lastWrite, size) in _host.ListRecordings())
        {
            var end = lastWrite;
            if (end < start + TimeSpan.FromSeconds(1)) end = start + TimeSpan.FromSeconds(1);
            var file = known.TryGetValue(path, out var k) ? k : new RecordingFile(path, start) { Size = size };
            list.Add(new RangeFile(file, ClockStart(file), end, InRecording: false));
        }
        _scanned = list;
        return list;
    }

    /// <summary>Start and end of the current (or most recent) recording, in wall-clock time.</summary>
    private (DateTime Start, DateTime End)? RecordingTimeline()
    {
        var files = _host.CurrentRecordingFiles;
        if (files.Count == 0) return null;

        var start = files[0].Started;
        var last = files[^1];
        var end = _host.IsRecording ? DateTime.Now : last.Ended ?? DateTime.Now;
        if (end <= start) end = start.AddSeconds(1);
        return (start, end);
    }

    private (DateTime Start, DateTime End)? FileTimeline()
    {
        if (_replayFile == null || _fileLengthMs <= 0) return null;
        return (_replayBase, _replayBase + TimeSpan.FromMilliseconds(_fileLengthMs));
    }

    /// <summary>The wall-clock moment currently on screen.</summary>
    private DateTime CurrentPosition()
    {
        if (_mode == Mode.Live) return _liveFrozenAt ?? DateTime.Now;
        if (_replayFile == null) return _replayTarget;
        if (_stillSeconds is { } still) return _replayBase + TimeSpan.FromSeconds(still);

        // Until the player has actually jumped to the requested point, show the requested point.
        long time = _player.Time;
        bool settled = time >= 0 && (time >= _replayExpectedMs - 1500 || DateTime.Now - _replayIssuedAt > TimeSpan.FromSeconds(3));
        return settled ? _replayBase + TimeSpan.FromMilliseconds(time) : _replayTarget;
    }

    private void SeekTo(DateTime target)
    {
        if (RangeShown) SeekInRange(target);
        else if (_mode == Mode.File) SeekInFile(target);
        else SeekInRecording(target);
    }

    /// <summary>
    /// Plays the recording of the chosen period that covers <paramref name="target"/>. A gap between recordings
    /// skips ahead to the next one; past the last one is live.
    /// </summary>
    private void SeekInRange(DateTime target, bool stayBehindLive = false)
    {
        var (from, now) = RangeWindow();
        if (target < from) target = from;
        if (target > now) target = now;

        if (_host.IsConnected && !stayBehindLive && now - target < LiveEdge)
        {
            if (_mode != Mode.Live || _liveFrozenAt != null || !_livePlaying) GoLive();
            return;
        }

        var files = RangeFiles();
        RangeFile? hit = null;
        foreach (var f in files)
        {
            if (target < f.Start)
            {
                hit = f; // nothing was recorded then: on to the next recording
                target = f.Start;
                break;
            }
            if (target < f.End)
            {
                hit = f;
                break;
            }
        }

        if (hit is not { } file)
        {
            if (_mode != Mode.Live && _host.IsConnected && !stayBehindLive) GoLive();
            else ShowStatus(files.Count == 0 ? $"Nothing was recorded in the {RangeName(_range)}." : "Nothing was recorded after this.");
            return;
        }
        if (file.InRecording)
        {
            SeekInRecording(target, stayBehindLive);
            return;
        }

        var offset = target - file.Start;
        var max = file.End - file.Start - TimeSpan.FromSeconds(1);
        if (offset > max) offset = max;
        if (offset < TimeSpan.Zero) offset = TimeSpan.Zero;
        PlayFile(file.File, offset, Mode.File);
    }

    private void SeekInFile(DateTime target)
    {
        if (_replayFile == null) return;
        var offset = target - _replayBase;
        if (_fileLengthMs > 0)
        {
            var max = TimeSpan.FromMilliseconds(_fileLengthMs) - TimeSpan.FromSeconds(1);
            if (offset > max) offset = max;
        }
        if (offset < TimeSpan.Zero) offset = TimeSpan.Zero;
        PlayFile(_replayFile, offset, Mode.File);
    }

    private void SeekInRecording(DateTime target, bool stayBehindLive = false)
    {
        var timeline = RecordingTimeline();
        if (timeline is null)
        {
            ShowStatus(_host.IsRecording ? "The recording is just starting…" : "Start recording to be able to rewind.");
            return;
        }

        var (start, end) = timeline.Value;
        if (target < start) target = start;

        if (_host.IsRecording && end - target < LiveEdge)
        {
            if (_host.IsConnected && !stayBehindLive)
            {
                GoLive();
                return;
            }
            target = end - LiveEdge;
        }
        if (target > end) target = end;

        // Find the file that covers the target. Gaps (while the camera was reconnecting) jump to the next file.
        var files = _host.CurrentRecordingFiles;
        RecordingFile file = files[^1];
        foreach (var f in files)
        {
            var fileEnd = f.Ended ?? DateTime.Now;
            if (target < f.Started)
            {
                file = f;
                target = f.Started;
                break;
            }
            if (target < fileEnd)
            {
                file = f;
                break;
            }
        }

        var offset = target - file.Started;
        if (file.IsActive)
        {
            // Stay a few seconds behind what FFmpeg has written.
            var maxOffset = DateTime.Now - file.Started - LiveEdge;
            if (offset > maxOffset) offset = maxOffset;
        }
        else if (file.Ended is { } ended && offset > ended - file.Started - TimeSpan.FromSeconds(1))
        {
            offset = ended - file.Started - TimeSpan.FromSeconds(1);
        }
        if (offset < TimeSpan.Zero) offset = TimeSpan.Zero;

        PlayFile(file, offset, Mode.Replay);
    }

    /// <summary>Plays <paramref name="file"/> from <paramref name="offset"/>, as part of the recording or on its own.</summary>
    private void PlayFile(RecordingFile file, TimeSpan offset, Mode mode)
    {
        bool sameFile = _mode == mode && ReferenceEquals(file, _replayFile);
        bool canSeekInPlace = sameFile && !file.IsActive && !_replayEnded && _startedGeneration == _generation
                              && _player.State is VLCState.Playing or VLCState.Paused;

        if (!sameFile) _fileLengthMs = 0;
        // A still frame stays up for a moment so the old picture doesn't flash before the new one arrives.
        ClearStill(keepPictureBriefly: true);
        _playerFrameSteps = 0;
        _mode = mode;
        _liveActive = false;
        _livePlaying = false;
        _announceLive = false;
        _liveFrozenAt = null;
        _pauseWhenPlaying = false;
        _replayPaused = false;
        _replayEnded = false;
        _replayFile = file;
        _replayBase = mode == Mode.File ? ClockStart(file) : file.Started;
        _replayTarget = _replayBase + offset;
        _replayExpectedMs = (long)offset.TotalMilliseconds;
        _replayIssuedAt = DateTime.Now;

        if (canSeekInPlace)
        {
            long ms = _replayExpectedMs;
            Enqueue(() =>
            {
                // Resume first: a seek while paused shows a half-decoded picture until the next keyframe,
                // while a seek during playback lands exactly.
                if (_player.State == VLCState.Paused) _player.SetPause(false);
                _player.Time = ms;
            });
        }
        else
        {
            // A file that is still being written is reopened, because the player only knows the length it had
            // when it was opened.
            ShowPlaceholder("Loading the recording…");
            var (location, type) = _host.MediaFor(file);
            double seconds = offset.TotalSeconds;
            var libVlc = _host.LibVlc;
            StartMedia(() =>
            {
                var media = new Media(libVlc, location, type);
                if (seconds > 0.05) media.AddOption(":start-time=" + seconds.ToString("0.###", CultureInfo.InvariantCulture));
                return media;
            });
        }
        SelectInList(file);
        UpdateUi();
    }

    private void OnReplayEnded(bool error)
    {
        if (_mode == Mode.Live || _replayFile == null) return;

        if (error)
        {
            _replayEnded = true;
            ShowPlaceholder($"Couldn't play {_replayFile.FileName}.");
            _host.Log($"Viewer: couldn't play {_replayFile.Path}");
            UpdateUi();
            return;
        }

        if (_mode == Mode.File)
        {
            // Carry on with the next recording in the folder, like one long recording.
            var next = NextFolderFile(_replayFile);
            if (next != null)
            {
                PlayFromList(next, announce: false);
            }
            else
            {
                _replayEnded = true;
                ShowPlaceholder(_host.IsConnected
                    ? "That was the newest recording. Press Live to go back to the live stream."
                    : "That was the newest recording.");
                UpdateUi();
            }
            return;
        }

        var files = _host.CurrentRecordingFiles;
        int index = IndexOf(files, _replayFile);

        if (index >= 0 && _replayFile.IsActive)
        {
            // Caught up with what's been written so far.
            if (_host.IsConnected) GoLive();
            else SeekInRecording(DateTime.Now - LiveEdge - TimeSpan.FromSeconds(2));
        }
        else if (index >= 0 && index + 1 < files.Count)
        {
            PlayFile(files[index + 1], TimeSpan.Zero, Mode.Replay);
        }
        else
        {
            _replayEnded = true;
            ShowPlaceholder(_host.IsConnected
                ? "End of the recording. Press Live to go back to the live stream."
                : "End of the recording.");
            UpdateUi();
        }
    }

    private static int IndexOf(IReadOnlyList<RecordingFile> files, RecordingFile file)
    {
        for (int i = 0; i < files.Count; i++)
            if (ReferenceEquals(files[i], file) || string.Equals(files[i].Path, file.Path, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private void Step(TimeSpan delta)
    {
        if (_mode == Mode.Live && delta > TimeSpan.Zero)
        {
            ShowStatus(WatchingLive ? "This is live: there's nothing ahead to jump to." : "There's nothing ahead to jump to.");
            return;
        }
        SeekTo(CurrentPosition() + delta);
    }

    private void SeekToSlider()
    {
        var timeline = ShownTimeline();
        if (timeline is null) return;
        SeekTo(timeline.Value.Start + TimeSpan.FromSeconds(TimelineSlider.Value));
    }

    private void TogglePause()
    {
        if (_mode == Mode.Live)
        {
            if (_liveFrozenAt == null)
            {
                if (!_livePlaying) return;
                _liveFrozenAt = DateTime.Now;
                Enqueue(() =>
                {
                    if (_player.CanPause)
                    {
                        _player.SetPause(true);
                    }
                    else
                    {
                        _player.Stop();
                        Dispatcher.InvokeAsync(() => ShowPlaceholder("Paused."));
                    }
                });
            }
            else
            {
                // Carry on from the moment of the pause, out of the recording (now behind live).
                var frozenAt = _liveFrozenAt.Value;
                _liveFrozenAt = null;
                if (_host.IsRecording && RecordingTimeline() != null) SeekInRecording(frozenAt);
                else GoLive();
            }
        }
        else if (_replayEnded)
        {
            GoToStart();
        }
        else if (_stillSeconds is { } still && _replayFile != null)
        {
            // Play on from the frame on screen.
            PlayFile(_replayFile, TimeSpan.FromSeconds(still), _mode);
        }
        else
        {
            _replayPaused = !_replayPaused;
            _playerFrameSteps = 0;
            bool pause = _replayPaused;
            Enqueue(() => _player.SetPause(pause));
        }
        UpdateUi();
    }

    /// <summary>Home: the start of the file being played, or of the recording.</summary>
    private void GoToStart()
    {
        if (_mode == Mode.File && _replayFile != null)
        {
            PlayFile(_replayFile, TimeSpan.Zero, Mode.File);
            return;
        }
        var files = _host.CurrentRecordingFiles;
        if (files.Count > 0) PlayFile(files[0], TimeSpan.Zero, Mode.Replay);
    }

    // ------------------------------------------------------------------ frame by frame

    private void StepFrame(bool forward)
    {
        if (_mode == Mode.Live)
        {
            if (_host.IsRecording && RecordingTimeline() != null)
            {
                // Step through the recording, starting from the picture on screen (or as close to live as the
                // recording allows).
                var from = _liveFrozenAt ?? DateTime.Now;
                SeekInRecording(from, stayBehindLive: true);
                if (_mode != Mode.Live) _pauseWhenPlaying = true;
                ShowStatus("Frame by frame: , and . step, Space plays.");
                UpdateUi();
                return;
            }
            if (!forward)
            {
                ShowStatus("Going back frame by frame needs a recording.");
                return;
            }
            if (_liveFrozenAt == null)
            {
                if (!_livePlaying) return;
                _liveFrozenAt = DateTime.Now;
                Enqueue(() => _player.SetPause(true));
            }
            else
            {
                Enqueue(() => _player.NextFrame());
            }
            UpdateUi();
            return;
        }

        if (_replayEnded || _replayFile == null) return;
        if (_startedGeneration != _generation)
        {
            _pauseWhenPlaying = true; // still opening: stop on the first picture
            return;
        }

        _replayPaused = true;
        _replayExpectedMs = 0; // the player's own position is right from here on
        if (forward && _stillSeconds == null && !_frameStepRunning)
        {
            // The player shows the next picture itself and stays paused.
            _playerFrameSteps++;
            Enqueue(() => _player.NextFrame());
        }
        else
        {
            // Going back (or on again from a still frame): exact frames decoded by FFmpeg.
            _pendingFrameSteps += forward ? 1 : -1;
            if (!_frameStepRunning) _ = RunFrameStepsAsync();
        }
        UpdateUi();
    }

    private async Task RunFrameStepsAsync()
    {
        var file = _replayFile;
        if (file == null) return;
        var ffmpeg = _host.FfmpegPath;
        if (ffmpeg == null)
        {
            _pendingFrameSteps = 0;
            ShowStatus($"Going back frame by frame needs FFmpeg {_host.FfmpegHint}.");
            return;
        }

        var input = _host.FfmpegInput(file);
        _frameStepRunning = true;
        var cts = new CancellationTokenSource();
        _frameCts = cts;
        try
        {
            float playerFps = _player.Fps;
            double fps = await FrameGrabber.FrameRateAsync(ffmpeg, input, cts.Token)
                         ?? (playerFps is > 1 and < 300 ? playerFps : 25);
            double frame = 1 / fps;

            if (_stillSeconds == null)
            {
                // Find out exactly which frame the player is showing, so stepping starts from the picture on screen.
                await Enqueue(() =>
                {
                    if (_player.State == VLCState.Playing) _player.SetPause(true);
                });
                ShowStatus("Finding the frame…");
                _stillSeconds = await FindShownFrameAsync(ffmpeg, input, frame, cts.Token);
                if (_stillSeconds == null)
                {
                    ShowStatus("Couldn't step back here.");
                    _pendingFrameSteps = 0;
                    return;
                }
            }

            while (_pendingFrameSteps != 0 && !cts.IsCancellationRequested && ReferenceEquals(file, _replayFile))
            {
                int step = Math.Sign(_pendingFrameSteps);
                _pendingFrameSteps -= step;
                double current = _stillSeconds.Value;
                double target = current + step * frame;
                if (target < -frame / 2)
                {
                    ShowStatus("This is the first frame of the file.");
                    _pendingFrameSteps = 0;
                    break;
                }

                // FFmpeg returns the first frame at or after the time asked for.
                var grabbed = await FrameGrabber.GrabAsync(ffmpeg, input, Math.Max(0, target - frame * 0.4), cts.Token);
                if (cts.IsCancellationRequested || !ReferenceEquals(file, _replayFile)) break;
                if (grabbed is not { } g || (step > 0 && g.Seconds <= current + frame * 0.1))
                {
                    ShowStatus(file.IsActive ? "That's the newest frame written so far." : "This is the last frame of the file.");
                    _pendingFrameSteps = 0;
                    break;
                }

                _stillSeconds = g.Seconds;
                FrameStill.Source = g.Picture;
                FrameStill.Visibility = Visibility.Visible;
                StatusText.Text = "";
                UpdateUi();
            }
        }
        catch (OperationCanceledException)
        {
            // Moved on to something else.
        }
        catch (Exception ex)
        {
            _host.Log("Viewer: frame step failed: " + ex.Message);
            ShowStatus("Couldn't show that frame.");
        }
        finally
        {
            _frameStepRunning = false;
            if (ReferenceEquals(_frameCts, cts)) _frameCts = null;
            cts.Dispose();
        }
    }

    /// <summary>
    /// The time of the frame the player is showing: a small snapshot of it is compared with the frames FFmpeg
    /// decodes around the player's (slightly behind) position.
    /// </summary>
    private async Task<double?> FindShownFrameAsync(string ffmpeg, string path, double frame, CancellationToken ct)
    {
        const int width = 160, height = 90;
        var snapshot = Path.Combine(Path.GetTempPath(), $"rtsprecorder-frame-{Environment.ProcessId}.png");
        bool saved = false;
        long playerTime = 0;
        await Enqueue(() =>
        {
            playerTime = _player.Time;
            saved = _player.TakeSnapshot(0, snapshot, width, height);
        });

        // The player's reported position runs about a quarter of a second behind the picture.
        double estimate = Math.Max(0, playerTime / 1000.0 + 0.25 + _playerFrameSteps * frame);
        double? fallback = estimate;
        if (!saved || !File.Exists(snapshot)) return fallback;

        byte[] shown;
        try
        {
            shown = LoadGray(snapshot, width, height);
        }
        finally
        {
            try { File.Delete(snapshot); } catch { /* temp file */ }
        }

        int count = (int)Math.Ceiling(1.6 / frame) + 2;
        var candidates = await FrameGrabber.GrabThumbnailsAsync(ffmpeg, path, Math.Max(0, estimate - 0.8), count, width, height, ct);
        if (candidates.Count == 0) return fallback;

        double best = candidates[0].Seconds;
        long bestScore = long.MaxValue;
        foreach (var (seconds, gray) in candidates)
        {
            long score = 0;
            for (int i = 0; i < gray.Length && i < shown.Length; i++) score += Math.Abs(gray[i] - shown[i]);
            if (score < bestScore)
            {
                bestScore = score;
                best = seconds;
            }
        }
        return best;
    }

    private static byte[] LoadGray(string path, int width, int height)
    {
        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(new MemoryStream(File.ReadAllBytes(path)),
            System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        System.Windows.Media.Imaging.BitmapSource source = decoder.Frames[0];
        if (source.PixelWidth != width || source.PixelHeight != height)
            source = new System.Windows.Media.Imaging.TransformedBitmap(source,
                new System.Windows.Media.ScaleTransform((double)width / source.PixelWidth, (double)height / source.PixelHeight));
        var gray = new System.Windows.Media.Imaging.FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Gray8, null, 0);
        var pixels = new byte[width * height];
        gray.CopyPixels(pixels, width, 0);
        return pixels;
    }

    /// <summary>Leaves frame-by-frame: the still goes (optionally after a moment, so the old picture doesn't flash).</summary>
    private void ClearStill(bool keepPictureBriefly)
    {
        _frameCts?.Cancel();
        _pendingFrameSteps = 0;
        if (_stillSeconds == null && FrameStill.Visibility != Visibility.Visible) return;
        _stillSeconds = null;
        if (!keepPictureBriefly)
        {
            FrameStill.Visibility = Visibility.Collapsed;
            FrameStill.Source = null;
            return;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_stillSeconds != null) return; // stepping again meanwhile
            FrameStill.Visibility = Visibility.Collapsed;
            FrameStill.Source = null;
        };
        timer.Start();
    }

    // ------------------------------------------------------------------ jump lengths

    private ContextMenu BuildStepMenu(bool back)
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = back ? "Jump back by" : "Jump forward by", IsEnabled = false });
        foreach (var seconds in StepPresets)
        {
            // Checkable so the theme draws the tick next to the current length (set when the menu opens).
            var item = new MenuItem { Header = LongStep(TimeSpan.FromSeconds(seconds)), Tag = seconds, IsCheckable = true };
            item.Click += (_, _) => SetStep(back, TimeSpan.FromSeconds(seconds), both: false);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var custom = new MenuItem { Header = "Custom…", IsCheckable = true };
        custom.Click += (_, _) => Dispatcher.InvokeAsync(() => AskCustomStep(back));
        menu.Items.Add(custom);

        menu.Opened += (_, _) =>
        {
            Menu_Opened(menu, new RoutedEventArgs());
            var current = back ? _backStep : _forwardStep;
            bool isPreset = false;
            foreach (var entry in menu.Items.OfType<MenuItem>())
            {
                if (entry.Tag is int s)
                {
                    entry.IsChecked = Math.Abs(current.TotalSeconds - s) < 0.5;
                    isPreset |= entry.IsChecked;
                }
            }
            custom.IsChecked = !isPreset;
            custom.Header = isPreset ? "Custom…" : $"Custom ({LongStep(current)})…";
        };
        menu.Closed += (_, _) => Menu_Closed(menu, new RoutedEventArgs());
        return menu;
    }

    private void AskCustomStep(bool back)
    {
        var dialog = new SeekTimeDialog(back, back ? _backStep : _forwardStep) { Owner = this };
        _openPopups++;
        try
        {
            if (dialog.ShowDialog() == true) SetStep(back, dialog.Result, dialog.ApplyToBoth);
        }
        finally
        {
            _openPopups--;
            if (_fullscreen) ShowControlsForAWhile();
        }
    }

    private void SetStep(bool back, TimeSpan step, bool both)
    {
        if (back || both) _backStep = step;
        if (!back || both) _forwardStep = step;
        _host.Settings.ViewerBackSeconds = _backStep.TotalSeconds;
        _host.Settings.ViewerForwardSeconds = _forwardStep.TotalSeconds;
        _host.Settings.Save();
        UpdateStepUi();
        ShowStatus(both
            ? $"Back and forward now jump {LongStep(step)}."
            : $"{(back ? "Back" : "Forward")} now jumps {LongStep(step)}.");
    }

    private void UpdateStepUi()
    {
        BackAmountText.Text = ShortStep(_backStep);
        ForwardAmountText.Text = ShortStep(_forwardStep);
        SetSeekTip(BackButton, $"Back {LongStep(_backStep)} (←, Shift+← for 1 minute). Right-click to change.");
        SetSeekTip(ForwardButton, $"Forward {LongStep(_forwardStep)} (→, Shift+→ for 1 minute). Right-click to change.");
    }

    // During auto play the playback buttons (greyed out) say why, in bold, when the mouse is on them; their own
    // tooltips come back after (kept meanwhile)
    private bool _seekTipsAuto;
    private readonly Dictionary<Button, object?> _seekTips = [];

    private void UpdateSeekTips(bool auto)
    {
        if (auto == _seekTipsAuto) return;
        _seekTipsAuto = auto;
        foreach (var button in new[] { BackButton, PrevFrameButton, PlayPauseButton, NextFrameButton, ForwardButton })
        {
            if (auto)
            {
                _seekTips[button] = button.ToolTip;
                button.ToolTip = new ToolTip { Content = "Playback buttons disabled during auto play mode.", FontWeight = FontWeights.Bold };
            }
            else button.ToolTip = _seekTips.GetValueOrDefault(button);
            ToolTipService.SetShowOnDisabled(button, auto);
        }
    }

    private void SetSeekTip(Button button, string tip)
    {
        if (_seekTipsAuto) _seekTips[button] = tip;
        else button.ToolTip = tip;
    }

    private static string ShortStep(TimeSpan t)
    {
        int s = (int)Math.Round(t.TotalSeconds);
        if (s < 60) return $"{s} s";
        if (s % 3600 == 0) return $"{s / 3600} h";
        if (s % 60 == 0) return $"{s / 60} min";
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    private static string LongStep(TimeSpan t)
    {
        int s = (int)Math.Round(t.TotalSeconds);
        int h = s / 3600, m = s / 60 % 60, sec = s % 60;
        var parts = new List<string>();
        if (h > 0) parts.Add(Plural(h, "hour"));
        if (m > 0) parts.Add(Plural(m, "minute"));
        if (sec > 0 || parts.Count == 0) parts.Add(Plural(sec, "second"));
        return string.Join(" ", parts);

        static string Plural(int n, string unit) => $"{n} {unit}{(n == 1 ? "" : "s")}";
    }

    // ------------------------------------------------------------------ how much time the timeline covers

    private ContextMenu BuildRangeMenu()
    {
        var menu = new ContextMenu();
        var recording = new MenuItem { Header = "This recording", IsCheckable = true };
        recording.Click += (_, _) => SetRange(null);
        menu.Items.Add(recording);
        menu.Items.Add(new Separator());
        var custom = new MenuItem { Header = "Custom time…", IsCheckable = true };
        custom.Click += (_, _) => Dispatcher.InvokeAsync(AskCustomRange);
        menu.Items.Add(custom);
        foreach (var (label, length) in RangePresets)
        {
            // Checkable so the theme draws the tick next to the current choice (set when the menu opens).
            var item = new MenuItem { Header = label, Tag = length, IsCheckable = true };
            item.Click += (_, _) => SetRange(length);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var pictures = HoverPicturesItem();
        menu.Items.Add(pictures);

        menu.Opened += (_, _) =>
        {
            Menu_Opened(menu, new RoutedEventArgs());
            bool isPreset = false;
            foreach (var entry in menu.Items.OfType<MenuItem>())
            {
                if (entry.Tag is TimeSpan length)
                {
                    entry.IsChecked = _range == length;
                    isPreset |= entry.IsChecked;
                }
            }
            recording.IsChecked = _range == null;
            pictures.IsChecked = _host.Settings.ViewerHoverPictures; // (also set from a mark's menu)
            custom.IsChecked = _range != null && !isPreset;
            custom.Header = custom.IsChecked ? $"Custom time ({LongStep(_range!.Value)})…" : "Custom time…";
        };
        menu.Closed += (_, _) => Menu_Closed(menu, new RoutedEventArgs());
        return menu;
    }

    private void RangeButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = RangeButton.ContextMenu;
        menu.PlacementTarget = RangeButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void AskCustomRange()
    {
        var dialog = new ActivityRangeDialog(_range ?? TimeSpan.FromHours(1)) { Owner = this };
        _openPopups++;
        try
        {
            if (dialog.ShowDialog() == true) SetRange(dialog.Result);
        }
        finally
        {
            _openPopups--;
            if (_fullscreen) ShowControlsForAWhile();
        }
    }

    /// <summary>Changes what the timeline and its activity bar cover (kept until the app is closed).</summary>
    private void SetRange(TimeSpan? range)
    {
        _range = range;
        _host.ActivityRange = range;
        _scannedAt = DateTime.MinValue; // a fresh look at the folder
        UpdateRangeUi();
        UpdateUi();
        if (range != null && !RangeShown)
            ShowStatus($"The recording playing is older than the {RangeName(range)}. Press Live or pick a newer one to see that period.");
        else
            ShowStatus(range == null ? "The timeline shows this recording." : $"The timeline shows the {RangeName(range)}.");
    }

    private void UpdateRangeUi()
    {
        RangeText.Text = _range is { } r ? "Last " + ShortStep(r) : "This recording";
        RangeButton.ToolTip = _range is { } length
            ? $"The timeline and its activity bar show the last {LongStep(length)}, across all the recordings in the folder. Click to change it."
            : "The timeline and its activity bar show the current recording. Click to show the last 15 minutes up to 96 hours instead, or a time of your own.";
    }

    /// <summary>"last 24 hours", "last 90 minutes" … (or "current recording").</summary>
    private static string RangeName(TimeSpan? range) => range is { } r ? "last " + LongStep(r) : "current recording";

    // ------------------------------------------------------------------ which kinds the timeline shows (the filter)

    /// <summary>The filter leaves out some of what's on the timeline (said in the summary and the empty Activity list).</summary>
    private bool _filterHides;

    private static readonly (DetectionCategory Kind, string Name)[] Kinds =
        [(DetectionCategory.Person, "People"), (DetectionCategory.Vehicle, "Vehicles"), (DetectionCategory.Animal, "Animals")];

    /// <summary>The viewer's filter, of what's marked at all (<see cref="IViewerHost.Shows"/>).</summary>
    private bool ViewerShows(DetectionCategory kind) => kind switch
    {
        DetectionCategory.Person => _host.Settings.ViewerShowPeople,
        DetectionCategory.Vehicle => _host.Settings.ViewerShowVehicles,
        _ => _host.Settings.ViewerShowAnimals,
    };

    private void SetViewerShows(DetectionCategory kind, bool show)
    {
        if (kind == DetectionCategory.Person) _host.Settings.ViewerShowPeople = show;
        else if (kind == DetectionCategory.Vehicle) _host.Settings.ViewerShowVehicles = show;
        else _host.Settings.ViewerShowAnimals = show;
        _host.Settings.Save();
        UpdateKindsUi();
        UpdateDetectionMarks(Timeline());
    }


    private readonly List<(Button Button, System.Windows.Shapes.Ellipse Dot, DetectionCategory Kind, string Name)> _kindToggles = [];

    /// <summary>People, Vehicles, Animals (left of the next-file countdown), each in its colour: a click shows or hides
    /// that kind on the timeline and in the Activity list (kept).</summary>
    private void BuildKindToggles()
    {
        foreach (var (kind, name) in Kinds)
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 9, Height = 9, StrokeThickness = 1.5, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            var label = new TextBlock { Text = name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var button = new Button
            {
                Style = (Style)FindResource("PanelButton"), Height = 28, Padding = new Thickness(5, 0, 5, 0),
                Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, // (close together: they're one group)
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, label } },
            };
            ToolTipService.SetShowOnDisabled(button, true);
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            button.Click += (_, _) => SetViewerShows(kind, !ViewerShows(kind));
            KindsPanel.Children.Add(button);
            _kindToggles.Add((button, dot, kind, name));
        }
    }

    /// <summary>Each kind's toggle: shown (a filled dot), hidden (a ring, dimmed), or not marked at all (detection is
    /// set not to: it can't be shown; greyed out).</summary>
    private void UpdateKindsUi()
    {
        foreach (var (button, dot, kind, name) in _kindToggles)
        {
            bool marked = _host.Shows(kind), shown = marked && ViewerShows(kind);
            var colour = TimelineMarks.BrushFor(kind);
            dot.Fill = shown ? colour : null;
            dot.Stroke = colour;
            ((UIElement)button.Content).Opacity = marked && !shown ? 0.55 : 1; // (not marked: its style dims a disabled button)
            button.IsEnabled = marked;
            string lower = name.ToLowerInvariant();
            button.ToolTip = !marked ? $"{name} aren't marked: detection is set not to look for {lower} (Settings, Detection)."
                : shown ? $"{name} show on the timeline and in the Activity list. Click to hide them."
                : $"{name} are hidden from the timeline and the Activity list. Click to show them.";
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, !marked ? "not marked" : shown ? "shown" : "hidden");
        }
    }

    // ------------------------------------------------------------------ recordings list

    // Checked/Unchecked (not Click) so it also works from the keyboard and accessibility tools.
    private void FilesToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool open = FilesToggle.IsChecked == true;
        if (open == _filesOpen) return;
        _filesOpen = open;
        if (open) ActivityTab.IsChecked = true; // (it opens on Activity each time; Recordings is the second tab)
        if (open && IsLoaded) _host.RefreshFolderFiles();
        UpdateFilesPanel();
        if (open && _replayFile != null) SelectInList(_replayFile);
    }

    private void CloseFiles_Click(object sender, RoutedEventArgs e) => FilesToggle.IsChecked = false;

    private void UpdateFilesPanel()
    {
        FilesFolderText.Text = _host.RecordingsFolder;
        FilesFolderText.ToolTip = _host.RecordingsFolder;
        UpdateListShown();
        UpdateActivityList();

        if (_fullscreen)
        {
            WindowedFilesHost.Visibility = Visibility.Collapsed;
            OverlayFilesHost.Visibility = _filesOpen && !_controlsHidden ? Visibility.Visible : Visibility.Collapsed;
            // The list stops above the control bar (they show and hide together).
            OverlayFilesHost.Margin = new Thickness(0, 0, 0, ControlPanel.ActualHeight);
        }
        else
        {
            WindowedFilesHost.Visibility = _filesOpen ? Visibility.Visible : Visibility.Collapsed;
        }
        PlaceAutoPlayBar(); // (at the top, it keeps clear of the full-screen list)
    }

    private void ControlPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fullscreen) OverlayFilesHost.Margin = new Thickness(0, 0, 0, e.NewSize.Height);
    }

    private void OnFolderFilesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        NoFilesText.Visibility = _host.FolderFiles.Count == 0 && ActivityTab.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;

    private void RefreshFiles_Click(object sender, RoutedEventArgs e)
    {
        _host.RefreshFolderFiles();
        UpdateFilesPanel();
        if (_replayFile != null) SelectInList(_replayFile);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = _host.RecordingsFolder;
        if (!Directory.Exists(folder))
        {
            ShowStatus("The recordings folder doesn't exist yet.");
            return;
        }
        Shell(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void FilesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on a recording (not on the scroll bar).
        if (ItemsControl.ContainerFromElement(FilesListBox, e.OriginalSource as DependencyObject) is not ListBoxItem) return;
        if (FilesListBox.SelectedItem is RecordingFile file)
        {
            e.Handled = true;
            PlayFromList(file, announce: true);
        }
    }

    private void FilesListBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || FilesListBox.SelectedItem is not RecordingFile file) return;
        e.Handled = true;
        PlayFromList(file, announce: true);
    }

    // ------------------------------------------------------------------ people and vehicles on the timeline

    private IReadOnlyList<TimelineMark> _marks = [];

    private void OnDetectionsChanged(string path)
    {
        // Only redraw if it's about what's on the timeline (the next tick does it anyway; this is just sooner).
        bool relevant = RangeShown || (_replayFile != null && string.Equals(_replayFile.Path, path, StringComparison.OrdinalIgnoreCase))
                        || IndexOf(_host.CurrentRecordingFiles, new RecordingFile(path, DateTime.MinValue)) >= 0;
        if (relevant) UpdateDetectionMarks(Timeline());
    }

    /// <summary>The recordings the timeline covers, with the wall-clock time each starts at.</summary>
    private IEnumerable<(RecordingFile File, DateTime Start)> TimelineFiles()
    {
        if (RangeShown)
        {
            foreach (var f in RangeFiles()) yield return (f.File, f.Start);
            yield break;
        }
        if (_mode == Mode.File)
        {
            if (_replayFile != null) yield return (_replayFile, _replayBase);
            yield break;
        }
        foreach (var f in _host.CurrentRecordingFiles) yield return (f, f.Started);
    }

    private void UpdateDetectionMarks((DateTime Start, DateTime End)? timeline)
    {
        var detections = _host.Detections;
        var marks = new List<TimelineMark>();
        bool anyChecked = false, checking = false, notChecked = false, outdated = false;
        bool range = RangeShown;
        var toCheck = new List<RecordingFile>();
        var toLoad = new List<string>();
        var all = new List<DetectedEvent>();
        var hidden = new List<DetectedEvent>(); // left out by the viewer's filter
        if (timeline is { } t)
        {
            double total = Math.Max(1, (t.End - t.Start).TotalSeconds);
            foreach (var (file, start) in TimelineFiles())
            {
                bool working = detections.IsWorkingOn(file.Path);
                if (working) checking = true;
                if (range && !detections.IsLoaded(file.Path))
                {
                    // Read in the background rather than all at once here (a long period can hold hundreds).
                    toLoad.Add(file.Path);
                    continue;
                }
                var events = detections.EventsFor(file.Path);
                bool old = events != null && detections.IsOutdated(file.Path);
                if (range && !working && !file.IsActive && (events == null || old)) toCheck.Add(file);
                if (events == null)
                {
                    notChecked = true;
                    continue;
                }
                anyChecked = true;
                if (old) outdated = true;
                foreach (var e in events)
                {
                    if (!_host.Shows(e.Category)) continue;
                    var from = start + TimeSpan.FromSeconds(e.Start);
                    var to = start + TimeSpan.FromSeconds(e.End);
                    if (to < t.Start || from > t.End) continue;
                    if (!ViewerShows(e.Category))
                    {
                        hidden.Add(e);
                        continue;
                    }
                    all.Add(e);
                    marks.Add(new TimelineMark(e.Category, (from - t.Start).TotalSeconds / total, (to - t.Start).TotalSeconds / total, from, to, e.Count,
                        file, e));
                }
            }
        }
        var sorted = marks.OrderBy(m => m.Start).ToList();
        // Lines paged: the slider and the bar show only the stretch of the page's finds, the marks placed along it
        _zoom = timeline != null ? PageStretch(sorted) : null;
        if (_zoom != null && Shown(timeline) is { } zoom)
        {
            double length = Math.Max(1, (zoom.End - zoom.Start).TotalSeconds);
            sorted = [.. sorted.Select(m => m with
            {
                From = (m.Start - zoom.Start).TotalSeconds / length, To = (m.End - zoom.Start).TotalSeconds / length,
            })];
        }
        _marks = sorted;
        Marks.Marks = _marks;
        Marks.Visibility = timeline != null ? Visibility.Visible : Visibility.Hidden;
        UpdateViewButton();
        LineUpMarksWithSlider();

        if (toLoad.Count > 0) PreloadDetections(toLoad);

        // Header: what's on this timeline, and stepping between it.
        var summary = DetectionStore.Summary(all, _host.Shows);
        // What the filter leaves out is said too, so an empty timeline isn't taken for "nothing found"
        var left = DetectionStore.Summary(hidden, _ => true);
        _filterHides = left.Length > 0;
        if (left.Length > 0) summary = summary.Length > 0 ? $"{summary} · {left} hidden" : $"Hidden by the filter: {left}";
        UpdateKindsUi(); // (what's marked at all can change meanwhile)
        // A file checked by an older version of the detector keeps its marks, but can be checked again.
        bool fileNotChecked = !range && _mode == Mode.File && (notChecked || outdated) && !checking;
        DetectionSummaryText.Text = summary.Length > 0 ? summary + (checking || toLoad.Count > 0 ? " so far" : "")
            : toLoad.Count > 0 ? "Reading what was found…"
            : checking ? "Looking for people and vehicles…"
            : anyChecked ? "No people or vehicles"
            : "";
        _rangeToCheck = toCheck;
        if (range)
        {
            // Recordings of the period that haven't been checked yet (or were checked by an older version).
            CheckFileButton.Visibility = toCheck.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            CheckFileButton.Content = toCheck.Count == 1 ? "Check 1 recording" : $"Check {toCheck.Count} recordings";
            CheckFileButton.ToolTip = (toCheck.Count == 1 ? "1 recording" : $"{toCheck.Count} recordings") +
                                      " in this period haven't been checked for people and vehicles yet (or were checked by an older version). Check them now.";
        }
        else
        {
            CheckFileButton.Visibility = fileNotChecked ? Visibility.Visible : Visibility.Collapsed;
            CheckFileButton.Content = outdated && !notChecked ? "Check again" : "Find people and vehicles";
            CheckFileButton.ToolTip = outdated && !notChecked
                ? "These marks are from an older version of the detector (it now also follows vehicles and people that go behind something). Check this recording again."
                : "Look for people and vehicles in this recording";
        }
        PrevEventButton.Visibility = NextEventButton.Visibility = _marks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateActivityList();
        DetectionNav.Visibility = timeline != null && (_marks.Count > 0 || DetectionSummaryText.Text.Length > 0
                                                       || CheckFileButton.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Reads saved results in the background, then redraws the marks.</summary>
    private void PreloadDetections(List<string> paths)
    {
        if (_preloading) return;
        _preloading = true;
        var detections = _host.Detections;
        Task.Run(() =>
        {
            foreach (var path in paths) detections.EventsFor(path);
        }).ContinueWith(_ => Dispatcher.InvokeAsync(() =>
        {
            _preloading = false;
            if (IsLoaded) UpdateDetectionMarks(Timeline());
        }), TaskScheduler.Default);
    }

    /// <summary>Puts the marks over the slider's track (its ends are half a thumb in from the slider's sides).</summary>
    private void LineUpMarksWithSlider()
    {
        if (Marks.ActualWidth <= 0) return;
        if (TimelineSlider.Template?.FindName("PART_Track", TimelineSlider) is Track track && track.ActualWidth > 0)
        {
            double thumb = track.Thumb?.ActualWidth ?? 0;
            var origin = track.TranslatePoint(new Point(0, 0), Marks);
            Marks.TrackLeft = origin.X + thumb / 2;
            Marks.TrackWidth = Math.Max(1, track.ActualWidth - thumb);
        }
        else
        {
            Marks.TrackLeft = 0;
            Marks.TrackWidth = Marks.ActualWidth;
        }
    }

    /// <summary>
    /// Lines paged with more than one page: the page's part of the timeline. The pages go back from the newest finds:
    /// the first ends with the timeline ("Now"), the last starts with it (null ends), and in between each page carries
    /// on back from where the one before it starts. Two pages meet midway between the older one's newest find (its
    /// end) and the newer one's oldest find (midway between their starts if they overlap). Null otherwise (another
    /// view, or all the finds on one page: the whole timeline).
    /// </summary>
    private (DateTime? Start, DateTime? End)? PageStretch(List<TimelineMark> finds)
    {
        int size = TimelineMarks.PageSize, pages = (finds.Count + size - 1) / size;
        if (Marks.View != TimelineView.LinesPaged || pages < 2) return null;
        var newest = TimelineMarks.NewestFirst(finds).ToList(); // (the pages' order)
        int page = Math.Clamp(Marks.Page, 0, pages - 1);
        return (page == pages - 1 ? null : Meet((page + 1) * size), page == 0 ? null : Meet(page * size));

        // Where the page starting (newest first) with the find at [older] meets the newer page before it
        DateTime Meet(int older)
        {
            var newer = newest[older - 1].Start;                         // the newer page's oldest find
            var olderEnd = newest.Skip(older).Take(size).Max(m => m.End); // the older page's, ending last
            var from = olderEnd <= newer ? olderEnd : newest[older].Start;
            return from + (newer - from) / 2;
        }
    }

    /// <summary>Watching a find starts this long before it.</summary>
    private static readonly TimeSpan WatchLead = TimeSpan.FromSeconds(2);

    /// <summary>Watch from just before a person / vehicle appeared.</summary>
    private void JumpTo(TimelineMark mark)
    {
        if (AutoPlaying)
        {
            AutoPlayGoTo(mark);
            return;
        }
        ShowPageOf(mark); // (Lines paged: the page it's on)
        SeekToMark(mark);
        ShowStatus(TimelineMarks.Summary(mark));
    }

    private void SeekToMark(TimelineMark mark)
    {
        var target = mark.Start - WatchLead;
        if (RangeShown) SeekInRange(target, stayBehindLive: true);
        else if (_mode == Mode.File) SeekInFile(target);
        else SeekInRecording(target, stayBehindLive: true);
    }

    private void JumpToEvent(bool next)
    {
        if (_marks.Count == 0)
        {
            ShowStatus("No people or vehicles on this timeline.");
            return;
        }
        var position = CurrentPosition();
        // Going back from inside an event skips to the one before it (the current one is where you are).
        var mark = next
            ? _marks.FirstOrDefault(m => m.Start - TimeSpan.FromSeconds(2) > position + TimeSpan.FromSeconds(1))
            : _marks.LastOrDefault(m => m.Start - TimeSpan.FromSeconds(2) < position - TimeSpan.FromSeconds(3));
        if (mark == null)
        {
            ShowStatus(next ? "No more people or vehicles after this." : "No people or vehicles before this.");
            return;
        }
        JumpTo(mark);
    }

    private void PrevEvent_Click(object sender, RoutedEventArgs e) => JumpToEvent(next: false);

    private void NextEvent_Click(object sender, RoutedEventArgs e) => JumpToEvent(next: true);

    private void CheckFile_Click(object sender, RoutedEventArgs e)
    {
        if (RangeShown)
        {
            // Newest first: those are usually the ones you want to see soonest.
            var files = _rangeToCheck.Where(_host.Exists).OrderByDescending(ClockStart).ToList();
            foreach (var f in files) _host.ScanForDetections(f);
            ShowStatus(files.Count == 1 ? "Checking 1 recording for people and vehicles…"
                : $"Checking {files.Count} recordings for people and vehicles…");
            UpdateDetectionMarks(Timeline());
            return;
        }
        if (_replayFile == null) return;
        _host.ScanForDetections(_replayFile);
        ShowStatus("Looking for people and vehicles in this recording…");
    }

    private void ScanFileFromList_Click(object sender, RoutedEventArgs e)
    {
        if (FilesListBox.SelectedItem is RecordingFile file) _host.ScanForDetections(file);
    }

    private void PlayFileHere_Click(object sender, RoutedEventArgs e)
    {
        if (FilesListBox.SelectedItem is RecordingFile file) PlayFromList(file, announce: true);
    }

    private void OpenFileExternally_Click(object sender, RoutedEventArgs e)
    {
        if (FilesListBox.SelectedItem is RecordingFile file) Shell(new ProcessStartInfo(file.Path) { UseShellExecute = true });
    }

    private void ShowFileInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (FilesListBox.SelectedItem is RecordingFile file)
            Shell(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", file.Path } });
    }

    private void Shell(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info);
        }
        catch (Exception ex)
        {
            ShowStatus("Couldn't open it: " + ex.Message);
        }
    }

    /// <summary>
    /// Plays a recording from the list. A file of the current recording plays on its timeline (so rewinding and
    /// Live work as usual); any other file plays on its own, then carries on with the next one.
    /// </summary>
    private void PlayFromList(RecordingFile file, bool announce)
    {
        if (!_host.Exists(file))
        {
            ShowStatus("That recording no longer exists.");
            _host.RefreshFolderFiles();
            return;
        }

        var session = _host.CurrentRecordingFiles;
        int index = IndexOf(session, file);
        if (index >= 0)
        {
            var sessionFile = session[index];
            if (sessionFile.IsActive && DateTime.Now - sessionFile.Started < LiveEdge + TimeSpan.FromSeconds(2) && _host.IsConnected)
                GoLive(); // only a moment of it is on disk so far
            else
                PlayFile(sessionFile, TimeSpan.Zero, Mode.Replay);
        }
        else
        {
            PlayFile(file, TimeSpan.Zero, Mode.File);
        }
        if (!announce) return;
        ShowStatus(_range != null && !RangeShown
            ? $"Playing {file.FileName}. It's older than the {RangeName(_range)}, so the timeline shows just this recording."
            : "Playing " + file.FileName);
    }

    /// <summary>The recording that follows <paramref name="current"/> in time, if any.</summary>
    private RecordingFile? NextFolderFile(RecordingFile current)
    {
        var start = ClockStart(current);
        var candidates = _host.FolderFiles.AsEnumerable();
        // The list holds the newest 500; a long period can reach further back.
        if (_range != null) candidates = candidates.Concat(ScannedFiles().Select(f => f.File));
        return candidates
            .Where(f => !string.Equals(f.Path, current.Path, StringComparison.OrdinalIgnoreCase) && ClockStart(f) > start)
            .OrderBy(ClockStart)
            .FirstOrDefault();
    }

    private void SelectInList(RecordingFile file)
    {
        var match = _host.FolderFiles.FirstOrDefault(f => string.Equals(f.Path, file.Path, StringComparison.OrdinalIgnoreCase));
        if (match == null) return;
        FilesListBox.SelectedItem = match;
        if (_filesOpen) FilesListBox.ScrollIntoView(match);
    }

    /// <summary>When a recording started: from its name (prefix_YYYY-MM-DD_HH-MM-SS.ext), else from the file.</summary>
    private DateTime ClockStart(RecordingFile file) => _host.ClockStart(file);

    // ------------------------------------------------------------------ UI updates

    private void OnTick()
    {
        _tick++;
        CheckPlayerState();
        AutoPlayTick();
        WatchTick();

        if (_mode == Mode.File && _startedGeneration == _generation && _fileLengthMs <= 0)
        {
            long length = _player.Length;
            if (length > 0) _fileLengthMs = length;
        }

        // The picture's size places the overlay text and the black bars around the picture.
        if (_tick % 4 == 0 && PictureShowing && _startedGeneration == _generation)
        {
            var size = VideoOverlayLayer.DisplaySize(_player);
            if (!size.IsEmpty) LiveOverlay.VideoSize = size;
        }

        UpdateUi();
    }

    private void UpdateUi()
    {
        var whole = Timeline();
        var timeline = Shown(whole); // (Lines paged: the page's stretch)
        bool zoomed = timeline != whole;
        UpdateClipSpan(timeline);
        bool recording = _host.IsRecording;
        bool range = RangeShown;
        bool rangeEmpty = range && RangeFiles().Count == 0;

        // Timeline
        TimelineSlider.IsEnabled = timeline != null && !rangeEmpty;
        TimelineHint.Visibility = timeline == null || rangeEmpty ? Visibility.Visible : Visibility.Collapsed;
        TimelineHint.Text = rangeEmpty
            ? $"Nothing was recorded in the {RangeName(_range)}."
            : _mode == Mode.File
                ? "Reading the recording…"
                : recording
                    ? "Waiting for the recording to start…"
                    : "Start recording to be able to rewind and replay.";
        TimelineSlider.ToolTip = zoomed
            ? "Drag or click to move through this page's part of the timeline (Lines paged shows the timeline a page at a time)."
            : range
            ? $"Drag or click to move through the recordings of the {RangeName(_range)}."
            : _mode == Mode.File
                ? "Drag or click to move through this recording."
                : "Drag or click to rewind through the current recording.";

        if (timeline is { } t && whole is { } w)
        {
            var position = CurrentPosition();
            if (position < w.Start) position = w.Start;
            if (position > w.End) position = w.End;
            var onSlider = position < t.Start ? t.Start : position > t.End ? t.End : position; // (zoomed: at its end if outside)

            if (!_dragging)
            {
                _updatingSlider = true;
                TimelineSlider.Maximum = (t.End - t.Start).TotalSeconds;
                TimelineSlider.Value = (onSlider - t.Start).TotalSeconds;
                _updatingSlider = false;
            }
            // A period of a day or more starts on another day.
            StartTimeText.Text = t.Start.ToString(range && _range >= TimeSpan.FromDays(1) ? "ddd HH:mm" : "HH:mm:ss");
            EndTimeText.Text = range || (recording && _mode != Mode.File) ? "Now" : t.End.ToString("HH:mm:ss");
            // Lines paged: where the page starts and ends, where that's not the timeline's own start or end
            if (zoomed && _zoom?.Start != null) StartTimeText.Text = t.Start.ToString(t.Start.Date == DateTime.Today ? "HH:mm:ss" : "ddd HH:mm");
            if (zoomed && _zoom?.End != null) EndTimeText.Text = t.End.ToString(t.End.Date == DateTime.Today ? "HH:mm:ss" : "ddd HH:mm");
            if (!_dragging) PositionText.Text = DescribePosition(position, w);
        }
        else
        {
            _updatingSlider = true;
            TimelineSlider.Maximum = 1;
            TimelineSlider.Value = _mode == Mode.File ? 0 : 1;
            _updatingSlider = false;
            StartTimeText.Text = "";
            EndTimeText.Text = "";
            PositionText.Text = DescribePosition(CurrentPosition(), null);
        }

        // Mode badge
        if (_mode == Mode.Replay) SetBadge("REPLAY", "ReplayBrush");
        else if (_mode == Mode.File) SetBadge("PLAYBACK", "PlaybackBrush");
        else if (_liveFrozenAt != null) SetBadge("PAUSED", "IdleBadgeBrush");
        else SetBadge("LIVE", _livePlaying ? "LiveBrush" : "IdleBadgeBrush");
        UpdateLiveSwitch();

        // Next-file countdown
        if (_host.NextFileCountdown() is { } countdown)
        {
            NextFileBadge.Visibility = Visibility.Visible;
            NextFileText.Text = countdown.Remaining > TimeSpan.Zero
                ? $"Next file in {Format.Duration(countdown.Remaining)}"
                : "New file starting…";
            CountdownStyle.Apply(NextFileBadge, [NextFileText, NextFileIcon], countdown.Progress,
                ThemeBrush("TextFillColorSecondaryBrush"), ThemeBrush("CardStrokeColorDefaultBrush"));
        }
        else
        {
            NextFileBadge.Visibility = Visibility.Collapsed;
        }

        // Buttons
        bool connected = _host.IsConnected;
        if (_host.IsRemote)
        {
            // The viewer app: the recorder it watches, its password, and updates.
            ConnectText.Text = "Connection";
            ConnectIcon.Text = "\uE713";
        }
        else
        {
            ConnectText.Text = connected ? "Disconnect" : "Connect";
            ConnectIcon.Text = connected ? "\uE71A" : "\uE768";
        }

        bool stopping = _host.IsStoppingRecording;
        RecordButton.IsEnabled = !stopping;
        RecordText.Text = stopping ? "Stopping…" : recording ? "Stop recording" : "Record";
        RecordDot.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        StopSquare.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;

        bool playingFile = _mode != Mode.Live;
        bool showingPause = playingFile ? !_replayPaused && !_replayEnded : _liveFrozenAt == null;
        PlayPauseIcon.Text = showingPause ? "\uE769" : "\uE768";
        // (greyed out during auto play: it has its own buttons, on its bar)
        bool auto = AutoPlaying;
        PlayPauseButton.IsEnabled = !auto && (playingFile || _livePlaying || _liveFrozenAt != null);
        BackButton.IsEnabled = !auto && (playingFile || RecordingTimeline() != null || (range && !rangeEmpty));
        ForwardButton.IsEnabled = !auto; // (never greyed out at live: a click there says there's nothing ahead)
        bool canStep = playingFile ? !_replayEnded : _livePlaying || _liveFrozenAt != null;
        NextFrameButton.IsEnabled = !auto && canStep;
        PrevFrameButton.IsEnabled = !auto && canStep && (playingFile || (recording && RecordingTimeline() != null));
        UpdateSeekTips(auto);
        UpdateFileName();
        UpdateSpeedUi();
        SnapshotButton.IsEnabled = PictureShowing;

        // The overlay on the live picture (recordings already have it drawn in).
        var overlay = _host.Settings.Overlay;
        bool liveShowing = _mode == Mode.Live && (_livePlaying || _liveFrozenAt != null) && PictureShowing;
        LiveOverlay.ShowText = liveShowing && overlay.ShowOnLive;
        LiveOverlay.FixedTime = _liveFrozenAt;

        UpdateMoving();
        UpdateDetectionMarks(whole);
    }

    /// <summary>The recording a find (or a file from the list) plays from: its name under the date, on the left.</summary>
    private void UpdateFileName()
    {
        string? name = _mode == Mode.File ? _replayFile?.FileName : null;
        if (FileNameText.Text != (name ?? "")) FileNameText.Text = name ?? "";
        FileNameText.Visibility = name != null ? Visibility.Visible : Visibility.Collapsed;
        FileNameText.ToolTip = name != null ? $"Playing from the recording {name}" : null;
    }

    private string DescribePosition(DateTime position, (DateTime Start, DateTime End)? timeline)
    {
        if (_mode == Mode.Live)
        {
            if (_liveFrozenAt is { } frozen)
                return _host.IsRecording
                    ? $"Paused at {frozen:HH:mm:ss}. Press Play to carry on from here."
                    : $"Paused at {frozen:HH:mm:ss}. Press Play to return to live.";
            if (_livePlaying) return DateTime.Now.ToString("HH:mm:ss");
            return _liveActive ? "Connecting…" : "Not connected";
        }

        string text;
        var clock = _stillSeconds != null ? "HH:mm:ss.ff" : "HH:mm:ss"; // frame by frame: to the hundredth
        if (_mode == Mode.File)
        {
            text = position.ToString(position.Date == DateTime.Today ? clock : "ddd d MMM  " + clock);
            // (Of the file itself, also when the timeline covers a longer period.)
            if (FileTimeline() is { } ft) text += $"  ·  {Format.Duration(position - ft.Start)} of {Format.Duration(ft.End - ft.Start)}";
            // (the recording's name: on its own line under this, FileNameText)
        }
        else
        {
            text = position.ToString(clock);
            if (RecordingTimeline() is { } t)
            {
                text += _host.IsRecording
                    ? $"  ·  {Format.Duration(DateTime.Now - position)} behind live"
                    : $"  ·  {Format.Duration(position - t.Start)} into the recording";
            }
        }
        if (_replayEnded) text += "  ·  ended";
        else if (_stillSeconds != null || _playerFrameSteps > 0) text += "  ·  frame by frame";
        else if (_replayPaused) text += "  ·  paused";
        return text;
    }

    // ------------------------------------------------------------------ the Live / Replay switch

    private static readonly Brush LiveHalf = FrozenBrush(0x0D, 0x0D, 0x0D), ReplayHalf = FrozenBrush(0x07, 0x28, 0x45),
        OffText = FrozenBrush(0x8A, 0x8A, 0x8A), OffDot = FrozenBrush(0x5D, 0x5D, 0x5D);

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Lights Live while the live picture is on (its dot turns red once it plays), and Replay while a recording is.
    /// Neither is lit while the live picture is paused or there's no connection.
    /// </summary>
    private void UpdateLiveSwitch()
    {
        bool replay = _mode != Mode.Live, live = !replay && _liveActive && _liveFrozenAt == null;
        LiveButton.Background = LiveHalf;
        LiveButton.Foreground = live || LiveButton.IsMouseOver ? System.Windows.Media.Brushes.White : OffText;
        LiveDot.Fill = live && _livePlaying ? (Brush)FindResource("LiveBrush") : OffDot;
        ReplayButton.Background = replay ? (Brush)FindResource("ReplayBrush") : ReplayHalf;
        ReplayButton.Foreground = replay || ReplayButton.IsMouseOver ? System.Windows.Media.Brushes.White : OffText;
        ReplayDot.Fill = replay ? System.Windows.Media.Brushes.White : OffDot;
        LiveButton.ToolTip = live ? "Live view active" : "Click for live view (L or End)";
        ReplayButton.ToolTip = replay ? "Replay active" : "Click timeline for replay";
        System.Windows.Automation.AutomationProperties.SetItemStatus(LiveButton, live ? "active" : "not active");
        System.Windows.Automation.AutomationProperties.SetItemStatus(ReplayButton, replay ? "active" : "not active");
    }

    /// <summary>The half under the mouse has white words, also when it isn't lit: grey ones are hard to read on the shade.</summary>
    private void SwitchHalf_MouseChanged(object sender, System.Windows.Input.MouseEventArgs e) => UpdateLiveSwitch();

    /// <summary>Live was asked for: say so when its picture is there.</summary>
    private bool _announceLive;
    private int _noteId;

    /// <summary>A note over the picture (also in full screen): there for a couple of seconds, then it fades away.</summary>
    private void ShowNote(string text)
    {
        int id = ++_noteId;
        NoteText.Text = text;
        NotePopup.Visibility = Visibility.Visible;
        // (above the middle while that says why there's no picture)
        NotePopup.Margin = PictureShowing ? new Thickness(24) : new Thickness(24, 24, 24, 260);
        var fade = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames();
        void Key(double opacity, double seconds) => fade.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(
            opacity, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromSeconds(seconds))));
        Key(1, 0.15);
        Key(1, 2.3);
        Key(0, 3);
        fade.Completed += (_, _) =>
        {
            if (id == _noteId) NotePopup.Visibility = Visibility.Collapsed;
        };
        NotePopup.BeginAnimation(OpacityProperty, fade);
        if (Updater.SeparateCopy) _host.Log($"Test: note: {text}");
    }

    private void SetBadge(string text, string brushKey)
    {
        ModeText.Text = text;
        ModeBadge.Background = (Brush)FindResource(brushKey);
    }

    private Brush ThemeBrush(string key) =>
        TryFindResource(key) as Brush ?? System.Windows.SystemColors.ControlTextBrush;

    // The video area always stays visible (the overlay, and in full screen the controls, live on top of it);
    // messages are shown in the overlay instead.
    private void ShowPlaceholder(string text)
    {
        PlaceholderText.Text = text;
        Placeholder.Visibility = Visibility.Visible;
    }

    private void HidePlaceholder() => Placeholder.Visibility = Visibility.Collapsed;

    private bool PictureShowing => Placeholder.Visibility != Visibility.Visible;

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    /// <summary>In a narrow window, Connect and Files (and then Record) show only their icons and the volume bar is
    /// shorter (Clip and Snapshot always show only theirs).</summary>
    private void ControlsRow_SizeChanged(object sender, SizeChangedEventArgs e) => FitControls(e.NewSize.Width);

    private void FitControls(double width)
    {
        if (MoveToggle.Visibility == Visibility.Visible) width -= 36; // (a button more)
        bool compact = width < 1180;
        var labels = compact ? Visibility.Collapsed : Visibility.Visible;
        FilesLabel.Visibility = labels;
        ConnectText.Visibility = labels;
        var iconMargin = new Thickness(0, 0, compact ? 0 : 8, 0);
        FilesIcon.Margin = ConnectIcon.Margin = iconMargin;
        // Narrower still: Record, too, and the volume without its number
        bool tight = width < 1100;
        RecordText.Visibility = VolumeText.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
        RecordDot.Margin = StopSquare.Margin = new Thickness(0, 0, tight ? 0 : 8, 0);
        VolumeSlider.Width = tight ? 60 : compact ? 90 : 125;
    }

    // ------------------------------------------------------------------ audio

    private void ApplyAudio()
    {
        int volume = (int)Math.Round(VolumeSlider.Value);
        bool muted = MuteToggle.IsChecked == true || _clipWindowOpen; // (the Save a clip window's clip is heard instead)
        Enqueue(() =>
        {
            _player.Volume = volume; // above 100 amplifies, as in VLC
            _player.Mute = muted;
        });
    }

    private void UpdateVolumeUi()
    {
        bool muted = MuteToggle.IsChecked == true;
        double volume = Math.Round(VolumeSlider.Value);
        MuteIcon.Text = muted || volume < 0.5 ? "\uE74F" : "\uE767";
        VolumeText.Text = $"{volume}%";
        VolumeText.Foreground = ThemeBrush(volume > 100 ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
        VolumeText.FontWeight = volume > 100 ? FontWeights.SemiBold : FontWeights.Normal;
        MuteToggle.ToolTip = muted ? "Unmute (M)" : "Mute (M)";
    }

    private void ChangeVolume(int delta)
    {
        VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 125);
        if (delta > 0 && MuteToggle.IsChecked == true)
        {
            MuteToggle.IsChecked = false;
            ApplyAudio();
        }
        UpdateVolumeUi();
    }

    // ------------------------------------------------------------------ snapshot and full screen

    private void TakeSnapshot()
    {
        if (!PictureShowing)
        {
            ShowStatus("Nothing on screen to save.");
            return;
        }

        var folder = _host.SnapshotFolder;
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            ShowStatus("Can't save the snapshot: " + ex.Message);
            return;
        }

        // Name the picture after the moment it shows (useful when replaying).
        var when = CurrentPosition();
        var baseName = $"{_host.FilePrefix}_snapshot_{when:yyyy-MM-dd_HH-mm-ss}";
        var path = Path.Combine(folder, baseName + ".png");
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{baseName}_{i}.png");

        if (_stillSeconds != null && FrameStill.Source is System.Windows.Media.Imaging.BitmapSource still)
        {
            // Frame by frame: save the exact frame on screen (the player itself is on a different one).
            try
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(still));
                using (var stream = File.Create(path)) encoder.Save(stream);
                ShowStatus($"Snapshot saved: {Path.GetFileName(path)}");
                _host.Log($"Snapshot saved: {path}");
            }
            catch (Exception ex)
            {
                ShowStatus("Snapshot failed: " + ex.Message);
            }
            return;
        }

        Enqueue(() =>
        {
            bool ok = _player.TakeSnapshot(0, path, 0, 0);
            Dispatcher.InvokeAsync(() =>
            {
                ShowStatus(ok ? $"Snapshot saved: {Path.GetFileName(path)}" : "Snapshot failed.");
                _host.Log(ok ? $"Snapshot saved: {path}" : "Viewer: snapshot failed.");
            });
        });
    }

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _restoreState = WindowState;
            _restoreStyle = WindowStyle;
            _restoreResize = ResizeMode;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; // re-maximize to cover the taskbar
            WindowState = WindowState.Maximized;
            _fullscreen = true;

            // The panel and the list float over the picture, on see-through backgrounds in the theme's colours.
            WindowedPanelHost.Child = null;
            OverlayPanelHost.Background = OverlayBarBrush();
            OverlayPanelHost.Child = ControlPanel;
            OverlayPanelHost.Visibility = Visibility.Visible;

            WindowedFilesHost.Child = null;
            OverlayFilesHost.Background = OverlayBarBrush();
            OverlayFilesHost.Child = FilesPanel;
            OverlayAutoPlayHost.Background = OverlayBarBrush();
            UpdateFilesPanel();
            ShowControlsForAWhile();
        }
        else
        {
            WindowStyle = _restoreStyle;
            ResizeMode = _restoreResize;
            WindowState = _restoreState;
            _fullscreen = false;

            _hideControlsTimer.Stop();
            OverlayPanelHost.Child = null;
            OverlayPanelHost.Visibility = Visibility.Collapsed;
            WindowedPanelHost.Child = ControlPanel;

            OverlayFilesHost.Child = null;
            OverlayFilesHost.Visibility = Visibility.Collapsed;
            WindowedFilesHost.Child = FilesPanel;
            _controlsHidden = false;
            UpdateFilesPanel();
            OverlayRoot.Cursor = null;
        }
        PlaceAutoPlayBar();
        FullscreenIcon.Text = _fullscreen ? "\uE73F" : "\uE740";
        FullscreenButton.ToolTip = _fullscreen ? "Leave full screen (Esc)" : "Full screen (F11 or F, Esc to leave)";
    }

    private Brush OverlayBarBrush()
    {
        var baseColor = (TryFindResource("SolidBackgroundFillColorBaseBrush") as SolidColorBrush)?.Color
                        ?? System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20);
        baseColor.A = 0xE0;
        return new SolidColorBrush(baseColor);
    }

    // ------------------------------------------------------------------ full-screen control panel

    /// <summary>Shows the controls; in full screen they hide again after 2 s without mouse movement.</summary>
    private void ShowControlsForAWhile()
    {
        if (_controlsHidden)
        {
            OverlayPanelHost.Visibility = Visibility.Visible;
            OverlayRoot.Cursor = null;
            _controlsHidden = false;
            _autoBarSuppressed = false; // (a hidden auto play bar comes up with the controls)
            UpdateFilesPanel();
            PlaceAutoPlayBar();
        }
        _hideControlsTimer.Stop();
        if (_fullscreen) _hideControlsTimer.Start();
    }

    /// <summary>
    /// The mouse is somewhere on the control panel or the recordings list (buttons or the space between them), or on
    /// the timeline's hover card (a popup of its own, over the picture).
    /// </summary>
    private bool MouseOnPanels =>
        (OverlayPanelHost.IsVisible && OverlayPanelHost.IsMouseOver) ||
        (OverlayFilesHost.IsVisible && OverlayFilesHost.IsMouseOver) ||
        (OverlayAutoPlayHost.IsVisible && OverlayAutoPlayHost.IsMouseOver) ||
        (OverlayAutoPlayTopHost.IsVisible && OverlayAutoPlayTopHost.IsMouseOver) ||
        (MovePad.IsVisible && MovePad.IsMouseOver) ||
        Marks.MouseOnCard;

    private void TryHideControls()
    {
        _hideControlsTimer.Stop();
        if (!_fullscreen || _controlsHidden) return;

        // Never hide while the mouse is on the panels, a menu or dialog is open, or the timeline is being dragged.
        if (MouseOnPanels || _openPopups > 0 || _dragging || _hold != null)
        {
            _hideControlsTimer.Start();
            return;
        }

        OverlayPanelHost.Visibility = Visibility.Collapsed;
        _controlsHidden = true;
        UpdateFilesPanel();
        PlaceAutoPlayBar();
        OverlayRoot.Cursor = Cursors.None;
    }

    private void Menu_Opened(object sender, RoutedEventArgs e) => _openPopups++;

    private void Menu_Closed(object sender, RoutedEventArgs e)
    {
        _openPopups = Math.Max(0, _openPopups - 1);
        if (_fullscreen) ShowControlsForAWhile();
    }

    private void OverlayRoot_Loaded(object sender, RoutedEventArgs e)
    {
        // The overlay is a separate window. Stop it from taking activation when clicked, so keyboard shortcuts
        // keep going to this window; and pass on any keys it does receive.
        var overlay = GetWindow(OverlayRoot);
        if (overlay == null || ReferenceEquals(overlay, this) || ReferenceEquals(overlay, _overlayWindow)) return;
        _overlayWindow = overlay;
        overlay.PreviewKeyDown += (_, args) => HandleKey(args);
        overlay.PreviewKeyUp += (_, args) => MoveKeyUp(args);
        overlay.Deactivated += (_, _) => LetGoOfKeys();
        // (clicking the full-screen controls makes it the active window all the same: the Clip note goes by both)
        overlay.Activated += (_, _) => ShowClipTip();
        overlay.Deactivated += (_, _) => ClipTipWindowDeactivated();

        var handle = new WindowInteropHelper(overlay).Handle;
        if (handle != IntPtr.Zero)
        {
            const int GWL_EXSTYLE = -20;
            const long WS_EX_NOACTIVATE = 0x08000000;
            var style = GetWindowLongPtr(handle, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(handle, GWL_EXSTYLE, new IntPtr(style | WS_EX_NOACTIVATE));
        }
    }

    private void Overlay_MouseMove(object sender, MouseEventArgs e)
    {
        // WPF also raises MouseMove when the layout changes under a still mouse; only real movement counts.
        var point = OverlayRoot.PointToScreen(e.GetPosition(OverlayRoot));
        if (_lastMousePoint is { } last && Math.Abs(point.X - last.X) < 3 && Math.Abs(point.Y - last.Y) < 3) return;
        _lastMousePoint = point;
        if (_fullscreen) ShowControlsForAWhile();
    }

    private void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (MouseOnPanels) return;
        if (!IsActive) Activate(); // so the keyboard shortcuts work after clicking the picture
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            UndoClickPause(); // the first click of the double-click paused or played: put that back
            ToggleFullscreen();
        }
        else if (e.ClickCount == 1 && _host.Settings.ViewerClickToPause && _autoDone == null) // (auto play done: it waits)
        {
            e.Handled = true;
            ClickPause();
        }
    }

    // A click on the picture pauses or plays straight away. If it turns out to be the first half of a
    // double-click (full screen), the second click puts the pause back as it was.
    private (DateTime At, bool Live)? _clickPause;

    private void ClickPause()
    {
        bool live = _mode == Mode.Live;
        bool undoable = live
            ? _liveFrozenAt == null && _livePlaying
            : _replayFile != null && !_replayEnded && _stillSeconds == null;
        TogglePause();
        _clickPause = undoable ? (DateTime.Now, live) : null;
    }

    private void UndoClickPause()
    {
        if (_clickPause is not { } click) return;
        _clickPause = null;
        if (DateTime.Now - click.At > TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime + 250)) return;

        if (click.Live)
        {
            if (_mode != Mode.Live || _liveFrozenAt == null) return;
            // Carry on live (Play after a pause would carry on from the recording, a moment behind live).
            _liveFrozenAt = null;
            Enqueue(() =>
            {
                if (_player.CanPause) _player.SetPause(false);
                else Dispatcher.InvokeAsync(GoLive); // the pause had to stop the stream
            });
            _ = CheckLiveResumedAsync(_generation);
            UpdateUi();
        }
        else if (_mode != Mode.Live && !_replayEnded && _stillSeconds == null)
        {
            TogglePause();
        }
    }

    /// <summary>A camera that doesn't take up the stream again after a pause gets a fresh connection.</summary>
    private async Task CheckLiveResumedAsync(int generation)
    {
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        if (_mode == Mode.Live && _liveActive && _liveFrozenAt == null && generation == _generation
            && _player.State != VLCState.Playing)
            GoLive();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    // ------------------------------------------------------------------ input

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        HandleKey(e);
        if (!e.Handled) base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        MoveKeyUp(e);
        if (!e.Handled) base.OnPreviewKeyUp(e);
    }

    private void HandleKey(KeyEventArgs e)
    {
        if (e.Handled) return;
        if (AutoPlayKey(e))
        {
            e.Handled = true;
            return;
        }
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool none = mods == ModifierKeys.None;
        bool shift = mods == ModifierKeys.Shift;
        bool handled = true;

        if (Shortcut.Matches(_host.ViewerGesture, e)) Close();
        else if (Shortcut.Matches(_host.FullscreenViewerGesture, e)) _host.OnFullscreenViewerShortcut();
        else if (MoveKeyDown(key)) { }
        else if (key == Key.P && none && _moves != null) OpenPad(!_padOpen);
        else if (key == Key.Space && none) TogglePause();
        else if (e.Key == Key.Left && mods == ModifierKeys.Control) JumpToEvent(next: false);
        else if (e.Key == Key.Right && mods == ModifierKeys.Control) JumpToEvent(next: true);
        else if (e.Key == Key.Left && (none || shift)) Step(-(shift ? BigStep : _backStep));
        else if (e.Key == Key.Right && (none || shift)) Step(shift ? BigStep : _forwardStep);
        else if (e.Key == Key.OemComma && none) StepFrame(forward: false);
        else if (e.Key == Key.OemPeriod && none) StepFrame(forward: true);
        else if ((e.Key == Key.End || e.Key == Key.L) && none) GoLiveIfConnected();
        else if (e.Key == Key.Home && none) GoToStart();
        else if (e.Key == Key.R && mods == ModifierKeys.Control) _host.ToggleRecording();
        else if (e.Key == Key.S && none) TakeSnapshot();
        else if (e.Key == Key.C && none) ToggleClip();
        else if (e.Key == Key.M && none) ToggleMute();
        else if (e.Key == Key.OemOpenBrackets && none) StepSpeed(-1);
        else if (e.Key == Key.OemCloseBrackets && none) StepSpeed(+1);
        else if (e.Key == Key.OemPlus && none) SetSpeed(1);
        else if (e.Key == Key.Up && none) ChangeVolume(+5);
        else if (e.Key == Key.Down && none) ChangeVolume(-5);
        else if ((e.Key == Key.F11 || e.Key == Key.F) && none) ToggleFullscreen();
        else if (e.Key == Key.Escape && none)
        {
            if (_clipStart != null) CancelClip();
            else if (_fullscreen) ToggleFullscreen();
            else if (!_host.IsRemote) Close(); // in the viewer app this window is the app
        }
        else handled = false;

        if (!handled) return;
        e.Handled = true;
        if (_fullscreen && IsLoaded) ShowControlsForAWhile();
    }

    /// <summary>The live picture is playing (not paused, not still connecting).</summary>
    private bool WatchingLive => _mode == Mode.Live && _livePlaying && _liveFrozenAt == null;

    /// <summary>
    /// Live (its button, L or End): the live picture. It closes auto play (Resume goes back to it), and in Lines paged
    /// turns to page 1, the newest finds, where now is. Already watching live, the picture just carries on.
    /// </summary>
    private void GoLiveIfConnected()
    {
        if (!_host.IsConnected)
        {
            ShowNote(_host.IsRemote ? "The live picture isn't available right now." : "Not connected. Click Connect to watch live.");
            return;
        }
        bool closing = AutoPlaying;
        if (closing) StopAutoPlay();
        if (WatchingLive) ShowNote("Live view already active.");
        else
        {
            _announceLive = true; // (said once the picture is there)
            GoLive();
        }
        if (Marks.View == TimelineView.LinesPaged && Marks.Page != 0)
        {
            Marks.Page = 0;
            Rezoom();
            if (Updater.SeparateCopy) _host.Log($"Test: live: page 1 of {Marks.PageCount} shown.");
        }
        if (closing) ShowStatus("Auto play closed for the live picture. Resume auto play (a find's right-click menu) goes back to where it was.");
    }

    private void ToggleMute()
    {
        MuteToggle.IsChecked = MuteToggle.IsChecked != true;
        UpdateVolumeUi();
        ApplyAudio();
    }

    private void TimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSlider || !IsLoaded) return;
        var timeline = ShownTimeline();
        if (timeline is null) return;

        var target = timeline.Value.Start + TimeSpan.FromSeconds(TimelineSlider.Value);
        if (_dragging)
        {
            var clock = target.Date == DateTime.Today ? "HH:mm:ss" : "ddd d MMM  HH:mm:ss";
            PositionText.Text = $"{target.ToString(clock)}  ·  release to play from here";
            return;
        }

        // A click on the bar: wait briefly in case more clicks/keys follow, then seek once.
        _pendingSeek = target;
        _seekDebounce.Stop();
        _seekDebounce.Start();
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e) => _host.ToggleConnection();

    private void RecordButton_Click(object sender, RoutedEventArgs e) => _host.ToggleRecording();

    private void BackButton_Click(object sender, RoutedEventArgs e) => Step(-_backStep);

    private void ForwardButton_Click(object sender, RoutedEventArgs e) => Step(_forwardStep);

    private void PrevFrameButton_Click(object sender, RoutedEventArgs e) => StepFrame(forward: false);

    private void NextFrameButton_Click(object sender, RoutedEventArgs e) => StepFrame(forward: true);

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => TogglePause();

    private void LiveButton_Click(object sender, RoutedEventArgs e) => GoLiveIfConnected();

    private void ReplayButton_Click(object sender, RoutedEventArgs e) => ShowNote(
        _mode != Mode.Live ? "Replay already active."
        : TimelineSlider.IsEnabled ? "Click timeline for replay."
        : "There's nothing recorded to replay yet.");

    private void SnapshotButton_Click(object sender, RoutedEventArgs e) => TakeSnapshot();

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => _host.OpenSettings();

    private void MuteToggle_Click(object sender, RoutedEventArgs e)
    {
        UpdateVolumeUi();
        ApplyAudio();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        UpdateVolumeUi();
        ApplyAudio();
    }
}
