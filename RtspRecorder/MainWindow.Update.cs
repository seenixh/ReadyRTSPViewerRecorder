using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Navigation;
using System.Windows.Threading;
using RtspRecorder.Services;

namespace RtspRecorder;

// Keeping the app up to date from its GitHub releases, without asking (Settings tab → Updates). A new version is
// downloaded and checked in the background, then installed by its own Setup (no windows) at a quiet moment: the
// app closes, Setup installs and starts it again, and it carries on with what it was doing (UpdateResume).
public partial class MainWindow
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan IdleBeforeInstall = TimeSpan.FromMinutes(10);

    private readonly UpdateResume? _resume;   // what the app was doing before an update restarted it
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private DispatcherTimer? _updateTimer;
    private Updater.Mode _updateMode = Updater.Mode.NotInstalled;
    private DateTime? _nextUpdateCheckUtc;
    private DateTime? _lastUpdateCheckUtc;
    private bool _updateChecking;             // checking GitHub or downloading
    private Updater.Release? _newerRelease;   // found on GitHub
    private string? _updateInstaller;         // its installer, downloaded and checked
    private DateTime _updateReadySinceUtc;
    private string? _updateError;
    private string? _updateWaitingFor;
    private string? _announcedUpdate;         // logged once per version
    private bool _installingUpdate;           // closing to install

    // ------------------------------------------------------------------ start

    private void StartUpdater()
    {
        _updateMode = Updater.GetMode();
        _nextUpdateCheckUtc = _startedUtc + FirstCheckDelay;
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _updateTimer.Tick += (_, _) => OnUpdateTick();
        _updateTimer.Start();
        UpdateUpdateUi();
    }

    /// <summary>After an update restarted the app: says how it went and carries on recording, previewing, etc.</summary>
    private void ResumeAfterUpdate(UpdateResume resume)
    {
        if (Version.TryParse(resume.To, out var target) && Updater.CurrentVersion >= target)
        {
            AppendLog($"Updated from version {resume.From} to {Updater.CurrentVersionText}.");
            _settings.UpdateFailedVersion = null;
            _settings.UpdateFailedUtc = null;
        }
        else
        {
            AppendLog($"The update to version {resume.To} didn't install (details in logs\\update-{resume.To}.txt); " +
                      $"still version {Updater.CurrentVersionText}. It's tried again tomorrow.");
            _settings.UpdateFailedVersion = resume.To;
            _settings.UpdateFailedUtc = DateTime.UtcNow;
        }
        _settings.Save();

        if (resume.Preview) StartPreview();
        if (resume.Recording)
        {
            if (GetStreamUrl(out _) != null) StartRecording();
        }
        if (resume.Viewer is "window" or "fullscreen") OpenViewer(resume.Viewer == "fullscreen");

        if (resume.Window == "tray" && _tray != null)
        {
            HideToTray(quiet: true);
            WindowState = WindowState.Normal; // for when it's opened from the tray
        }
    }

    // ------------------------------------------------------------------ checking and downloading

    private void OnUpdateTick()
    {
        if (_closing || _installingUpdate || _updateChecking || _updateMode == Updater.Mode.Off) return;
        var now = DateTime.UtcNow;
        if (_settings.AutoUpdate && now >= _nextUpdateCheckUtc)
        {
            _ = CheckForUpdateAsync(manual: false);
            return;
        }

        if (_updateInstaller == null) return;
        bool quiet = IsQuietMomentToUpdate(out var waitingFor);
        if (_updateWaitingFor != waitingFor)
        {
            _updateWaitingFor = waitingFor;
            UpdateUpdateUi();
        }
        if (quiet && _settings.AutoUpdate) _ = InstallUpdateAsync(manual: false);
    }

    private async Task CheckForUpdateAsync(bool manual)
    {
        if (_updateChecking || _installingUpdate) return;
        _updateChecking = true;
        _updateError = null;
        _updateMode = Updater.GetMode();
        UpdateUpdateUi();
        try
        {
            if (_updateMode == Updater.Mode.Off) return;
            var release = await Updater.FindNewerAsync(CancellationToken.None);
            _lastUpdateCheckUtc = DateTime.UtcNow;
            _nextUpdateCheckUtc = _lastUpdateCheckUtc + CheckInterval;
            _newerRelease = release;
            if (release == null)
            {
                _updateInstaller = null;
                _ = Task.Run(() => Updater.DeleteDownloads());
                if (manual) AppendLog($"Checked for updates: version {Updater.CurrentVersionText} is the latest.");
                return;
            }

            var version = release.Version.ToString(3);
            if (_updateMode != Updater.Mode.Silent)
            {
                if (_announcedUpdate != version)
                {
                    _announcedUpdate = version;
                    AppendLog(_updateMode == Updater.Mode.NeedsAdmin
                        ? $"Version {version} is available. The app is installed for all users, so it can't update itself: get it from {release.PageUrl}"
                        : $"Version {version} is available: {release.PageUrl}");
                }
                return;
            }

            if (_updateInstaller != null && Path.GetFileName(_updateInstaller) == release.AssetName) return;
            if (_announcedUpdate != version)
            {
                _announcedUpdate = version;
                AppendLog($"Version {version} is available; downloading it.");
            }
            _updateInstaller = null;
            UpdateUpdateUi();
            _updateInstaller = await Updater.DownloadAsync(release, CancellationToken.None);
            _updateReadySinceUtc = DateTime.UtcNow;
            IsQuietMomentToUpdate(out _updateWaitingFor);
            AppendLog(_settings.AutoUpdate
                ? $"Version {version} is downloaded and checked. It installs on its own when the app isn't in use (while recording: at night); recording carries on afterwards."
                : $"Version {version} is downloaded and checked. Click Update now on the Settings tab to install it.");
        }
        catch (Exception ex)
        {
            _updateError = ex is HttpRequestException or TaskCanceledException
                ? "GitHub couldn't be reached"
                : ex.Message.TrimEnd('.');
            _nextUpdateCheckUtc = DateTime.UtcNow + RetryAfterError;
            if (manual || _newerRelease != null) AppendLog("Update: " + _updateError + ".");
        }
        finally
        {
            _updateChecking = false;
            UpdateUpdateUi();
        }
    }

    // ------------------------------------------------------------------ when to install

    /// <summary>
    /// Installing restarts the app, so it waits until nobody is using it: no viewer, web page or message open, no
    /// check of recordings running, the PC not used for 10 minutes (unless the window is in the tray or minimized)
    /// and, while recording, the night (2 to 5 AM). After 3 days the night rule is dropped, after 7 the viewer, web
    /// page and checks, so an update can't wait for ever.
    /// </summary>
    private bool IsQuietMomentToUpdate(out string? waitingFor)
    {
        var waited = DateTime.UtcNow - _updateReadySinceUtc;
        if (_newerRelease != null && _settings.UpdateFailedVersion == _newerRelease.Version.ToString(3) &&
            DateTime.UtcNow - _settings.UpdateFailedUtc < TimeSpan.FromDays(1))
            return Waiting("tomorrow, as the last try didn't install", out waitingFor);
        if (AnyWindowBlocked()) return Waiting("a message to be closed", out waitingFor);
        if (_stopping || _pruneRunning || _webStarting) return Waiting("the app to finish what it's doing", out waitingFor);

        if (waited < TimeSpan.FromDays(7))
        {
            if (_viewer != null) return Waiting("the viewer to be closed", out waitingFor);
            if (_webServer?.InUse == true) return Waiting("nobody to be watching on the web page", out waitingFor);
            if (_detections.IsScanning) return Waiting("the check of recordings to finish", out waitingFor);
        }

        var idle = UserIdleTime();
        if (_recorder != null)
        {
            if (idle < IdleBeforeInstall) return Waiting("the PC not to be in use for 10 minutes", out waitingFor);
            int hour = DateTime.Now.Hour;
            if ((hour < 2 || hour >= 5) && waited < TimeSpan.FromDays(3))
                return Waiting("the night (2 to 5 AM), as it's recording", out waitingFor);
        }
        else if (!_hiddenToTray && WindowState != WindowState.Minimized && idle < IdleBeforeInstall)
        {
            return Waiting("the PC not to be in use for 10 minutes", out waitingFor);
        }

        waitingFor = null;
        return true;
    }

    private static bool Waiting(string reason, out string? waitingFor)
    {
        waitingFor = reason;
        return false;
    }

    /// <summary>A message box or dialog is open (it disables the window it belongs to).</summary>
    private static bool AnyWindowBlocked()
    {
        foreach (Window window in Application.Current.Windows)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && window.IsVisible && !IsWindowEnabled(hwnd)) return true;
        }
        return false;
    }

    private static TimeSpan UserIdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }

    // ------------------------------------------------------------------ installing

    private async Task InstallUpdateAsync(bool manual)
    {
        var release = _newerRelease;
        if (release == null || _updateInstaller == null || _installingUpdate || _closing) return;
        _installingUpdate = true;
        UpdateUpdateUi();
        string installer;
        try
        {
            installer = await Updater.DownloadAsync(release, CancellationToken.None); // checks it again
        }
        catch (Exception ex)
        {
            AppendLog("The update couldn't be used: " + ex.Message.TrimEnd('.') + ".");
            _updateInstaller = null;
            _installingUpdate = false;
            _nextUpdateCheckUtc = DateTime.UtcNow + RetryAfterError;
            UpdateUpdateUi();
            return;
        }
        if (_closing || (!manual && !IsQuietMomentToUpdate(out _)))
        {
            _installingUpdate = false;
            UpdateUpdateUi();
            return;
        }

        var version = release.Version.ToString(3);
        var resume = new UpdateResume
        {
            From = Updater.CurrentVersionText,
            To = version,
            Recording = _recorder != null,
            Preview = _previewWanted,
            Window = _hiddenToTray ? "tray" : WindowState == WindowState.Minimized ? "minimized" : "normal",
            Viewer = _viewer == null ? "none" : _viewer.IsFullscreen ? "fullscreen" : "window",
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
            AppendLog("The update couldn't be started: " + ex.Message);
            _installingUpdate = false;
            _settings.UpdateFailedVersion = version;
            _settings.UpdateFailedUtc = DateTime.UtcNow;
            _settings.Save();
            UpdateUpdateUi();
            return;
        }

        AppendLog($"Installing version {version}. The app closes and starts again in a moment" +
                  (resume.Recording ? "; recording carries on." : "."));
        // Setup waits for the app to close. Should anything keep it running, it ends anyway after 30 seconds.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Environment.Exit(0);
        });
        _exitRequested = true;
        if (_recorder != null) await StopRecordingAsync(); // finish the current file properly
        _closeAfterStop = true;
        Close();
    }

    // ------------------------------------------------------------------ Settings tab

    private void LoadUpdateSettingsIntoUi()
    {
        _settingCheckQuietly = true;
        try { AutoUpdateCheck.IsChecked = _settings.AutoUpdate; }
        finally { _settingCheckQuietly = false; }
        AboutVersionText.Text = $"Ready RTSP Viewer/Recorder, version {Updater.CurrentVersionText}";
        ProjectLink.NavigateUri = new Uri(Updater.ProjectUrl);
        ProjectLinkText.Text = Updater.ProjectUrl.Replace("https://", "");
    }

    private void AutoUpdateCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _settingCheckQuietly) return;
        _settings.AutoUpdate = AutoUpdateCheck.IsChecked == true;
        _settings.Save();
        AppendLog(_settings.AutoUpdate ? "Automatic updates turned on." : "Automatic updates turned off.");
        if (_settings.AutoUpdate && _lastUpdateCheckUtc == null) _nextUpdateCheckUtc = DateTime.UtcNow;
        UpdateUpdateUi();
    }

    private void CheckUpdate_Click(object sender, RoutedEventArgs e) => _ = CheckForUpdateAsync(manual: true);

    private void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInstaller != null && _updateMode == Updater.Mode.Silent) _ = InstallUpdateAsync(manual: true);
        else if (_newerRelease != null) OpenInBrowser(_newerRelease.PageUrl);
    }

    private void ProjectLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        OpenInBrowser(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AppendLog("Couldn't open the browser: " + ex.Message); }
    }

    private void UpdateUpdateUi()
    {
        if (UpdateStatusText == null) return;
        UpdateStatusText.Text = UpdateStatusLine;
        CheckUpdateButton.IsEnabled = !_updateChecking && !_installingUpdate && _updateMode != Updater.Mode.Off;
        bool canInstall = _updateInstaller != null && _updateMode == Updater.Mode.Silent;
        InstallUpdateButton.Visibility = canInstall || _newerRelease != null ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.Content = canInstall ? "Update now" : "Open the download page";
        InstallUpdateButton.IsEnabled = !_installingUpdate && (canInstall || (_newerRelease != null && !_updateChecking));
    }

    /// <summary>Where updating stands, for the Settings tab and the web page.</summary>
    private string UpdateStatusLine
    {
        get
        {
            if (_updateMode == Updater.Mode.Off) return "Updates are turned off for this copy.";
            if (_installingUpdate) return $"Installing version {_newerRelease?.Version.ToString(3)}…";
            var newer = _newerRelease?.Version.ToString(3);
            if (_updateChecking) return newer != null ? $"Downloading version {newer}…" : "Checking GitHub for a new version…";
            if (newer != null)
            {
                if (_updateMode == Updater.Mode.NeedsAdmin)
                    return $"Version {newer} is available. The app is installed for all users, so install it from the download page.";
                if (_updateMode == Updater.Mode.NotInstalled)
                    return $"Version {newer} is available. This copy wasn't installed by Setup, so it can't update itself.";
                if (_updateInstaller == null)
                    return $"Version {newer} is available; it couldn't be downloaded yet" + (_updateError != null ? $" ({_updateError})." : ".");
                if (!_settings.AutoUpdate) return $"Version {newer} is ready. Click Update now to install it.";
                return _updateWaitingFor != null
                    ? $"Version {newer} is ready and installs on its own; waiting for {_updateWaitingFor}."
                    : $"Version {newer} is ready and installs on its own shortly.";
            }
            if (_updateError != null) return $"Couldn't check for a new version ({_updateError}). It's tried again later.";
            if (_lastUpdateCheckUtc is { } checkedAt)
                return $"Up to date (version {Updater.CurrentVersionText}), checked at {checkedAt.ToLocalTime():t}.";
            return _settings.AutoUpdate
                ? "Checks for a new version a minute after the app starts, then every 6 hours."
                : "Automatic updates are off. Click Check now to look for a new version.";
        }
    }

    // ------------------------------------------------------------------ Windows

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
}
