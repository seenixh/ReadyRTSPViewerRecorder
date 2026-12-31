using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using Brush = System.Windows.Media.Brush;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace RtspRecorder;

public partial class MainWindow : Window
{
    private const int MaxLogLines = 3000;
    private static readonly string[] VideoExtensions = [".mp4", ".mkv", ".ts"];

    private readonly AppSettings _settings;
    private readonly bool _autoStartRequested;
    private readonly LibVLC _libVlc;
    private readonly VlcMediaPlayer _player;
    private readonly DispatcherTimer _uiTimer;
    private readonly ObservableCollection<RecordingFile> _files = [];
    private readonly bool _uiReady;
    private int _logLineCount;
    private int _tick;

    // LibVLC calls must not run on its own event threads, and Play/Stop can block, so they run
    // one after another on a background chain.
    private readonly object _playerQueueLock = new();
    private Task _playerQueue = Task.CompletedTask;

    // Preview state
    private bool _previewWanted;
    private int _previewAttempt;
    private int _previewGeneration;
    private bool _previewPlaying;

    // Recording state
    private FfmpegRecorder? _recorder;
    private RecordingOptions? _recordingOptions;
    private DateTime _sessionStart;
    private RecordingFile? _activeFile;
    private DateTime _activeFileStart;
    private int _sessionFileCount;
    private long _sessionCompletedBytes;
    private double? _bitrateKbps;
    private readonly Queue<(DateTime Time, long Bytes)> _byteSamples = new();
    private bool _stopping;
    private bool _closeAfterStop;
    private string? _listedFolder;

    // FFmpeg counts file lengths from the start of each of its runs (a reconnect starts a new run).
    private bool _newRun;
    private DateTime _runStart;
    private int _runFileIndex;

    private readonly DispatcherTimer _overlaySaveTimer;

    // Finding people and vehicles
    private readonly DetectionService _detections;
    private volatile string? _recordingPath;   // the file being written now (read by detection's background work)

    // Files of the current (or most recent) recording, oldest first: the viewer's timeline.
    private List<RecordingFile> _sessionFiles = [];
    private ViewerWindow? _viewer;
    private bool _closing;

    // Tray, system-wide shortcut, deleting old recordings
    private TrayIcon? _tray;
    private GlobalHotkey? _hotkey, _fullscreenHotkey;
    private KeyGesture? _viewerGesture, _fullscreenGesture;
    private bool _exitRequested;      // a real exit (tray menu, Windows shutdown), not "close to tray"
    private bool _hiddenToTray;
    private bool _trayTipShown;
    private bool _previewSuspended;   // preview paused while nobody can see it (window in the tray or minimized)
    private DispatcherTimer? _minimizedPause;

    /// <summary>How long the window stays minimized before its preview stops (a quick look elsewhere doesn't reconnect).</summary>
    private static readonly TimeSpan MinimizedPauseAfter = TimeSpan.FromSeconds(10);
    private bool _pruneRunning;
    private bool _settingCheckQuietly; // the app is changing a checkbox itself; don't treat it as the user's choice
    private DateTime? _lastPrune;

    internal MainWindow(bool autoStartRequested, UpdateResume? resume = null, bool restartedByUpdate = false)
    {
        InitializeComponent();
        _autoStartRequested = autoStartRequested;
        _resume = resume;
        _restartedByUpdate = restartedByUpdate;
        _settings = AppSettings.Load();

        _libVlc = new LibVLC("--no-video-title-show", "--no-snapshot-preview");
        _player = new VlcMediaPlayer(_libVlc) { EnableHardwareDecoding = true };
        _player.Playing += (_, _) => Dispatcher.InvokeAsync(OnPreviewPlaying);
        _player.EncounteredError += (_, _) => Dispatcher.InvokeAsync(() => OnPreviewLost("Couldn't play the stream"));
        _player.EndReached += (_, _) => Dispatcher.InvokeAsync(() => OnPreviewLost("The stream stopped"));

        FilesList.ItemsSource = _files;
        LoadSettingsIntoUi();
        SetUpSettingsPage();

        // The overlay over the preview is a separate window that LibVLCSharp keeps up whenever the video view is
        // loaded, even while the view is hidden or this window is in the tray; it follows the view from here.
        VideoView.IsVisibleChanged += (_, _) => SyncPreviewOverlayWindow();

        // Overlay card: bound straight to the settings, saved shortly after each change.
        _overlaySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _overlaySaveTimer.Tick += (_, _) =>
        {
            _overlaySaveTimer.Stop();
            _settings.Save();
            _ = UpdateRecordingOverlayAsync();
        };
        OverlayCard.DataContext = _settings.Overlay;
        OverlayEncoderCombo.DataContext = _settings.Overlay;   // in Settings > Performance
        PreviewOverlay.Settings = _settings.Overlay;
        _settings.Overlay.Changed += OnOverlayChanged;

        _detections = new DetectionService(
            () => FfmpegLocator.Find(_settings.FfmpegPath ?? ""),
            message => Dispatcher.InvokeAsync(() => AppendLog(message)));
        _detections.Changed += path => Dispatcher.InvokeAsync(() => OnDetectionsChanged(path));
        _detections.StatusChanged += () => Dispatcher.InvokeAsync(UpdateDetectionStatus);
        _detections.Found += (path, found) => Dispatcher.InvokeAsync(() => OnFound(path, found));
        _detections.Finished += finished => Dispatcher.InvokeAsync(() => OnDetectionFinished(finished));
        LoadDetectionSettingsIntoUi();
        LoadActivitySettingsIntoUi();
        SetUpWeather();
        SetUpSensor();

        _uiReady = true;
        OnOverlayChanged();
        _overlaySaveTimer.Stop();
        UpdateOptionHints();
        UpdateRecordingUi();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => OnUiTick();
        _uiTimer.Start();

        Loaded += OnLoaded;
    }

    // ------------------------------------------------------------------ startup / shutdown

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        VideoView.MediaPlayer = _player;
        AppLog.DeleteOldLogs(TimeSpan.FromDays(30));
        MaskPrivateNames();
        AppendLog(LogReport.StartLine, LogKind.Info);
        if (AppSettings.LoadTrouble is { } trouble) AppendLog(trouble.Text, trouble.Kind);
        _ = Task.Run(() => FontCatalog.Families); // read the installed fonts before the Overlay card needs them
        UpdateFfmpegStatus();
        LoadExistingFiles();
        UpdateFreeSpace();
        SetUpTrayAndHotkey();
        Dispatcher.InvokeAsync(SyncPreviewOverlayWindow, DispatcherPriority.ApplicationIdle); // after LibVLCSharp shows it
        var recordings = OutputFolderBox.Text.Trim();
        _ = Task.Run(() =>
        {
            DetectionStore.DeleteOrphans(recordings); // results of recordings deleted outside the app
            DeleteLeftoverParts(recordings);
        });
        UpdateDetectionStatus();
        if (_settings.PruneEnabled) _ = RunPruneAsync(announce: false);
        _ = RunSpaceCheckAsync(announce: false);
        if (_settings.Web.Enabled && _settings.Web.HasPassword) _ = RestartWebServerAsync();
        StartUpdater();

        if (_resume != null)
        {
            ResumeAfterUpdate(_resume);
        }
        else if (_autoStartRequested || _settings.AutoStartOnLaunch)
        {
            if (GetStreamUrl(out _) != null)
            {
                AppendLog("Auto-start: connecting and starting to record.");
                StartPreview();
                StartRecording();
            }
            else
            {
                AppendLog("Auto-start skipped: no stream URL has been set.");
            }
        }
        // The Settings page goes back into its own window if it was in one (once the window shows, not in the tray)
        Dispatcher.InvokeAsync(RestoreSettingsWindow, DispatcherPriority.ApplicationIdle);
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_settings.CloseToTray && _tray != null && !_exitRequested)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (_recorder != null && !_closeAfterStop)
        {
            e.Cancel = true;
            var answer = MessageBox.Show(this,
                "A recording is in progress.\n\nStop recording and close Ready RTSP Viewer/Recorder?",
                "Ready RTSP Viewer/Recorder", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                _exitRequested = false;
                return;
            }

            await StopRecordingAsync();
            _closeAfterStop = true;
            Close();
            return;
        }

        SaveSensorSettings(); // (a box that's still being typed in)
        SaveSettingsFromUi();
        _closing = true;
        _viewer?.Close();
        CloseSettingsWindowForExit();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _uiTimer.Stop();
        UpdateAtExit();
        _overlaySaveTimer.Stop();
        _settings.Overlay.Changed -= OnOverlayChanged;
        PreviewOverlay.Settings = null;
        _placeSearch?.Cancel();
        _weather.Dispose();
        _sensorSearch?.Cancel();
        _temperatureSensor.Dispose();
        _humiditySensor.Dispose();
        StopWebServerForExit();
        _detections.Dispose();
        _hotkey?.Dispose();
        _fullscreenHotkey?.Dispose();
        _tray?.Dispose();
        _alerts.Dispose();
        _keepAwake.Dispose();
        StopMovingForExit();
        _previewWanted = false;
        var stop = EnqueuePlayer(() => _player.Stop());
        if (stop.Wait(TimeSpan.FromSeconds(3)))
        {
            VideoView.MediaPlayer = null;
            _player.Dispose();
            _libVlc.Dispose();
        }
        base.OnClosed(e);
    }

    /// <summary>Called when Windows is shutting down or logging off.</summary>
    public void StopRecordingForShutdown()
    {
        _exitRequested = true; // don't hide to the tray while Windows is shutting down
        _sessionEnding = true;  // (nor install an update)
        var recorder = _recorder;
        if (recorder == null) return;
        AppendLog("Windows is shutting down; finishing the current recording.");
        try { recorder.StopAsync().Wait(TimeSpan.FromSeconds(8)); }
        catch { /* best effort */ }
        _closeAfterStop = true;
    }

    // ------------------------------------------------------------------ settings

    private void LoadSettingsIntoUi()
    {
        UrlBox.Text = _settings.Url;
        UserBox.Text = _settings.Username;
        PasswordInput.Password = _settings.Password;
        TransportCombo.SelectedIndex = (int)_settings.Transport;
        if (GetStreamUrl(out _) != null) PlaceholderText.Text = "Click Connect to preview the stream.";

        OutputFolderBox.Text = _settings.OutputFolder;
        PrefixBox.Text = _settings.FilePrefix;
        FormatCombo.SelectedIndex = (int)_settings.Format;
        SplitCheck.IsChecked = _settings.SplitEnabled;
        SegmentLengthBox.Text = _settings.SegmentValue.ToString(CultureInfo.CurrentCulture);
        SegmentUnitCombo.SelectedIndex = (int)_settings.SegmentUnit;
        AlignCheck.IsChecked = _settings.AlignToClock;
        AudioCheck.IsChecked = _settings.RecordAudio;
        AutoStartCheck.IsChecked = _settings.AutoStartOnLaunch;

        FfmpegPathBox.Text = _settings.FfmpegPath ?? "";
        CachingBox.Text = _settings.NetworkCachingMs.ToString(CultureInfo.InvariantCulture);
        MuteToggle.IsChecked = _settings.PreviewMuted;
        UpdateMuteUi();

        CloseToTrayCheck.IsChecked = _settings.CloseToTray;
        ClickToPauseCheck.IsChecked = _settings.ViewerClickToPause;
        PruneCheck.IsChecked = _settings.PruneEnabled;
        PruneDaysBox.Text = _settings.PruneDays.ToString(CultureInfo.CurrentCulture);
        UpdatePruneHint();

        SettingsPathText.Text = $"Settings: {AppSettings.SettingsFolder}\nLogs: {AppLog.Folder}\n" +
                                "The stream URL and password are stored encrypted for your Windows account.";
        LoadWebSettingsIntoUi();
    }

    private void SaveSettingsFromUi()
    {
        _settings.Url = RtspUrl.Normalize(UrlBox.Text);
        _settings.Username = UserBox.Text.Trim();
        _settings.Password = PasswordInput.Password;
        _settings.Transport = SelectedTransport;

        _settings.OutputFolder = OutputFolderBox.Text.Trim();
        _settings.FilePrefix = PrefixBox.Text.Trim();
        _settings.Format = SelectedFormat;
        _settings.SplitEnabled = SplitCheck.IsChecked == true;
        if (TryParseNumber(SegmentLengthBox.Text, out var segmentValue) && segmentValue > 0)
            _settings.SegmentValue = segmentValue;
        _settings.SegmentUnit = SelectedUnit;
        _settings.AlignToClock = AlignCheck.IsChecked == true;
        _settings.RecordAudio = AudioCheck.IsChecked == true;
        _settings.AutoStartOnLaunch = AutoStartCheck.IsChecked == true;

        _settings.FfmpegPath = string.IsNullOrWhiteSpace(FfmpegPathBox.Text) ? null : FfmpegPathBox.Text.Trim();
        if (int.TryParse(CachingBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var caching))
            _settings.NetworkCachingMs = Math.Clamp(caching, 0, 60_000);
        _settings.PreviewMuted = MuteToggle.IsChecked == true;

        _settings.Save();
    }

    private ContainerFormat SelectedFormat =>
        FormatCombo.SelectedIndex is >= 0 and <= 2 ? (ContainerFormat)FormatCombo.SelectedIndex : ContainerFormat.Mp4;

    private SegmentUnit SelectedUnit =>
        SegmentUnitCombo.SelectedIndex is >= 0 and <= 2 ? (SegmentUnit)SegmentUnitCombo.SelectedIndex : SegmentUnit.Minutes;

    private RtspTransport SelectedTransport =>
        TransportCombo.SelectedIndex is >= 0 and <= 2 ? (RtspTransport)TransportCombo.SelectedIndex : RtspTransport.Auto;

    // ------------------------------------------------------------------ input helpers

    private string? GetStreamUrl(out string error)
    {
        error = "";
        var raw = RtspUrl.Normalize(UrlBox.Text);
        if (raw.Length == 0)
        {
            error = "Enter the camera's stream address, for example:\nrtsp://192.168.1.20:554/stream1";
            return null;
        }
        LogPrivacy.AddPrivateHost(raw, LogPrivacy.CameraMark); // (FFmpeg's messages name the camera without its address)
        return RtspUrl.WithCredentials(raw, UserBox.Text.Trim(), PasswordInput.Password);
    }

    /// <summary>Shows the cleaned-up address (e.g. a doubled "rtsp://rtsp://" fixed) in the box.</summary>
    private void NormalizeUrlBox()
    {
        var normalized = RtspUrl.Normalize(UrlBox.Text);
        if (normalized.Length > 0 && normalized != UrlBox.Text) UrlBox.Text = normalized;
    }

    private void UrlBox_LostFocus(object sender, RoutedEventArgs e) => NormalizeUrlBox();

    private static bool TryParseNumber(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private bool TryGetSegmentLength(out TimeSpan? length, out string error)
    {
        length = null;
        error = "";
        if (SplitCheck.IsChecked != true) return true;

        if (!TryParseNumber(SegmentLengthBox.Text, out var value) || value <= 0 || double.IsInfinity(value))
        {
            error = "Enter how long each file should be (a number greater than 0).";
            return false;
        }

        double seconds = SelectedUnit switch
        {
            SegmentUnit.Seconds => value,
            SegmentUnit.Hours => value * 3600,
            _ => value * 60,
        };

        if (seconds < 5)
        {
            error = "Each file must be at least 5 seconds long.";
            return false;
        }
        if (seconds > TimeSpan.FromDays(7).TotalSeconds)
        {
            error = "Each file can be at most 7 days long. Turn off \"Start a new file every\" to record one continuous file.";
            return false;
        }

        length = TimeSpan.FromSeconds(Math.Round(seconds, 3));
        return true;
    }

    private Brush ThemeBrush(string key) =>
        TryFindResource(key) as Brush ?? System.Windows.SystemColors.ControlTextBrush;

    private void ShowError(string message) =>
        MessageBox.Show(DialogOwner, message, "Ready RTSP Viewer/Recorder", MessageBoxButton.OK, MessageBoxImage.Warning);

    private Task EnqueuePlayer(Action action)
    {
        lock (_playerQueueLock)
        {
            _playerQueue = _playerQueue.ContinueWith(_ =>
            {
                try { action(); }
                catch (Exception ex) { Dispatcher.InvokeAsync(() => AppendLog("Player error: " + ex.Message)); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return _playerQueue;
        }
    }

    // ------------------------------------------------------------------ preview

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_previewWanted) StopPreview();
        else StartPreview();
    }

    private void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (_previewWanted) StopPreview();
        StartPreview();
    }

    private bool StartPreview()
    {
        NormalizeUrlBox();
        var url = GetStreamUrl(out var error);
        if (url == null)
        {
            ShowError(error);
            return false;
        }

        SaveSettingsFromUi();
        _previewWanted = true;
        _previewAttempt = 0;
        ConnectText.Text = "Disconnect";
        ConnectIcon.Text = "";
        AppendLog("Preview: connecting to " + RtspUrl.Mask(url));
        PlayPreview(url);
        UseCamera(now: true);
        RaiseStreamStateChanged();
        return true;
    }

    private void PlayPreview(string url)
    {
        if (_hiddenToTray || (WindowState == WindowState.Minimized && !PreviewSoundOn))
        {
            // Nobody can see it: start it when the window is shown again.
            _previewSuspended = true;
            return;
        }

        int generation = ++_previewGeneration;
        int caching = _settings.NetworkCachingMs;
        // Only force TCP when asked to. Forcing it against a UDP-only server (e.g. VLC's RTSP server) makes
        // LibVLC fall back to UDP without sending keep-alives, so the server drops the preview every 60 s.
        // Without it LibVLC uses UDP and switches to TCP by itself if no data arrives.
        bool forceTcp = SelectedTransport == RtspTransport.Tcp;
        _previewPlaying = false;
        PreviewOverlay.VideoSize = System.Windows.Size.Empty; // until the picture's size is known
        ShowPlaceholder("Connecting…");
        PreviewStatusText.Text = "Connecting…";

        EnqueuePlayer(() =>
        {
            if (generation != Volatile.Read(ref _previewGeneration)) return; // superseded by a newer request
            using var media = new Media(_libVlc, url, FromType.FromLocation);
            media.AddOption($":network-caching={caching}");
            if (forceTcp) media.AddOption(":rtsp-tcp");
            _player.Play(media);
        });
    }

    private void StopPreview()
    {
        _previewWanted = false;
        _previewSuspended = false;
        _previewPlaying = false;
        _previewGeneration++;
        EnqueuePlayer(() => _player.Stop());
        ConnectText.Text = "Connect";
        ConnectIcon.Text = "";
        SnapshotButton.IsEnabled = false;
        PreviewStatusText.Text = "Not connected";
        ShowPlaceholder(_recorder != null
            ? "Preview is off. Recording continues in the background."
            : "Not connected. Click Connect to preview the stream.");
        AppendLog("Preview: disconnected.");
        RaiseStreamStateChanged();
    }

    private void OnPreviewPlaying()
    {
        if (!_previewWanted) return;
        _previewAttempt = 0;
        _previewPlaying = true;
        HidePlaceholder();
        SnapshotButton.IsEnabled = true;
        PreviewStatusText.Text = "Live";
        _player.Mute = MuteToggle.IsChecked == true || _viewer != null;
        AppendLog("Preview: playing.");
    }

    private async void OnPreviewLost(string reason)
    {
        if (!_previewWanted || _previewSuspended) return;
        int generation = _previewGeneration;
        _previewPlaying = false;
        _previewAttempt++;
        int delay = Math.Min(30, 2 * _previewAttempt);

        SnapshotButton.IsEnabled = false;
        ShowPlaceholder($"{reason}.\nTrying again in {delay} seconds…");
        PreviewStatusText.Text = "Reconnecting…";
        AppendLog($"Preview: {reason.ToLowerInvariant()}. Retrying in {delay} s.");

        await Task.Delay(TimeSpan.FromSeconds(delay));
        if (!_previewWanted || generation != _previewGeneration) return;

        var url = GetStreamUrl(out _);
        if (url != null) PlayPreview(url);
    }

    private void ShowPlaceholder(string text)
    {
        PlaceholderText.Text = text;
        Placeholder.Visibility = Visibility.Visible;
        VideoView.Visibility = Visibility.Hidden;
    }

    private void HidePlaceholder()
    {
        Placeholder.Visibility = Visibility.Collapsed;
        VideoView.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Shows the preview's overlay window only while the preview itself can be seen. Otherwise it would stay on
    /// the desktop (black bars, date/time) after the window goes to the tray, or cover the "not connected" text.
    /// </summary>
    private void SyncPreviewOverlayWindow()
    {
        var overlay = GetWindow(PreviewOverlay);
        if (overlay == null || ReferenceEquals(overlay, this)) return;

        // Dragging the date/time or text on the preview mustn't take the keyboard from this window.
        WindowActivation.PreventActivation(overlay);

        bool show = VideoView.IsVisible;
        if (show && !overlay.IsVisible)
        {
            // Showing it lifts this window too. With the viewer on top (e.g. Connect pressed in the viewer), put
            // both back under it, or this window would cover the viewer and take its clicks.
            bool viewerOnTop = _viewer is { IsVisible: true } viewer && WindowActivation.IsAbove(viewer, this);
            overlay.ShowActivated = false;
            overlay.Show();
            WindowActivation.PreventActivation(overlay);
            if (viewerOnTop) WindowActivation.PutBelow(_viewer!, this, overlay);
        }
        else if (!show && overlay.IsVisible)
        {
            overlay.Hide();
        }
    }

    private void MuteToggle_Click(object sender, RoutedEventArgs e)
    {
        UpdateMuteUi();
        ApplyPreviewMute();
    }

    private void UpdateMuteUi()
    {
        bool muted = MuteToggle.IsChecked == true;
        MuteIcon.Text = muted ? "" : "";
        MuteText.Text = muted ? "Muted" : "Sound on";
    }

    private void SnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = OutputFolderBox.Text.Trim();
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            ShowError($"Can't save to \"{folder}\":\n{ex.Message}");
            return;
        }

        var prefix = RecordingOptions.SanitizePrefix(PrefixBox.Text);
        var path = Path.Combine(folder, $"{prefix}_snapshot_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png");
        EnqueuePlayer(() =>
        {
            bool ok = _player.TakeSnapshot(0, path, 0, 0);
            Dispatcher.InvokeAsync(() => AppendLog(ok ? $"Snapshot saved: {path}" : "Snapshot failed."));
        });
    }

    // ------------------------------------------------------------------ recording

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder != null) _ = StopRecordingAsync();
        else StartRecording();
    }

    private bool StartRecording() => TryStartRecording(quiet: false) == null;

    /// <summary>
    /// Starts recording; null when it started (or already was), otherwise what's wrong. When <paramref name="quiet"/>
    /// (started from the web page), the problem is only returned, not shown in a message box on this PC.
    /// </summary>
    private string? TryStartRecording(bool quiet)
    {
        if (_recorder != null) return null;

        NormalizeUrlBox();
        var url = GetStreamUrl(out var urlError);
        if (url == null) return Fail(urlError, null);

        if (!TryGetSegmentLength(out var segmentLength, out var lengthError)) return Fail(lengthError, 0);

        var folder = OutputFolderBox.Text.Trim();
        if (folder.Length == 0) return Fail("Choose a folder to save recordings to.", 0);

        try
        {
            folder = Path.GetFullPath(folder);
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            return Fail($"Can't save recordings to \"{folder}\":\n{ex.Message}", 0);
        }

        var ffmpeg = FfmpegLocator.Find(FfmpegPathBox.Text.Trim());
        if (ffmpeg == null)
        {
            return Fail("FFmpeg was not found, and it is needed to record.\n\n" +
                        "Install it by running:  winget install Gyan.FFmpeg\n" +
                        "or put ffmpeg.exe next to RtspRecorder.exe, or choose it on the Advanced tab.", -1);
        }

        OutputFolderBox.Text = folder;
        SaveSettingsFromUi();
        UseCamera(); // (detection goes by whether the camera can turn)
        _detections.Options = DetectionOptionsNow();

        // The date/time and text overlay, drawn by FFmpeg (which means re-encoding the video).
        OverlayDrawing? overlay = null;
        PrepareRecordingOverlay(ffmpeg);
        if (_settings.Overlay.AppliesToRecordings)
        {
            try
            {
                var (clock, text) = OverlayFilter.Texts(_settings.Overlay);
                OverlayFilter.WriteTexts(RecordingOverlayFolder, clock, text);
                overlay = DrawRecordingOverlay();
            }
            catch (Exception ex)
            {
                AppendLog("Couldn't prepare the date/time and text overlay, so recording without it: " + ex.Message);
            }
        }

        var options = new RecordingOptions
        {
            Url = url,
            OutputFolder = folder,
            FilePrefix = RecordingOptions.SanitizePrefix(PrefixBox.Text),
            Format = SelectedFormat,
            SegmentLength = segmentLength,
            AlignToClock = AlignCheck.IsChecked == true && segmentLength != null,
            IncludeAudio = AudioCheck.IsChecked == true,
            Transport = SelectedTransport,
            Overlay = overlay,
            Encoder = _settings.Overlay.Encoder,
        };

        var recorder = new FfmpegRecorder(ffmpeg);
        recorder.SegmentStarted += path => Dispatcher.InvokeAsync(() => OnSegmentStarted(path));
        recorder.SegmentCompleted += path => Dispatcher.InvokeAsync(() => OnSegmentCompleted(path));
        recorder.StateChanged += state => Dispatcher.InvokeAsync(() => OnRecorderStateChanged(recorder, state));
        recorder.LogMessage += message => Dispatcher.InvokeAsync(() => AppendLog(message));

        if (!string.Equals(_listedFolder, folder, StringComparison.OrdinalIgnoreCase)) LoadExistingFiles();

        _recorder = recorder;
        _recordingOptions = options;
        _sessionStart = DateTime.Now;
        _sessionFileCount = 0;
        _sessionFiles = [];
        _sessionCompletedBytes = 0;
        _bitrateKbps = null;
        _byteSamples.Clear();
        _activeFile = null;
        _newRun = true;
        RecorderErrorText.Visibility = Visibility.Collapsed;

        var splitText = segmentLength is { } s
            ? $"new file every {DescribeLength(s)}{(options.AlignToClock ? ", aligned to the clock" : "")}"
            : "one continuous file";
        AppendLog($"Recording started: {RecordingOptions.Extension(options.Format).ToUpperInvariant()}, {splitText}, to {folder}");
        AppendLog($"Using FFmpeg: {ffmpeg}");
        StartWatchingRecording();

        try
        {
            recorder.Start(options);
        }
        catch (Exception ex)
        {
            _recorder = null;
            _recordingOptions = null;
            UpdateRecordingUi();
            return Fail("Could not start recording:\n" + ex.Message, null);
        }

        UpdateRecordingUi();
        UpdateRecordingStats();
        UpdateOverlayHint();
        return null;

        // Shows the problem (with the Recording card, where it can be fixed, when there's a tab number), and returns it.
        string Fail(string message, int? tab)
        {
            if (quiet) return message;
            if (tab != null) ShowSettingsCard(RecordingCard);
            ShowError(message);
            return message;
        }
    }

    private async Task StopRecordingAsync()
    {
        var recorder = _recorder;
        if (recorder == null || _stopping) return;

        _stopping = true;
        UpdateRecordingUi();
        AppendLog("Stopping recording…");

        await recorder.StopAsync();
        recorder.Dispose();
        // Let the recorder's last events (final file, exit code) reach the UI before summarizing.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);

        _recorder = null;
        _recordingOptions = null;
        _stopping = false;
        _bitrateKbps = null;
        _recordingPath = null; // detection finishes the last file once it stops growing
        if (_activeFile != null)
        {
            _activeFile.IsActive = false;
            _activeFile.Ended ??= DateTime.Now;
            _activeFile.RefreshSize();
            _activeFile = null;
        }

        AppendLog($"Recording stopped. {_sessionFileCount} file(s) recorded this session.");
        UpdateRecordingUi();
        UpdateRecordingStats();
        UpdateOverlayHint();
        if (!_previewWanted) ShowPlaceholder("Not connected. Click Connect to preview the stream.");
    }

    private void OnSegmentStarted(string path)
    {
        if (_activeFile != null)
        {
            _activeFile.IsActive = false;
            _activeFile.RefreshSize();
        }

        var file = _files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        if (file == null)
        {
            file = new RecordingFile(path, DateTime.Now);
            _files.Insert(0, file);
        }

        file.IsActive = true;
        _activeFile = file;
        _activeFileStart = DateTime.Now;
        if (_newRun)
        {
            _newRun = false;
            _runStart = _activeFileStart;
            _runFileIndex = 0;
        }
        else
        {
            _runFileIndex++;
            // FFmpeg's clock starts at the first frame, which comes a moment before the first file is opened.
            // A split never happens before its boundary, so the earliest estimate from the splits seen so far
            // is the closest one.
            if (_recordingOptions?.SegmentLength is { } length)
            {
                var origin = _activeFileStart - TimeSpan.FromTicks(length.Ticks * _runFileIndex);
                if (origin < _runStart) _runStart = origin;
            }
        }
        if (!_sessionFiles.Contains(file)) _sessionFiles.Add(file);
        _sessionFileCount++;
        NoFilesText.Visibility = Visibility.Collapsed;

        // Look for people and vehicles in it as it's being written.
        _recordingPath = path;
        if (_settings.Detection.Enabled) FollowForDetection(path);
        UpdateRecordingStats();
        RaiseStreamStateChanged();
    }

    private void OnSegmentCompleted(string path)
    {
        var file = _sessionFiles.LastOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))
                   ?? _files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        if (file == null) return;

        file.IsActive = false;
        file.Ended ??= DateTime.Now;
        file.RefreshSize();
        _sessionCompletedBytes += file.Size;
        if (ReferenceEquals(_activeFile, file)) _activeFile = null;
        AppendLog($"Finished file: {file.FileName} ({Format.Bytes(file.Size)})");
        RaiseStreamStateChanged();
    }

    private void OnRecorderStateChanged(FfmpegRecorder recorder, RecorderState state)
    {
        if (!ReferenceEquals(recorder, _recorder)) return;

        if (state is RecorderState.Connecting or RecorderState.Reconnecting) _newRun = true;
        if (state == RecorderState.Recording) UpdateOverlayHint();

        if (state == RecorderState.Reconnecting && !string.IsNullOrEmpty(recorder.LastError))
        {
            RecorderErrorText.Text = "Last error: " + recorder.LastError;
            RecorderErrorText.Visibility = Visibility.Visible;
        }
        else if (state == RecorderState.Recording)
        {
            RecorderErrorText.Visibility = Visibility.Collapsed;
        }

        UpdateRecordingStats();
    }

    private void UpdateRecordingUi()
    {
        bool active = _recorder != null;

        RecordButtonText.Text = _stopping ? "Stopping…" : active ? "Stop recording" : "Start recording";
        RecordDot.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        StopSquare.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        RecordButton.Background = (Brush)FindResource(active ? "RecordActiveBrush" : "RecordIdleBrush");
        RecordButton.IsEnabled = !_stopping;

        RecordingOptionsPanel.IsEnabled = !active;
        FfmpegPathBox.IsEnabled = !active;
        UrlBox.IsEnabled = !active;
        FindCamerasButton.IsEnabled = !active;
        UserBox.IsEnabled = !active;
        PasswordInput.IsEnabled = !active;
        TransportCombo.IsEnabled = !active;

        KeepPcAwake(active);
        RecBadge.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        Title = active ? "● REC — Ready RTSP Viewer/Recorder" : "Ready RTSP Viewer/Recorder";
        UpdateTray();
        RaiseStreamStateChanged();
    }

    private void UpdateRecordingStats()
    {
        var recorder = _recorder;
        if (recorder == null)
        {
            StateValue.Text = "Not recording";
            StateValue.Foreground = ThemeBrush("TextFillColorPrimaryBrush");
            CurrentFileValue.Text = "—";
            CurrentFileValue.ToolTip = null;
            ThisFileValue.Text = "—";
            NextSplitValue.Text = "—";
            ResetCountdownStyle();
            SessionValue.Text = _sessionFileCount > 0
                ? $"Last session: {_sessionFileCount} file(s)"
                : "—";
            BitrateValue.Text = "—";
            return;
        }

        var now = DateTime.Now;
        var options = _recordingOptions!;
        var sessionElapsed = now - _sessionStart;
        RecBadgeText.Text = "REC " + Format.Duration(sessionElapsed);

        (StateValue.Text, var stateBrushKey) = (_stopping ? RecorderState.Stopping : recorder.State) switch
        {
            RecorderState.Connecting => ("Connecting to camera…", "SystemFillColorCautionBrush"),
            RecorderState.Recording => ("Recording", "RecRedBrush"),
            RecorderState.Reconnecting => ("Connection lost — reconnecting…", "SystemFillColorCautionBrush"),
            RecorderState.Stopping => ("Finishing the current file…", "TextFillColorPrimaryBrush"),
            _ => ("Starting…", "TextFillColorPrimaryBrush"),
        };
        StateValue.Foreground = ThemeBrush(stateBrushKey);

        if (_activeFile != null)
        {
            _activeFile.RefreshSize();
            CurrentFileValue.Text = _activeFile.FileName;
            CurrentFileValue.ToolTip = _activeFile.Path;

            var fileElapsed = now - _activeFileStart;
            if (options.SegmentLength is { } segment && NextFileCountdown() is { } countdown)
            {
                ThisFileValue.Text = $"{Format.Duration(fileElapsed)} of {Format.Duration(segment)}";
                NextSplitValue.Text = countdown.Remaining > TimeSpan.Zero
                    ? Format.Duration(countdown.Remaining)
                    : "starting…";
                CountdownStyle.Apply(NextSplitBadge, [NextSplitValue], countdown.Progress,
                    ThemeBrush("TextFillColorPrimaryBrush"), System.Windows.Media.Brushes.Transparent);
            }
            else
            {
                ThisFileValue.Text = Format.Duration(fileElapsed);
                NextSplitValue.Text = "Not splitting (one continuous file)";
                ResetCountdownStyle();
            }
        }
        else
        {
            CurrentFileValue.Text = "Waiting for the stream…";
            CurrentFileValue.ToolTip = null;
            ThisFileValue.Text = "—";
            NextSplitValue.Text = "—";
            ResetCountdownStyle();
        }

        long totalBytes = _sessionCompletedBytes + (_activeFile?.Size ?? 0);

        // FFmpeg can't report a bitrate when splitting files, so measure how fast the files grow (over ~6 s).
        _byteSamples.Enqueue((now, totalBytes));
        while (now - _byteSamples.Peek().Time > TimeSpan.FromSeconds(6)) _byteSamples.Dequeue();
        var (firstTime, firstBytes) = _byteSamples.Peek();
        double window = (now - firstTime).TotalSeconds;
        _bitrateKbps = window >= 2 && totalBytes >= firstBytes ? (totalBytes - firstBytes) * 8 / 1000.0 / window : null;
        SessionValue.Text = $"{Format.Duration(sessionElapsed)} · {_sessionFileCount} file(s) · {Format.Bytes(totalBytes)}";
        BitrateValue.Text = _bitrateKbps is { } kbps && recorder.State == RecorderState.Recording
            ? kbps >= 1000 ? $"{kbps / 1000:0.0} Mbit/s" : $"{kbps:0} kbit/s"
            : "—";
    }

    /// <summary>
    /// Time until the recording starts its next file, and how far through the current file it is (0–1).
    /// Null when not recording, not splitting, or no file has started yet.
    /// </summary>
    internal (TimeSpan Remaining, double Progress)? NextFileCountdown()
    {
        if (_recorder == null || _activeFile == null || _recordingOptions?.SegmentLength is not { } segment) return null;

        var now = DateTime.Now;
        var start = _activeFileStart;
        DateTime boundary;
        if (_recordingOptions.AlignToClock)
        {
            // FFmpeg's -segment_atclocktime splits at multiples of the length counted from local midnight
            // (and at midnight itself), so the first file can be shorter.
            var day = start.Date;
            double sinceMidnight = (start - day).TotalSeconds;
            boundary = day.AddSeconds((Math.Floor(sinceMidnight / segment.TotalSeconds) + 1) * segment.TotalSeconds);
            if (boundary > day.AddDays(1)) boundary = day.AddDays(1);
        }
        else
        {
            // Without the clock, FFmpeg splits at whole lengths from the start of its run, so a file that started
            // a little late (waiting for a keyframe) ends a little early.
            boundary = _runStart + TimeSpan.FromTicks(segment.Ticks * (_runFileIndex + 1));
            if (boundary <= start) boundary = start + segment;
        }

        var span = boundary - start;
        double progress = span > TimeSpan.Zero ? Math.Clamp((now - start) / span, 0, 1) : 1;
        return (boundary - now, progress);
    }

    private void ResetCountdownStyle() =>
        CountdownStyle.Apply(NextSplitBadge, [NextSplitValue], 0, ThemeBrush("TextFillColorPrimaryBrush"),
            System.Windows.Media.Brushes.Transparent);

    private static string DescribeLength(TimeSpan t)
    {
        if (t.TotalHours >= 1 && t.TotalSeconds % 3600 == 0) return Plural(t.TotalHours, "hour");
        if (t.TotalMinutes >= 1 && t.TotalSeconds % 60 == 0) return Plural(t.TotalMinutes, "minute");
        return Plural(t.TotalSeconds, "second");

        static string Plural(double n, string unit) => $"{n:0.##} {unit}{(Math.Abs(n - 1) < 0.0001 ? "" : "s")}";
    }

    // ------------------------------------------------------------------ periodic updates

    private void OnUiTick()
    {
        _tick++;
        if (_recorder != null) UpdateRecordingStats();
        WatchRecording();
        if (_tick % 5 == 0) UpdateFreeSpace();
        if (_tick % 1800 == 0 && _settings.PruneEnabled) _ = RunPruneAsync(announce: false); // every 30 minutes
        if (_tick % 60 == 0) _ = RunSpaceCheckAsync(announce: false); // every minute
        if (_tick % 10 == 0) WeatherTick();
        if (ClockFormat.ChangesAtNoon(_settings.Overlay.Timestamp.Parts)) _ = UpdateRecordingTextsAsync(); // (am/pm is written out)

        if (_previewPlaying && _tick % 2 == 0)
        {
            uint width = 0, height = 0;
            try
            {
                if (_player.Size(0, ref width, ref height) && width > 0)
                {
                    PreviewStatusText.Text = $"Live · {width}×{height}";
                    var size = VideoOverlayLayer.DisplaySize(_player);
                    if (!size.IsEmpty)
                    {
                        PreviewOverlay.VideoSize = size;
                        _settings.PictureHeight = (int)height;
                    }
                }
            }
            catch
            {
                // Size isn't available yet.
            }
        }
    }

    private void UpdateFreeSpace()
    {
        try
        {
            var folder = OutputFolderBox.Text.Trim();
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                FreeSpaceValue.Text = "—";
                return;
            }

            var drive = new DriveInfo(root);
            var free = drive.AvailableFreeSpace;
            FreeSpaceValue.Text = $"{Format.Bytes(free)} on {drive.Name.TrimEnd('\\')}";
            FreeSpaceValue.Foreground = free < LowDisk || _diskLow
                ? (Brush)FindResource("RecRedBrush")
                : ThemeBrush("TextFillColorPrimaryBrush");
        }
        catch
        {
            FreeSpaceValue.Text = "—";
        }
    }

    // ------------------------------------------------------------------ option UI

    private void OptionText_Changed(object sender, TextChangedEventArgs e) => UpdateOptionHints();

    private void FormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateOptionHints();

    private void SegmentUnitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateOptionHints();

    private void SplitCheck_Changed(object sender, RoutedEventArgs e) => UpdateOptionHints();

    private void AlignCheck_Changed(object sender, RoutedEventArgs e) => UpdateOptionHints();

    private void UpdateOptionHints()
    {
        if (!_uiReady) return;

        var prefix = RecordingOptions.SanitizePrefix(PrefixBox.Text);
        FileNamePreview.Text = $"Files will be named like {prefix}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.{RecordingOptions.Extension(SelectedFormat)}";

        bool split = SplitCheck.IsChecked == true;
        SegmentPanel.IsEnabled = split;
        AlignCheck.IsEnabled = split;

        if (!split)
        {
            SegmentHint.Text = "Everything is recorded into one file until you press Stop.";
        }
        else if (TryGetSegmentLength(out var length, out var error) && length is { } t)
        {
            double perDay = TimeSpan.FromDays(1).TotalSeconds / t.TotalSeconds;
            var perDayText = perDay >= 1 ? $"About {perDay:0.#} files per day. " : "";
            SegmentHint.Text = perDayText +
                               "Files are split on the next keyframe, so a file may run a second or two over. Nothing is lost between files.";
        }
        else
        {
            SegmentHint.Text = error;
        }
    }

    // ------------------------------------------------------------------ finding people and vehicles

    /// <summary>Results for a recording changed (raised on the UI thread; the viewer listens).</summary>
    internal event Action<string>? DetectionsChanged;

    internal DetectionService Detections => _detections;
    internal DetectionSettings DetectionSettings => _settings.Detection;

    private void LoadDetectionSettingsIntoUi()
    {
        var d = _settings.Detection;
        DetectEnabledCheck.IsChecked = d.Enabled;
        DetectPeopleCheck.IsChecked = d.People;
        DetectVehiclesCheck.IsChecked = d.Vehicles;
        DetectAnimalsCheck.IsChecked = d.Animals;
        DetectSensitivityCombo.SelectedIndex = d.Sensitivity;
        DetectDeviceCombo.SelectedIndex = d.UseGraphicsCard ? 0 : 1;
        _detections.Options = DetectionOptionsNow();
        _detections.UseGraphicsCard = d.UseGraphicsCard;
        UpdateCloseUpUi();
    }

    // ------------------------------------------------------------------ looking closer at part of the picture

    private async void ChooseCloseUp_Click(object sender, RoutedEventArgs e)
    {
        ChooseCloseUpButton.IsEnabled = false;
        CloseUpText.Text = "Getting a picture from the camera…";
        BitmapSource? picture;
        try
        {
            picture = await PictureForCloseUpAsync();
        }
        finally
        {
            ChooseCloseUpButton.IsEnabled = true;
            UpdateCloseUpUi();
        }
        if (picture == null)
        {
            ShowError("There's no picture to choose on yet. Record for a few seconds (or click Connect), then try again.");
            return;
        }

        var dialog = new CloseUpDialog(picture, _settings.Detection.CloseUp) { Owner = DialogOwner };
        if (dialog.ShowDialog() == true && dialog.Area is { } area) SetCloseUp(area);
    }

    private void RemoveCloseUp_Click(object sender, RoutedEventArgs e) => SetCloseUp(null);

    private void SetCloseUp(NormBox? area)
    {
        _settings.Detection.CloseUp = area;
        _settings.Save();
        _detections.Options = DetectionOptionsNow();
        AppendLog(area is { } a
            ? $"Detection: looking closer at part of the picture ({a.W:P0} x {a.H:P0}, {Where(a)}), from the next recording file."
            : "Detection: no longer looking closer at part of the picture.");
        UpdateCloseUpUi();
    }

    private void UpdateCloseUpUi()
    {
        var area = _settings.Detection.CloseUp;
        CloseUpText.Text = area is { } a
            ? $"A box {a.W:P0} wide and {a.H:P0} tall, {Where(a)}."
            : "Nothing extra: the whole picture is looked at the usual way.";
        ChooseCloseUpButton.Content = area != null ? "Change area…" : "Choose area…";
        RemoveCloseUpButton.IsEnabled = area != null;
    }

    /// <summary>"towards the top right", "in the middle" …</summary>
    private static string Where(NormBox a)
    {
        string across = a.CenterX < 0.4f ? "left" : a.CenterX > 0.6f ? "right" : "";
        string down = a.CenterY < 0.4f ? "top" : a.CenterY > 0.6f ? "bottom" : "";
        var where = $"{down} {across}".Trim();
        return where.Length == 0 ? "in the middle" : "towards the " + where;
    }

    /// <summary>
    /// A picture to choose the area on: a frame of the newest recording (exactly what detection looks at), or else a
    /// snapshot of the preview. Null if there's neither.
    /// </summary>
    private async Task<BitmapSource?> PictureForCloseUpAsync()
    {
        if (FfmpegPath is { } ffmpeg)
        {
            foreach (var file in _files.Where(f => File.Exists(f.Path)).Take(4))
            {
                // A file still being recorded: a little before what's been written so far.
                double at = file.IsActive ? Math.Max(0, (DateTime.Now - file.Started).TotalSeconds - 10) : 3;
                foreach (var seconds in new[] { at, 0.0 })
                {
                    try
                    {
                        if (await FrameGrabber.GrabAsync(ffmpeg, file.Path, seconds, CancellationToken.None) is { } grabbed)
                            return grabbed.Picture;
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"Couldn't read a picture from {file.FileName}: {ex.Message}");
                    }
                }
            }
        }

        if (!_previewPlaying) return null;
        var path = Path.Combine(Path.GetTempPath(), $"rtsprecorder-closeup-{Environment.ProcessId}.png");
        bool ok = false;
        await EnqueuePlayer(() => ok = _player.TakeSnapshot(0, path, 0, 0));
        if (!ok || !File.Exists(path)) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { File.Delete(path); } catch { /* temp file */ }
        }
    }

    private void DetectionSetting_Changed(object sender, RoutedEventArgs e) => ApplyDetectionSettings();

    private void DetectionCombo_Changed(object sender, SelectionChangedEventArgs e) => ApplyDetectionSettings();

    private void ApplyDetectionSettings()
    {
        if (!_uiReady) return;
        var d = _settings.Detection;
        bool wasEnabled = d.Enabled;
        d.Enabled = DetectEnabledCheck.IsChecked == true;
        d.People = DetectPeopleCheck.IsChecked == true;
        d.Vehicles = DetectVehiclesCheck.IsChecked == true;
        d.Animals = DetectAnimalsCheck.IsChecked == true;
        d.Sensitivity = Math.Clamp(DetectSensitivityCombo.SelectedIndex, 0, 2);
        d.UseGraphicsCard = DetectDeviceCombo.SelectedIndex != 1;
        _settings.Save();

        _detections.Options = DetectionOptionsNow();
        _detections.UseGraphicsCard = d.UseGraphicsCard;
        if (d.Enabled && !wasEnabled)
        {
            AppendLog("Looking for people and vehicles while recording: on.");
            if (_recordingPath is { } path) FollowForDetection(path); // from the start of the current file
        }
        else if (!d.Enabled && wasEnabled)
        {
            AppendLog("Looking for people and vehicles while recording: off.");
            _detections.StopFollowing();
        }

        UpdateKeepActivityHint();
        UpdateAlertUi();

        // Which kinds are shown changed: refresh the lists and the viewer's timeline.
        RefreshDetectionSummaries();
        foreach (var f in _sessionFiles) DetectionsChanged?.Invoke(f.Path);
        UpdateDetectionStatus();
    }

    private void FollowForDetection(string path)
    {
        _detections.Follow(path, () => string.Equals(_recordingPath, path, StringComparison.OrdinalIgnoreCase));
        OnDetectionsChanged(path); // shows "checking…" on it straight away
        UpdateDetectionStatus();
    }

    private void OnDetectionsChanged(string path)
    {
        var file = _files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        if (file != null) file.DetectionSummary = DetectionSummaryFor(path);
        _webChanges++;
        DetectionsChanged?.Invoke(path);
    }

    private string DetectionSummaryFor(string path)
    {
        var events = _detections.EventsFor(path);
        if (_detections.IsWorkingOn(path))
        {
            var found = events != null ? DetectionStore.Summary(events, _settings.Detection.Shows) : "";
            return found.Length > 0 ? found + " so far" : "checking…";
        }
        if (events == null) return "";
        var summary = DetectionStore.Summary(events, _settings.Detection.Shows);
        if (_detections.IsOutdated(path)) return (summary.Length > 0 ? summary : "nothing found") + " (older check)";
        return summary.Length > 0 ? summary : _detections.IsChecked(path) ? "nothing found" : "";
    }

    /// <summary>Fills in "2 people, 1 vehicle" on the recordings in the list (read in the background).</summary>
    private void RefreshDetectionSummaries()
    {
        var files = _files.ToList();
        _ = Task.Run(() =>
        {
            var summaries = files.Select(f => (File: f, Text: DetectionSummaryFor(f.Path))).ToList();
            Dispatcher.InvokeAsync(() =>
            {
                foreach (var (file, text) in summaries) file.DetectionSummary = text;
            });
        });
    }

    private void UpdateDetectionStatus()
    {
        var d = _settings.Detection;
        string status = _detections.Status;
        if (status.Length == 0)
        {
            status = !d.Enabled ? "Off."
                : _recorder != null ? "Starting…"
                : "On: starts when recording starts.";
        }
        DetectStatusText.Text = status;
        ScanStatusText.Text = _detections.ScanStatus;
        bool scanning = _detections.IsScanning;
        StopScanButton.IsEnabled = scanning;
        ScanOlderButton.IsEnabled = !scanning;
    }

    private void ScanOlder_Click(object sender, RoutedEventArgs e)
    {
        var paths = _files.Where(f => !f.IsActive && File.Exists(f.Path) && !_detections.IsChecked(f.Path))
            .Select(f => f.Path).ToList();
        if (paths.Count == 0)
        {
            ScanStatusText.Text = "All the recordings in the folder have been checked.";
            return;
        }
        AppendLog($"Checking {paths.Count} older recording(s) for people and vehicles.");
        _detections.Scan(paths);
        foreach (var f in _files.Where(f => paths.Contains(f.Path))) f.DetectionSummary = "waiting to be checked";
        UpdateDetectionStatus();
    }

    private void StopScan_Click(object sender, RoutedEventArgs e)
    {
        _detections.CancelScans();
        RefreshDetectionSummaries();
        UpdateDetectionStatus();
    }

    /// <summary>Checks one recording for people and vehicles (Files list menu, and the viewer's list).</summary>
    internal void ScanForDetections(RecordingFile file)
    {
        if (file.IsActive)
        {
            if (!_settings.Detection.Enabled)
                AppendLog("That recording is still being made; turn on detection (Settings, Detection) to check it as it's recorded.");
            return;
        }
        _detections.Forget(file.Path);
        _detections.Scan([file.Path]);
        file.DetectionSummary = "waiting to be checked";
        UpdateDetectionStatus();
    }

    private void ScanFile_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is RecordingFile file) ScanForDetections(file);
    }

    // ------------------------------------------------------------------ overlay (date/time and text)

    private void OnOverlayChanged()
    {
        if (!_uiReady) return;
        _overlaySaveTimer.Stop();
        _overlaySaveTimer.Start();
        PreviewOverlay.ShowText = _settings.Overlay.ShowOnLive;
        UpdateOverlayHint();
        OnWeatherSettingsChanged();
    }

    /// <summary>
    /// The camera picture's height, for the overlay's background: as playing now, or as it was the last time (when
    /// recording starts before the picture is there).
    /// </summary>
    private double PictureHeight() =>
        PreviewOverlay.VideoSize is { IsEmpty: false, Height: > 0 } size ? size.Height
        : _settings.PictureHeight is >= 100 and <= 10000 ? _settings.PictureHeight
        : 1080;

    private void UpdateOverlayHint()
    {
        var overlay = _settings.Overlay;
        string text;
        if (overlay.ShownItems.Count == 0)
        {
            text = "Turn on the date and time or the text above to put them on the video.";
        }
        else if (overlay.BurnIntoRecordings)
        {
            text = "To draw it into recordings, the video is re-encoded while recording instead of copied. " +
                   "That uses more CPU (or the graphics card), and the picture is compressed once more.";
            if (_recorder != null)
            {
                var encoded = _recorder.VideoEncoder is { } enc ? $" (encoded with {FfmpegRecorder.DescribeEncoder(enc)})" : "";
                bool split = _recordingOptions?.SegmentLength != null;
                text += _recorder.DrawsOverlay
                    ? $" The current recording has it{encoded}. Changes show in it within seconds, without interrupting it. " +
                      (split ? "Only a new font starts a new file, which misses a few seconds."
                             : "Only a new font applies the next time you start recording.")
                    : split
                        ? " The current recording started without it. It gets it in a new file about 10 seconds after your last change."
                        : " The current recording started without it; it's added the next time you start recording.";
            }
            else
            {
                text += " While recording, changes show in it within seconds.";
            }
        }
        else
        {
            text = "Recordings are saved without it. It's only shown on the live picture.";
        }
        if (overlay.ShownItems.Count > 0 && !overlay.ShowOnLive) text += " It isn't shown on the live picture.";
        OverlayHint.Text = text;
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose where to save recordings",
            InitialDirectory = Directory.Exists(OutputFolderBox.Text) ? OutputFolderBox.Text : "",
        };
        if (dialog.ShowDialog(DialogOwner) == true)
        {
            OutputFolderBox.Text = dialog.FolderName;
            OnOutputFolderChanged();
        }
    }

    private void OutputFolderBox_LostFocus(object sender, RoutedEventArgs e) => OnOutputFolderChanged();

    private void OnOutputFolderChanged()
    {
        if (string.Equals(_listedFolder, OutputFolderBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)) return;
        LoadExistingFiles();
        UpdateFreeSpace();
        SaveSettingsFromUi();

        if (_settings.PruneEnabled) _ = RunPruneAsync(announce: true);
    }

    private void BrowseFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Find ffmpeg.exe",
            Filter = "ffmpeg.exe|ffmpeg.exe|Programs (*.exe)|*.exe",
        };
        if (dialog.ShowDialog(DialogOwner) == true)
        {
            FfmpegPathBox.Text = dialog.FileName;
            UpdateFfmpegStatus();
            SaveSettingsFromUi();
        }
    }

    private void FfmpegPathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        UpdateFfmpegStatus();
        SaveSettingsFromUi();
    }

    private void UpdateFfmpegStatus()
    {
        var custom = FfmpegPathBox.Text.Trim();
        var found = FfmpegLocator.Find(custom);
        if (found == null)
        {
            FfmpegStatusText.Text = "FFmpeg was not found. Install it with \"winget install Gyan.FFmpeg\", " +
                                    "put ffmpeg.exe next to this app, or choose it above.";
            FfmpegStatusText.Foreground = (Brush)FindResource("RecRedBrush");
        }
        else
        {
            var note = custom.Length > 0 && !string.Equals(Path.GetFullPath(custom), found, StringComparison.OrdinalIgnoreCase)
                ? " (the path above doesn't exist, so it was found automatically)"
                : custom.Length == 0 ? " (found automatically)" : "";
            FfmpegStatusText.Text = $"Using {found}{note}";
            FfmpegStatusText.Foreground = ThemeBrush("TextFillColorSecondaryBrush");
        }
    }

    // ------------------------------------------------------------------ files list

    private void LoadExistingFiles()
    {
        var folder = OutputFolderBox.Text.Trim();
        _listedFolder = folder;
        _files.Clear();

        try
        {
            if (Directory.Exists(folder))
            {
                // Newest first, by the time in the name where there is one (copying a file changes its dates).
                var existing = new DirectoryInfo(folder)
                    .EnumerateFiles()
                    .Where(f => VideoExtensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                    .Select(f => (Info: f, Started: RecordingFile.TimeFromName(f.Name) ?? f.CreationTime))
                    .OrderByDescending(f => f.Started)
                    .Take(500);

                foreach (var (info, started) in existing)
                {
                    var sessionFile = _sessionFiles.FirstOrDefault(f =>
                        string.Equals(f.Path, info.FullName, StringComparison.OrdinalIgnoreCase));
                    if (sessionFile != null)
                    {
                        sessionFile.RefreshSize();
                        _files.Add(sessionFile);
                        continue;
                    }
                    _files.Add(new RecordingFile(info.FullName, started) { Size = info.Length });
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Couldn't list {folder}: {ex.Message}");
        }

        if (_activeFile != null && !_files.Contains(_activeFile)) _files.Insert(0, _activeFile);
        NoFilesText.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshDetectionSummaries();
    }

    private void RefreshFiles_Click(object sender, RoutedEventArgs e) => LoadExistingFiles();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = OutputFolderBox.Text.Trim();
        if (!Directory.Exists(folder))
        {
            ShowError("The recordings folder doesn't exist yet. It is created when you start recording.");
            return;
        }
        OpenWithShell(folder);
    }

    private void FilesList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FilesList.SelectedItem is RecordingFile file) OpenWithShell(file.Path);
    }

    private void PlayFile_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is RecordingFile file) OpenWithShell(file.Path);
    }

    private void ShowFileInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is not RecordingFile file) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", file.Path } });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void OpenWithShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't open \"{path}\":\n{ex.Message}");
        }
    }

    // ------------------------------------------------------------------ viewer

    /// <summary>Raised when the connection, the recording, or the recording's files change.</summary>
    internal event Action? StreamStateChanged;

    internal LibVLC LibVlc => _libVlc;
    internal AppSettings Settings => _settings;
    internal bool IsConnected => _previewWanted;
    internal bool IsRecording => _recorder != null;
    internal bool IsStoppingRecording => _stopping;
    internal RtspTransport Transport => SelectedTransport;
    internal string? CurrentStreamUrl => GetStreamUrl(out _);
    internal IReadOnlyList<RecordingFile> CurrentRecordingFiles => _sessionFiles;

    /// <summary>The recordings in the recordings folder, newest first (the Files tab's list).</summary>
    internal ObservableCollection<RecordingFile> FolderFiles => _files;
    internal string RecordingsFolder => OutputFolderBox.Text.Trim();
    internal string? FfmpegPath => FfmpegLocator.Find(FfmpegPathBox.Text.Trim());
    internal void RefreshFolderFiles() => LoadExistingFiles();
    internal static bool IsVideoFile(string fileName) =>
        VideoExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How far back the viewer's timeline and activity bar reach: null = the current recording (the default).
    /// Kept while the app runs, so it's the same each time the viewer opens.
    /// </summary>
    internal TimeSpan? ActivityRange { get; set; }
    internal string SnapshotFolder => OutputFolderBox.Text.Trim();
    internal string FilePrefix => RecordingOptions.SanitizePrefix(PrefixBox.Text);

    internal void ToggleConnection()
    {
        if (_previewWanted) StopPreview();
        else StartPreview();
    }

    internal void ToggleRecording()
    {
        if (_recorder != null) _ = StopRecordingAsync();
        else StartRecording();
    }

    internal void Log(string message) => AppendLog(message);

    private void RaiseStreamStateChanged()
    {
        _webChanges++;
        StreamStateChanged?.Invoke();
    }

    private void OpenViewer() => OpenViewer(fullscreen: false);

    /// <summary>Opens the viewer, or brings it forward if it's open; <paramref name="fullscreen"/> also makes it full screen.</summary>
    private void OpenViewer(bool fullscreen)
    {
        if (_viewer != null)
        {
            WindowActivation.BringToFront(_viewer);
            if (fullscreen) _viewer.EnterFullscreen();
            return;
        }

        _viewer = new ViewerWindow(this);
        if (fullscreen) _viewer.EnterFullscreen();
        _viewer.Closed += (_, _) =>
        {
            _viewer = null;
            if (_closing) return;
            ApplyPreviewMute();
            if (IsVisible && WindowState != WindowState.Minimized) Activate();
        };
        _viewer.Show();
        WindowActivation.BringToFront(_viewer);
        ApplyPreviewMute();
    }

    /// <summary>The small preview stays silent while the viewer is open, so the sound isn't heard twice.</summary>
    private void ApplyPreviewMute()
    {
        bool muted = MuteToggle.IsChecked == true || _viewer != null;
        EnqueuePlayer(() => _player.Mute = muted);
    }

    private void ViewerButton_Click(object sender, RoutedEventArgs e) => OpenViewer();

    internal KeyGesture? ViewerGesture => _viewerGesture;

    internal KeyGesture? FullscreenViewerGesture => _fullscreenGesture;

    /// <summary>The viewer shortcut: opens the viewer (or brings it forward); closes it if it's in front.</summary>
    internal void OnViewerShortcut()
    {
        if (_viewer != null && WindowActivation.IsInFront(_viewer)) _viewer.Close();
        else OpenViewer();
    }

    /// <summary>
    /// The full-screen viewer shortcut: opens the viewer in full screen (or makes the open one full screen and
    /// brings it forward); closes it if it's already full screen in front.
    /// </summary>
    internal void OnFullscreenViewerShortcut()
    {
        if (_viewer is { IsFullscreen: true } && WindowActivation.IsInFront(_viewer)) _viewer.Close();
        else OpenViewer(fullscreen: true);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (HandleSettingsKey(e))
        {
            e.Handled = true;
            return;
        }
        // Normally the system-wide shortcuts catch these first; this covers the case where another program
        // owns that key combination, so it still works while this window is active.
        if (!HotkeyBox.IsKeyboardFocusWithin && !FullscreenHotkeyBox.IsKeyboardFocusWithin)
        {
            if (Shortcut.Matches(_viewerGesture, e))
            {
                OnViewerShortcut();
                e.Handled = true;
                return;
            }
            if (Shortcut.Matches(_fullscreenGesture, e))
            {
                OnFullscreenViewerShortcut();
                e.Handled = true;
                return;
            }
        }
        base.OnPreviewKeyDown(e);
    }

    // ------------------------------------------------------------------ tray and shortcut

    private void SetUpTrayAndHotkey()
    {
        try
        {
            _hotkey = new GlobalHotkey(this, 0x5254);
            _hotkey.Pressed += OnViewerShortcut;
            _fullscreenHotkey = new GlobalHotkey(this, 0x5255);
            _fullscreenHotkey.Pressed += OnFullscreenViewerShortcut;
        }
        catch (Exception ex)
        {
            AppendLog("System-wide shortcut unavailable: " + ex.Message);
        }
        ApplyHotkeys();

        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))!.Stream;
            var recordingStream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app-recording.ico"))!.Stream;
            _tray = new TrayIcon(stream, recordingStream);
            _tray.OpenRequested += ShowFromTray;
            _tray.ViewerRequested += OpenViewer;
            _tray.ToggleRecordingRequested += ToggleRecording;
            _tray.ExitRequested += ExitFromTray;
            _tray.Visible = TrayWanted;
            UpdateTray();
        }
        catch (Exception ex)
        {
            AppendLog("Tray icon unavailable: " + ex.Message);
        }
    }

    private void UpdateTray() =>
        _tray?.Update(_recorder != null, _viewerGesture != null ? Shortcut.ToText(_viewerGesture) : null);

    private void HideToTray(bool quiet = false)
    {
        SaveSettingsFromUi();
        _tray!.Visible = true;
        _hiddenToTray = true;
        if (quiet) _trayTipShown = true;
        Hide();
        _settingsWindow?.Hide();
        SuspendPreview();
        if (!quiet)
            AppendLog(_recorder != null
                ? "Window closed to the system tray; recording continues."
                : "Window closed to the system tray.");

        if (!_trayTipShown)
        {
            _trayTipShown = true;
            _tray.ShowTip("Ready RTSP Viewer/Recorder is still running",
                (_recorder != null ? "Recording continues in the background. " : "") +
                "Click this icon to open it again, or right-click it to exit.");
        }
    }

    /// <summary>Brings the window back from the tray (also used when the app is started a second time).</summary>
    internal void ShowFromTray()
    {
        if (_hiddenToTray)
        {
            _hiddenToTray = false;
            Show();
            ResumePreview();
            if (_settingsWindow != null) _settingsWindow.Show();
            else RestoreSettingsWindow();
        }
        WindowActivation.BringToFront(this);
    }

    /// <summary>Stops decoding a preview nobody can see; <see cref="ResumePreview"/> reconnects it.</summary>
    private void SuspendPreview()
    {
        if (!_previewWanted || _previewSuspended) return;
        _previewSuspended = true;
        _previewPlaying = false;
        _previewGeneration++;
        EnqueuePlayer(() => _player.Stop());
    }

    /// <summary>Starts a suspended preview again once the window can be seen.</summary>
    private void ResumePreview()
    {
        if (!_previewSuspended || _hiddenToTray || WindowState == WindowState.Minimized) return;
        _previewSuspended = false;
        if (_previewWanted && GetStreamUrl(out _) is { } url) PlayPreview(url);
    }

    /// <summary>The preview's sound can be heard (then it keeps playing while minimized: someone may be listening).</summary>
    private bool PreviewSoundOn => MuteToggle.IsChecked != true && _viewer == null;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
        {
            if (_minimizedPause == null)
            {
                _minimizedPause = new DispatcherTimer { Interval = MinimizedPauseAfter };
                _minimizedPause.Tick += (_, _) =>
                {
                    _minimizedPause.Stop();
                    if (WindowState == WindowState.Minimized && !PreviewSoundOn) SuspendPreview();
                };
            }
            _minimizedPause.Stop();
            _minimizedPause.Start();
        }
        else
        {
            _minimizedPause?.Stop();
            ResumePreview();
        }
    }

    private void ExitFromTray()
    {
        _exitRequested = true;
        ShowFromTray();
        Close();
    }

    // Checked/Unchecked (not Click) so the settings also follow the keyboard and accessibility tools.
    private void CloseToTrayCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.CloseToTray = CloseToTrayCheck.IsChecked == true;
        _settings.Save();
        if (_tray != null) _tray.Visible = TrayWanted;
    }

    private void ClickToPauseCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.ViewerClickToPause = ClickToPauseCheck.IsChecked == true;
        _settings.Save();
    }

    /// <summary>Registers both viewer shortcuts system-wide and shows what each does.</summary>
    private void ApplyHotkeys()
    {
        _viewerGesture = Shortcut.Parse(_settings.ViewerHotkey);
        _fullscreenGesture = Shortcut.Parse(_settings.FullscreenViewerHotkey);
        bool viewerGlobal = _hotkey?.Register(_viewerGesture) == true;
        bool fullscreenGlobal = _fullscreenHotkey?.Register(_fullscreenGesture) == true;
        var viewerText = _viewerGesture != null ? Shortcut.ToText(_viewerGesture) : null;
        var fullscreenText = _fullscreenGesture != null ? Shortcut.ToText(_fullscreenGesture) : null;

        HotkeyBox.Text = viewerText ?? "None";
        FullscreenHotkeyBox.Text = fullscreenText ?? "None";
        var keys = string.Join("; ", new[] { viewerText, fullscreenText != null ? $"{fullscreenText} for full screen" : null }.OfType<string>());
        ViewerButton.ToolTip = "Open the viewer: big live view, rewind through the recording" + (keys.Length > 0 ? $" ({keys})" : "");

        ShowHotkeyStatus(HotkeyStatusText, viewerText, viewerGlobal,
            "No shortcut. Open the viewer with the Viewer button or from the tray menu.",
            $"{viewerText} opens the viewer from anywhere, even while Ready RTSP Viewer/Recorder is minimized or in the tray. " +
            $"While Ready RTSP Viewer/Recorder is running, other programs don't receive {viewerText}" +
            (viewerText == "Ctrl+Shift+V" ? " (many use it to paste as plain text)." : "."));
        ShowHotkeyStatus(FullscreenHotkeyStatusText, fullscreenText, fullscreenGlobal,
            "No shortcut. In the viewer, F11 or F switches to full screen.",
            $"{fullscreenText} opens the viewer in full screen from anywhere; pressed again, it closes the viewer. " +
            $"While Ready RTSP Viewer/Recorder is running, other programs don't receive {fullscreenText}" +
            (fullscreenText == "Ctrl+Shift+F" ? " (some use it to search, e.g. Find in Files)." : "."));
        UpdateTray();
    }

    private void ShowHotkeyStatus(TextBlock status, string? text, bool global, string none, string works)
    {
        status.Foreground = ThemeBrush("TextFillColorSecondaryBrush");
        if (text == null)
        {
            status.Text = none;
        }
        else if (global)
        {
            status.Text = works;
        }
        else
        {
            status.Text = $"Another program is already using {text}, so it only works while Ready RTSP Viewer/Recorder is the active window. " +
                          "Pick a different shortcut to use it from anywhere.";
            status.Foreground = (Brush)FindResource("RecRedBrush");
        }
    }

    /// <summary>The status line under a shortcut box (the viewer's or the full-screen viewer's).</summary>
    private TextBlock StatusFor(object box) => ReferenceEquals(box, FullscreenHotkeyBox) ? FullscreenHotkeyStatusText : HotkeyStatusText;

    private void HotkeyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // So pressing a current shortcut here doesn't open the viewer.
        _hotkey?.Unregister();
        _fullscreenHotkey?.Unregister();
        var status = StatusFor(sender);
        status.Foreground = ThemeBrush("TextFillColorSecondaryBrush");
        status.Text = "Press the new shortcut: Ctrl, Alt or the Windows key plus another key. Backspace removes it.";
    }

    private void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplyHotkeys();

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var box = (TextBox)sender;
        bool fullscreen = ReferenceEquals(box, FullscreenHotkeyBox);
        var status = StatusFor(box);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key == Key.Tab && (mods & ~ModifierKeys.Shift) == ModifierKeys.None) return; // let Tab move on

        e.Handled = true;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.ImeProcessed or Key.DeadCharProcessed) return; // wait for the full combination

        if (mods == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            if (fullscreen) _settings.FullscreenViewerHotkey = "";
            else _settings.ViewerHotkey = "";
            _settings.Save();
            box.Text = "None";
            return;
        }
        if (mods == ModifierKeys.None && key == Key.Escape)
        {
            box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            return;
        }
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == ModifierKeys.None)
        {
            status.Text = "Use Ctrl, Alt or the Windows key together with another key.";
            return;
        }

        try
        {
            var text = Shortcut.ToText(new KeyGesture(key, mods));
            var other = fullscreen ? _settings.ViewerHotkey : _settings.FullscreenViewerHotkey;
            if (string.Equals(text, other, StringComparison.OrdinalIgnoreCase))
            {
                status.Text = $"{text} is already the {(fullscreen ? "viewer" : "full-screen viewer")} shortcut. Pick another one.";
                return;
            }
            if (fullscreen) _settings.FullscreenViewerHotkey = text;
            else _settings.ViewerHotkey = text;
            _settings.Save();
            box.Text = text;
            status.Text = $"Shortcut set to {text}. Click anywhere else to start using it.";
        }
        catch (NotSupportedException)
        {
            status.Text = "That key can't be used in a shortcut.";
        }
    }

    private void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        _settings.ViewerHotkey = Shortcut.DefaultViewer;
        if (_settings.FullscreenViewerHotkey == Shortcut.DefaultViewer) _settings.FullscreenViewerHotkey = "";
        _settings.Save();
        ApplyHotkeys();
    }

    private void ResetFullscreenHotkey_Click(object sender, RoutedEventArgs e)
    {
        _settings.FullscreenViewerHotkey = Shortcut.DefaultFullscreenViewer;
        if (_settings.ViewerHotkey == Shortcut.DefaultFullscreenViewer) _settings.ViewerHotkey = "";
        _settings.Save();
        ApplyHotkeys();
    }

    // ------------------------------------------------------------------ deleting old recordings

    private int? ParsePruneDays() =>
        int.TryParse(PruneDaysBox.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var days) && days is >= 1 and <= 3650
            ? days
            : null;

    private IEnumerable<string> FilesToKeep() => _activeFile != null ? [_activeFile.Path] : [];

    private void SetPruneCheckQuietly(bool value)
    {
        _settingCheckQuietly = true;
        try { PruneCheck.IsChecked = value; }
        finally { _settingCheckQuietly = false; }
    }

    private void PruneCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _settingCheckQuietly) return;
        if (PruneCheck.IsChecked == true)
        {
            if (ParsePruneDays() is not { } days)
            {
                SetPruneCheckQuietly(false);
                ShowError("Enter how many days to keep recordings (1 to 3650) first.");
                return;
            }
            _settings.PruneEnabled = true;
            _settings.PruneDays = days;
            _settings.Save();
            AppendLog($"Automatic deletion turned on: recordings older than {days} days are deleted.");
            _ = RunPruneAsync(announce: true);
        }
        else
        {
            _settings.PruneEnabled = false;
            _settings.Save();
            AppendLog("Automatic deletion of old recordings turned off.");
        }
        UpdatePruneHint();
    }

    private void PruneDaysBox_LostFocus(object sender, RoutedEventArgs e) => ApplyPruneDays();

    private void PruneDaysBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyPruneDays();
    }

    private void ApplyPruneDays()
    {
        if (ParsePruneDays() is not { } days)
        {
            PruneDaysBox.Text = _settings.PruneDays.ToString(CultureInfo.CurrentCulture);
            return;
        }
        if (days == _settings.PruneDays) return;

        _settings.PruneDays = days;
        _settings.Save();
        UpdatePruneHint();
        if (_settings.PruneEnabled)
        {
            AppendLog($"Recordings older than {days} days are now deleted.");
            _ = RunPruneAsync(announce: true);
        }
    }

    private async Task RunPruneAsync(bool announce)
    {
        if (!_settings.PruneEnabled || _pruneRunning) return;
        _pruneRunning = true;
        try
        {
            var folder = OutputFolderBox.Text.Trim();
            int days = _settings.PruneDays;
            var keep = FilesToKeep().ToList();
            var result = await Task.Run(() => RecordingPruner.Delete(RecordingPruner.FindExpired(folder, days, keep)));
            _lastPrune = DateTime.Now;

            if (result.Deleted > 0 || result.Failed > 0)
            {
                AppendLog($"Deleted {result.Deleted} recording(s) older than {days} days, freeing {Format.Bytes(result.BytesFreed)}." +
                          (result.Failed > 0 ? $" {result.Failed} couldn't be deleted (open in another program?) and will be retried." : ""));

                ForgetDeleted(result.DeletedPaths);
            }
            else if (announce)
            {
                AppendLog($"No recordings older than {days} days to delete.");
            }
        }
        catch (Exception ex)
        {
            AppendLog("Couldn't delete old recordings: " + ex.Message);
        }
        finally
        {
            _pruneRunning = false;
            UpdatePruneHint();
        }
    }

    private void UpdatePruneHint()
    {
        if (!_uiReady && PruneHint == null) return;
        var days = ParsePruneDays() ?? _settings.PruneDays;
        PruneHint.Text = PruneCheck.IsChecked == true
            ? $"On: recordings older than {days} days in the folder above are deleted automatically, without asking, when the app starts and every 30 minutes. They are deleted permanently (not to the Recycle Bin)." +
              (_lastPrune is { } last ? $" Last checked at {last:t}." : "")
            : "When on, old recordings are deleted automatically, without asking. Only video files this app recorded (named like camera_2026-01-31_18-00-00.mp4) directly in the folder above are deleted; other files and sub-folders are never touched.";
    }
}
