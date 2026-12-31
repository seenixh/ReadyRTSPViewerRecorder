using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using RtspRecorder.Services;

namespace RtspRecorder;

public partial class App : Application
{
    // One running copy per settings folder. Starting the app again (e.g. while it sits in the tray) brings the
    // existing window back instead of starting a second recorder. Copies with their own settings folder
    // (RTSPRECORDER_SETTINGS_DIR) can still run side by side.
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showRequest;

    /// <summary>
    /// Held while any copy of the app runs, so the installer and uninstaller can tell (Inno Setup's AppMutex)
    /// and ask you to close it first. Must match AppMutex in installer\RtspRecorder.iss.
    /// </summary>
    private static Mutex? _runningMutex;
    public static string RunningMutexName { get; } =
        Environment.GetEnvironmentVariable("RTSPRECORDER_APP_MUTEX") is { Length: > 0 } testName // tests only
            ? testName
            : "RtspRecorder_AppRunning";

    /// <summary>Held by the app's Setup and uninstaller while one is open (see OnlySetup in installer\RtspRecorder.iss).</summary>
    public static string SetupMutexName { get; } = RunningMutexName.Replace("AppRunning", "SetupRunning");

    /// <summary>The viewer app (viewer-only installation), or null for the full app.</summary>
    internal static ViewerApp? Viewer { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ClearButtons.Register();
        // Checks of the update logic (nothing else is started): --update-selftest result.txt
        if (e.Args.Length == 2 && e.Args[0] == "--update-selftest")
        {
            Shutdown(UpdateSelfTest.Run(e.Args[1]));
            return;
        }
        // Viewer only: chosen in Setup (a marker file next to the app); --viewer is for trying it out. Its own
        // settings, logs and running copy (before anything reads the settings folder).
        bool viewerMode = ViewerApp.IsViewerInstall ||
                          e.Args.Any(a => a.Equals("--viewer", StringComparison.OrdinalIgnoreCase));
        if (viewerMode) AppSettings.UseViewerFolder();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        // Crashes and errors nothing else caught go in the log, with their details (see Save logs…)
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error($"Crash{(args.IsTerminating ? " (the app closes)" : "")}: {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Error in a background task", args.Exception);
            args.SetObserved();
        };
        // Opened while an update that ran as the app exited is still installing: wait for it to finish first (before
        // the installer can see this copy running).
        Updater.WaitForInstaller();
        _runningMutex = new Mutex(false, RunningMutexName);
        // Started again by an update's installer (whether or not the update went in)
        bool restartedByUpdate = e.Args.Any(a => a.Equals("--after-update", StringComparison.OrdinalIgnoreCase));

        var instanceKey = "RtspRecorder_" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(AppSettings.SettingsFolder.ToUpperInvariant())))[..16];
        _instanceMutex = new Mutex(true, instanceKey + "_Instance", out bool firstInstance);
        if (!firstInstance)
        {
            try
            {
                using var showRequest = EventWaitHandle.OpenExisting(instanceKey + "_Show");
                showRequest.Set();
            }
            catch
            {
                // The other copy is still starting up or shutting down.
            }
            Shutdown();
            return;
        }

        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, instanceKey + "_Show");
        var listener = new Thread(() =>
        {
            while (_showRequest.WaitOne())
                Dispatcher.BeginInvoke(() =>
                {
                    if (Viewer != null) Viewer.BringToFront();
                    else (MainWindow as MainWindow)?.ShowFromTray();
                });
        })
        {
            IsBackground = true,
            Name = "Second instance listener",
        };
        listener.Start();

        try
        {
            LibVLCSharp.Shared.Core.Initialize();
        }
        catch (Exception ex)
        {
            MessageBox.Show("The video player (LibVLC) could not be loaded:\n\n" + ex.Message,
                "Ready RTSP Viewer/Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        if (viewerMode)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Viewer = new ViewerApp(this);
            Viewer.Start(UpdateResume.Take(), restartedByUpdate);
            return;
        }

        bool autoStart = e.Args.Any(a =>
            a.Equals("--autostart", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/autostart", StringComparison.OrdinalIgnoreCase));

        // Started again after installing an update: carry on as before, without taking the focus from what
        // you're doing (unless you clicked Download and install), just behind the window you're using.
        var resume = UpdateResume.Take();
        var window = new MainWindow(autoStart, resume, restartedByUpdate);
        MainWindow = window;
        if (resume != null)
        {
            window.ShowActivated = resume.Manual;
            if (resume.Window is "minimized" or "tray") window.WindowState = WindowState.Minimized;
        }
        var front = WindowActivation.Foreground();
        window.Show();
        if (resume is { Manual: false }) WindowActivation.KeepFocusElsewhere(window, front, TimeSpan.FromSeconds(10));
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Windows is logging off or shutting down: finish the current file cleanly (and leave updates for next time).
        (MainWindow as MainWindow)?.StopRecordingForShutdown();
        Viewer?.SessionEnding();
        base.OnSessionEnding(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Unhandled error", e.Exception);
        MessageBox.Show("Something went wrong:\n\n" + e.Exception.Message,
            Viewer != null ? "Ready RTSP Viewer" : "Ready RTSP Viewer/Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
