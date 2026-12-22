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
internal sealed class ViewerApp : IUpdateHost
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
    private bool _sessionEnding;

    public ViewerApp(Application app)
    {
        _app = app;
        _settings = AppSettings.Load();
        // The recording PC's overlay settings aren't known here (its recordings have them drawn in).
        _settings.Overlay.ShowOnLive = false;
        _password = _settings.Remote.Password;
        _libVlc = new LibVLC("--no-video-title-show", "--no-snapshot-preview");
        // (Started with --viewer on a PC with the full app: that app keeps the installation up to date.)
        Updates = new UpdateManager(_settings, this, enabled: IsViewerInstall);
    }

    internal UpdateManager Updates { get; }

    /// <param name="restarted">Started again by an update's installer (--after-update).</param>
    public void Start(UpdateResume? resume, bool restarted)
    {
        LogPrivacy.AddPrivateHost(_settings.Remote.Address); // (the recording PC's name, wherever it comes up)
        AppLog.DeleteOldLogs(TimeSpan.FromDays(30));
        AppLog.Write(LogReport.StartLine, LogKind.Info);
        if (AppSettings.LoadTrouble is { } trouble) AppLog.Write(trouble.Text, trouble.Kind);
        var outcome = Updates.Start(restarted);
        // Restarted by an update that a version before 1.10.0 started (it didn't note the version it was installing)
        if (outcome == UpdateRecord.Outcome.None && resume != null && Releases.ParseVersion(resume.To) is { } target)
            AppLog.Write(Updater.CurrentVersion >= target
                ? $"Updated from version {resume.From} to {Updater.CurrentVersionText}."
                : $"The update to version {resume.To} didn't install; still version {Updater.CurrentVersionText}.");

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
        var front = WindowActivation.Foreground();
        viewer.Show();
        if (activate) WindowActivation.BringToFront(viewer);
        else WindowActivation.KeepFocusElsewhere(viewer, front, TimeSpan.FromSeconds(10)); // back after an update, behind what you're using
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
            LogPrivacy.AddPrivateHost(window.AddressText);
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
        // An update that's ready goes in as the app exits (not while Windows shuts down)
        if (_sessionEnding || Updates.Installing) Updates.Stop();
        else Updates.InstallAtExit();
        _connect?.Close();
        _viewer?.Close();
        _recorder?.Dispose();
        _settings.Save();
        _app.Shutdown();
    }

    /// <summary>Windows is shutting down or logging off.</summary>
    internal void SessionEnding() => _sessionEnding = true;

    // ------------------------------------------------------------------ updates (see Services\UpdateManager.cs)

    private static TimeSpan IdleBeforeInstall => Updater.Quick ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(10);

    /// <summary>
    /// A new version installs when the viewer isn't in use: the PC idle for 10 minutes (or the viewer minimized), no
    /// recording being played (after 7 days, also then) and no message open. The app comes back as it was (full screen
    /// included).
    /// </summary>
    bool IUpdateHost.IsQuietMoment(TimeSpan waited, out string? waitingFor)
    {
        waitingFor = null;
        if (_exiting) waitingFor = "the app to close";
        else if (_connect != null) waitingFor = "the Connection window to be closed";
        else if (UserActivity.AnyWindowBlocked()) waitingFor = "a message to be closed";
        else if (waited < TimeSpan.FromDays(7) && _viewer?.IsWatchingRecording == true)
            waitingFor = "the viewer to go back to the live picture";
        else if (Updater.OtherCopiesRunning()) waitingFor = "the other copies of the app to close";
        else if (Updater.OtherSetupRunning()) waitingFor = "the Setup that's open to finish";
        else if (_viewer?.WindowState != WindowState.Minimized && UserActivity.IdleTime() < IdleBeforeInstall)
            waitingFor = "the PC not to be in use for 10 minutes";
        return waitingFor == null;
    }

    UpdateResume IUpdateHost.CaptureResume(bool manual) => new()
    {
        Window = _viewer?.WindowState == WindowState.Minimized ? "minimized" : "normal",
        Viewer = _viewer == null ? "none" : _viewer.IsFullscreen ? "fullscreen" : "window",
        Manual = manual,
    };

    void IUpdateHost.CloseForUpdate()
    {
        // The installer waits for the app to close. Should anything keep it running, it ends anyway after 30 seconds.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Environment.Exit(0);
        });
        Exit();
    }

    void IUpdateHost.Notify(string title, string text) => AppLog.Write($"{title}: {text}");

    void IUpdateHost.Log(string line) => AppLog.Write(line);

    void IUpdateHost.ExitForTest() => Exit();

    void IUpdateHost.RenderUpdatesCard(string file) => AppLog.Write("Test: the viewer app has no Settings tab to draw.");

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
