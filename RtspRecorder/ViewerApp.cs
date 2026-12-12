using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using RtspRecorder.Services;
using RtspRecorder.Services.Remote;

namespace RtspRecorder;

/// <summary>
/// Ready RTSP Viewer: the app as installed by Setup's "Viewer only" choice (a viewer-only marker file next to the
/// app). Just the viewer, watching the camera and recordings of a PC that runs the full app, through that PC's web
/// page. Nothing is recorded here. Its settings and logs are in a Viewer subfolder of the full app's.
/// </summary>
internal sealed class ViewerApp
{
    /// <summary>Put in the app's folder by Setup for a viewer-only installation.</summary>
    public const string MarkerFile = "viewer-only";

    public static bool IsViewerInstall => File.Exists(Path.Combine(AppContext.BaseDirectory, MarkerFile));

    private readonly Application _app;
    private readonly AppSettings _settings;
    private readonly LibVLC _libVlc;
    private RemoteRecorder? _recorder;
    private ViewerWindow? _viewer;
    private ConnectWindow? _connect;
    private string _password;
    private bool _exiting;

    public ViewerApp(Application app)
    {
        _app = app;
        _settings = AppSettings.Load();
        // The recording PC's overlay settings aren't known here (its recordings have them drawn in).
        _settings.Overlay.ShowOnLive = false;
        _password = _settings.Remote.Password;
        _libVlc = new LibVLC("--no-video-title-show", "--no-snapshot-preview");
        Updates = new ViewerUpdates(this, _settings);
    }

    internal ViewerUpdates Updates { get; }

    public void Start(UpdateResume? resume)
    {
        AppLog.Write($"Ready RTSP Viewer {Updater.CurrentVersionText} started.");
        if (resume != null) Updates.AfterUpdate(resume);
        Updates.Start();

        var uri = RecorderClient.ParseAddress(_settings.Remote.Address);
        if (uri != null && _password.Length > 0)
        {
            Watch(new RecorderClient(uri), signedIn: false, fullscreen: resume?.Viewer == "fullscreen",
                activate: resume?.Manual ?? true, minimized: resume?.Window == "minimized");
        }
        else
        {
            ShowConnection();
        }
    }

    // ------------------------------------------------------------------ the viewer

    private void Watch(RecorderClient client, bool signedIn, bool fullscreen, bool activate, bool minimized)
    {
        var old = _viewer;
        var oldRecorder = _recorder;

        var recorder = new RemoteRecorder(_settings, client, _libVlc, _password, signedIn);
        recorder.ConnectionRequested += ShowConnection;
        var viewer = new ViewerWindow(recorder);
        _recorder = recorder;
        _viewer = viewer;
        viewer.Closing += (_, _) =>
        {
            if (_viewer == viewer) SaveBounds(viewer);
        };
        viewer.Closed += (_, _) =>
        {
            if (_viewer == viewer && !_exiting) Exit();
        };

        if (old != null)
        {
            // Another recording PC (or password): the new viewer takes the old one's place.
            fullscreen |= old.IsFullscreen;
            var bounds = old.WindowState == WindowState.Normal ? new Rect(old.Left, old.Top, old.Width, old.Height) : old.RestoreBounds;
            Place(viewer, bounds, old.WindowState == WindowState.Maximized);
            old.Close();
        }
        else
        {
            RestoreBounds(viewer);
        }
        oldRecorder?.Dispose();

        if (fullscreen) viewer.EnterFullscreen();
        viewer.ShowActivated = activate;
        if (minimized) viewer.WindowState = WindowState.Minimized;
        viewer.Show();
        if (activate) WindowActivation.BringToFront(viewer);
        recorder.Start();
    }

    /// <summary>The Connection window: first run, the Connection button, or when the password stopped working.</summary>
    private void ShowConnection()
    {
        if (_connect != null)
        {
            _connect.Activate();
            return;
        }
        var problem = _recorder is { SignInNeeded: true } r ? r.Problem : null;
        var window = new ConnectWindow(_settings.Remote, _password, Updates, problem);
        if (_viewer is { IsVisible: true })
        {
            window.Owner = _viewer;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        _connect = window;
        bool ok;
        try
        {
            ok = window.ShowDialog() == true;
        }
        finally
        {
            _connect = null;
        }

        if (ok && window.Client != null)
        {
            _settings.Remote.Address = window.AddressText;
            _password = window.Password;
            _settings.Remote.Password = window.Remember ? window.Password : "";
            _settings.Save();
            AppLog.Write($"Watching {window.AddressText}.");
            Watch(window.Client, signedIn: true, fullscreen: false, activate: true, minimized: false);
        }
        else if (_viewer == null && !Updates.Installing)
        {
            Exit(); // closed on the first run: nothing to watch
        }
    }

    /// <summary>Starting the app again brings it forward.</summary>
    public void BringToFront()
    {
        if (_connect != null) _connect.Activate();
        else if (_viewer != null)
        {
            if (_viewer.WindowState == WindowState.Minimized) _viewer.WindowState = WindowState.Normal;
            WindowActivation.BringToFront(_viewer);
        }
    }

    public void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        Updates.Stop();
        _connect?.Close();
        _viewer?.Close();
        _recorder?.Dispose();
        _settings.Save();
        _app.Shutdown();
    }

    // For the updater: what the viewer is doing.
    internal string ViewerState => _viewer == null ? "none" : _viewer.IsFullscreen ? "fullscreen" : "window";
    internal bool ViewerMinimized => _viewer?.WindowState == WindowState.Minimized;
    internal bool WatchingRecording => _viewer?.IsWatchingRecording == true;

    // ------------------------------------------------------------------ where the window was

    private void SaveBounds(Window window)
    {
        if (window is ViewerWindow { IsFullscreen: true }) return; // its normal place isn't known while full screen
        var r = window.WindowState == WindowState.Normal ? new Rect(window.Left, window.Top, window.Width, window.Height) : window.RestoreBounds;
        if (r.IsEmpty || r.Width < 100 || r.Height < 100) return;
        _settings.Remote.Window = string.Join(",", new[] { r.Left, r.Top, r.Width, r.Height }.Select(v => Math.Round(v).ToString(CultureInfo.InvariantCulture)))
                                  + (window.WindowState == WindowState.Maximized ? ",max" : "");
    }

    private void RestoreBounds(Window window)
    {
        var parts = (_settings.Remote.Window ?? "").Split(',');
        if (parts.Length < 4) return;
        var v = new double[4];
        for (int i = 0; i < 4; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i])) return;
        Place(window, new Rect(v[0], v[1], v[2], v[3]), parts.Length > 4 && parts[4] == "max");
    }

    private static void Place(Window window, Rect r, bool maximized)
    {
        if (r.IsEmpty || r.Width < 100 || r.Height < 100) return;
        // Only where it can be seen (a screen may have gone since).
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.IntersectsWith(new Rect(r.Left + 40, r.Top + 10, Math.Max(1, r.Width - 80), 40))) return;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = r.Left;
        window.Top = r.Top;
        window.Width = Math.Max(window.MinWidth, r.Width);
        window.Height = Math.Max(window.MinHeight, r.Height);
        if (maximized) window.WindowState = WindowState.Maximized;
    }
}

/// <summary>
/// The viewer app's automatic updates (same releases, checks and Setup as the full app; see MainWindow.Update.cs).
/// A new version installs when the viewer isn't in use: the PC idle for 10 minutes (or the viewer minimized), no
/// recording being played and no message open. The app comes back as it was (full screen included).
/// </summary>
internal sealed class ViewerUpdates
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan IdleBeforeInstall = TimeSpan.FromMinutes(10);

    private readonly ViewerApp _app;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(20) };
    private Updater.Mode _mode = Updater.Mode.NotInstalled;
    private DateTime _nextCheckUtc;
    private DateTime? _lastCheckUtc;
    private bool _checking;
    private Updater.Release? _newer;
    private string? _installer;
    private DateTime _readySinceUtc;
    private string? _error;
    private string? _waitingFor;
    private string? _announced;

    public ViewerUpdates(ViewerApp app, AppSettings settings)
    {
        _app = app;
        _settings = settings;
        _timer.Tick += (_, _) => OnTick();
    }

    public event Action? Changed;
    public bool Installing { get; private set; }
    public bool CanCheck => !_checking && !Installing && _mode != Updater.Mode.Off;
    public bool CanInstall => _installer != null && _mode == Updater.Mode.Silent && !Installing;
    public string? NewerPage => _newer?.PageUrl;

    public bool Auto
    {
        get => _settings.AutoUpdate;
        set
        {
            if (_settings.AutoUpdate == value) return;
            _settings.AutoUpdate = value;
            _settings.Save();
            AppLog.Write(value ? "Automatic updates turned on." : "Automatic updates turned off.");
            if (value && _lastCheckUtc == null) _nextCheckUtc = DateTime.UtcNow;
            Changed?.Invoke();
        }
    }

    public void Start()
    {
        // Started with --viewer on a PC with the full app: that app keeps the installation up to date.
        _mode = ViewerApp.IsViewerInstall ? Updater.GetMode() : Updater.Mode.Off;
        _nextCheckUtc = DateTime.UtcNow + FirstCheckDelay;
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    public void AfterUpdate(UpdateResume resume)
    {
        if (Version.TryParse(resume.To, out var target) && Updater.CurrentVersion >= target)
        {
            AppLog.Write($"Updated from version {resume.From} to {Updater.CurrentVersionText}.");
            _settings.UpdateFailedVersion = null;
            _settings.UpdateFailedUtc = null;
        }
        else
        {
            AppLog.Write($"The update to version {resume.To} didn't install (details in logs\\update-{resume.To}.txt); " +
                         $"still version {Updater.CurrentVersionText}. It's tried again tomorrow.");
            _settings.UpdateFailedVersion = resume.To;
            _settings.UpdateFailedUtc = DateTime.UtcNow;
        }
        _settings.Save();
    }

    private void OnTick()
    {
        if (Installing || _checking || _mode == Updater.Mode.Off) return;
        if (_settings.AutoUpdate && DateTime.UtcNow >= _nextCheckUtc)
        {
            _ = CheckAsync(manual: false);
            return;
        }
        if (_installer == null) return;
        bool quiet = IsQuietMoment(out var waitingFor);
        if (_waitingFor != waitingFor)
        {
            _waitingFor = waitingFor;
            Changed?.Invoke();
        }
        if (quiet && _settings.AutoUpdate) _ = InstallAsync(manual: false);
    }

    public async Task CheckAsync(bool manual)
    {
        if (_checking || Installing) return;
        _checking = true;
        _error = null;
        if (ViewerApp.IsViewerInstall) _mode = Updater.GetMode();
        Changed?.Invoke();
        try
        {
            if (_mode == Updater.Mode.Off) return;
            var release = await Updater.FindNewerAsync(CancellationToken.None);
            _lastCheckUtc = DateTime.UtcNow;
            _nextCheckUtc = _lastCheckUtc.Value + CheckInterval;
            _newer = release;
            if (release == null)
            {
                _installer = null;
                _ = Task.Run(() => Updater.DeleteDownloads());
                if (manual) AppLog.Write($"Checked for updates: version {Updater.CurrentVersionText} is the latest.");
                return;
            }

            var version = release.Version.ToString(3);
            if (_mode != Updater.Mode.Silent)
            {
                if (_announced != version)
                {
                    _announced = version;
                    AppLog.Write($"Version {version} is available: {release.PageUrl}");
                }
                return;
            }
            if (_installer != null && Path.GetFileName(_installer) == release.AssetName) return;
            if (_announced != version)
            {
                _announced = version;
                AppLog.Write($"Version {version} is available; downloading it.");
            }
            _installer = null;
            Changed?.Invoke();
            _installer = await Updater.DownloadAsync(release, CancellationToken.None);
            _readySinceUtc = DateTime.UtcNow;
            IsQuietMoment(out _waitingFor);
            AppLog.Write($"Version {version} is downloaded and checked.");
        }
        catch (Exception ex)
        {
            _error = ex is HttpRequestException or TaskCanceledException ? "GitHub couldn't be reached" : ex.Message.TrimEnd('.');
            _nextCheckUtc = DateTime.UtcNow + RetryAfterError;
            if (manual || _newer != null) AppLog.Write("Update: " + _error + ".");
        }
        finally
        {
            _checking = false;
            Changed?.Invoke();
        }
    }

    private bool IsQuietMoment(out string? waitingFor)
    {
        waitingFor = null;
        var waited = DateTime.UtcNow - _readySinceUtc;
        if (_newer != null && _settings.UpdateFailedVersion == _newer.Version.ToString(3) &&
            DateTime.UtcNow - _settings.UpdateFailedUtc < TimeSpan.FromDays(1))
            waitingFor = "tomorrow, as the last try didn't install";
        else if (UserActivity.AnyWindowBlocked())
            waitingFor = "a window to be closed";
        else if (waited < TimeSpan.FromDays(7) && _app.WatchingRecording)
            waitingFor = "the viewer to go back to the live picture";
        else if (!_app.ViewerMinimized && UserActivity.IdleTime() < IdleBeforeInstall)
            waitingFor = "the PC not to be in use for 10 minutes";
        return waitingFor == null;
    }

    public async Task InstallAsync(bool manual)
    {
        var release = _newer;
        if (release == null || _installer == null || Installing) return;
        Installing = true;
        Changed?.Invoke();
        string installer;
        try
        {
            installer = await Updater.DownloadAsync(release, CancellationToken.None); // checks it again
        }
        catch (Exception ex)
        {
            AppLog.Write("The update couldn't be used: " + ex.Message.TrimEnd('.') + ".");
            _installer = null;
            Installing = false;
            _nextCheckUtc = DateTime.UtcNow + RetryAfterError;
            Changed?.Invoke();
            return;
        }
        if (!manual && !IsQuietMoment(out _))
        {
            Installing = false;
            Changed?.Invoke();
            return;
        }

        var version = release.Version.ToString(3);
        var resume = new UpdateResume
        {
            From = Updater.CurrentVersionText,
            To = version,
            Window = _app.ViewerMinimized ? "minimized" : "normal",
            Viewer = _app.ViewerState,
            Manual = manual,
        };
        try
        {
            resume.Save();
            Directory.CreateDirectory(AppLog.Folder);
            var log = Path.Combine(AppLog.Folder, $"update-{version}.txt");
            Process.Start(new ProcessStartInfo(installer)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installer)!,
                Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MERGETASKS=\"!ffmpeg\" /LOG=\"{log}\" " +
                            $"/UPDATEAPP=\"{Environment.ProcessPath}\"",
            });
        }
        catch (Exception ex)
        {
            UpdateResume.Discard();
            AppLog.Write("The update couldn't be started: " + ex.Message);
            Installing = false;
            _settings.UpdateFailedVersion = version;
            _settings.UpdateFailedUtc = DateTime.UtcNow;
            _settings.Save();
            Changed?.Invoke();
            return;
        }

        AppLog.Write($"Installing version {version}. The app closes and starts again in a moment.");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Environment.Exit(0);
        });
        _app.Exit();
    }

    public string StatusLine
    {
        get
        {
            if (_mode == Updater.Mode.Off)
                return ViewerApp.IsViewerInstall ? "Updates are turned off for this copy." : "The full app on this PC keeps it up to date.";
            if (Installing) return $"Installing version {_newer?.Version.ToString(3)}…";
            var newer = _newer?.Version.ToString(3);
            if (_checking) return newer != null ? $"Downloading version {newer}…" : "Checking GitHub for a new version…";
            if (newer != null)
            {
                if (_mode == Updater.Mode.NeedsAdmin)
                    return $"Version {newer} is available. The app is installed for all users, so install it from the download page.";
                if (_mode == Updater.Mode.NotInstalled)
                    return $"Version {newer} is available. This copy wasn't installed by Setup, so it can't update itself.";
                if (_installer == null)
                    return $"Version {newer} is available; it couldn't be downloaded yet" + (_error != null ? $" ({_error})." : ".");
                if (!_settings.AutoUpdate) return $"Version {newer} is ready. Click Update now to install it.";
                return _waitingFor != null
                    ? $"Version {newer} is ready and installs on its own; waiting for {_waitingFor}."
                    : $"Version {newer} is ready and installs on its own shortly.";
            }
            if (_error != null) return $"Couldn't check for a new version ({_error}). It's tried again later.";
            if (_lastCheckUtc is { } at) return $"Up to date (version {Updater.CurrentVersionText}), checked at {at.ToLocalTime():t}.";
            return _settings.AutoUpdate
                ? "Checks for a new version a minute after the app starts, then every 6 hours."
                : "Automatic updates are off. Click Check now to look for a new version.";
        }
    }
}
