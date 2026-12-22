using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Windows.Threading;

namespace RtspRecorder.Services;

/// <summary>What the app (the full app, or the viewer app) does for its updates.</summary>
internal interface IUpdateHost
{
    /// <summary>
    /// Whether an update may go in by itself now (it restarts the app); otherwise what it waits for, such as "the
    /// viewer to be closed". <paramref name="waited"/>: how long the update has been ready.
    /// </summary>
    bool IsQuietMoment(TimeSpan waited, out string? waitingFor);

    /// <summary>What the app is doing, so it carries on after the update.</summary>
    UpdateResume CaptureResume(bool manual);

    /// <summary>Closes the app so the installer can go on (a recording is finished properly first).</summary>
    void CloseForUpdate();

    /// <summary>Says something worth a notification (a tray balloon where there is one); it's logged too.</summary>
    void Notify(string title, string text);

    void Log(string line);

    /// <summary>For tests: exits the app as Exit does.</summary>
    void ExitForTest();

    /// <summary>For tests: draws the Updates card to a picture.</summary>
    void RenderUpdatesCard(string file);
}

/// <summary>
/// Updates, for the full app and the viewer app alike. About once a day (a minute after the app starts, then whenever
/// the last check is a day old) the app asks GitHub for its newest release. A newer version shows on the Updates card,
/// with what's new. With "Install updates by themselves" on, its installer is downloaded in the background and checked,
/// and it goes in with nothing shown at a quiet moment (<see cref="IUpdateHost.IsQuietMoment"/>; the app restarts and
/// carries on with what it was doing, recording included), or as the app exits. Download and install does the same at
/// once, showing the installer's progress. The installer starts the app again afterwards, whether or not the update
/// went in; the app tells by its version (<see cref="UpdateRecord"/>): one that didn't go in is said once, and tried
/// again by itself a day later.
/// </summary>
internal sealed class UpdateManager
{
    private static TimeSpan FirstCheckDelay => Updater.Quick ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(1);
    private static TimeSpan TickInterval => Updater.Quick ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(20);
    private static TimeSpan RetryAfterError => Updater.Quick ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(30);

    private readonly AppSettings _settings;
    private readonly IUpdateHost _host;
    private readonly DispatcherTimer _timer;
    private DateTime _nextCheckUtc;
    private DateTime _readySinceUtc;
    private string? _readySha256;
    private CancellationTokenSource? _download;
    private bool _downloadCanceled;
    private string? _logged;            // the newer version the log has mentioned
    private string? _loggedDownload;    // the version whose download was last logged (a quiet retry isn't)
    private bool _testActionDone;
    private bool _checkNow;             // a check (and download) soon, even if the last one was today

    /// <param name="enabled">False for the viewer started from the full app (--viewer): that app updates the installation.</param>
    public UpdateManager(AppSettings settings, IUpdateHost host, bool enabled = true)
    {
        _settings = settings;
        _host = host;
        Mode = enabled ? Updater.GetMode() : Updater.Mode.Off;
        IsViewerFromFullApp = !enabled;
        _timer = new DispatcherTimer { Interval = TickInterval };
        _timer.Tick += (_, _) => OnTick();
    }

    public AppSettings Settings => _settings;
    public Updater.Mode Mode { get; private set; }
    public bool IsViewerFromFullApp { get; }

    // ------------------------------------------------------------------ what the Updates card shows

    public bool IsChecking { get; private set; }
    public bool IsDownloading { get; private set; }
    /// <summary>Closing for an installer that has started.</summary>
    public bool Installing { get; private set; }
    /// <summary>How far a download is, from 0 to 1.</summary>
    public double Progress { get; private set; }
    /// <summary>The newest release, when it's newer than this version.</summary>
    public ReleaseInfo? Available { get; private set; }
    /// <summary>Its installer, downloaded and checked.</summary>
    public string? ReadyFile { get; private set; }
    /// <summary>What went wrong with the last check, download or install, if anything.</summary>
    public string? Problem { get; private set; }
    /// <summary>What an update that's ready waits for before it goes in by itself.</summary>
    public string? WaitingFor { get; private set; }

    public bool IsSkipped => Available is { } u && UpdateRecord.Skipped(_settings, u.Version);
    public bool CanInstallHere => Mode == Updater.Mode.Silent;

    /// <summary>Something on the card changed.</summary>
    public event Action? Changed;

    private void Raise() => Changed?.Invoke();

    private void Save() => _settings.Save();

    /// <summary>"Last checked today at 3:04 PM."</summary>
    public string LastChecked
    {
        get
        {
            if (IsChecking) return "Checking for updates…";
            if (_settings.LastUpdateCheckUtc is not { } utc) return "Not checked yet.";
            var t = utc.ToLocalTime();
            var day = t.Date == DateTime.Today ? "today" : t.Date == DateTime.Today.AddDays(-1) ? "yesterday" : t.ToString("MMMM d");
            return $"Last checked {day} at {t:t}.";
        }
    }

    /// <summary>Where updating stands, in one line (the web page shows it).</summary>
    public string StatusLine
    {
        get
        {
            if (Mode == Updater.Mode.Off)
                return IsViewerFromFullApp ? "The full app on this PC keeps it up to date." : "Updates are turned off for this copy.";
            if (Installing) return $"Installing version {Available?.VersionText}…";
            if (IsChecking) return "Checking GitHub for a new version…";
            if (Available is { } u)
            {
                if (IsDownloading) return $"Downloading version {u.VersionText}…";
                if (IsSkipped) return $"Version {u.VersionText} is available (skipped).";
                if (Mode == Updater.Mode.NeedsAdmin)
                    return $"Version {u.VersionText} is available. The app is installed for all users, so install it from the release page.";
                if (Mode == Updater.Mode.NotInstalled)
                    return $"Version {u.VersionText} is available. This copy wasn't installed by Setup, so it can't update itself.";
                if (ReadyFile != null && _settings.AutoUpdate)
                    return WaitingFor != null
                        ? $"Version {u.VersionText} is ready and installs by itself; waiting for {WaitingFor}."
                        : $"Version {u.VersionText} is ready and installs by itself shortly.";
                return $"Version {u.VersionText} is available.";
            }
            if (Problem != null) return Problem;
            return _settings.LastUpdateCheckUtc != null
                ? $"Up to date (version {Updater.CurrentVersionText}). {LastChecked}"
                : $"Version {Updater.CurrentVersionText}. {LastChecked}";
        }
    }

    // ------------------------------------------------------------------ start

    /// <summary>
    /// Says how an update started last time went (<paramref name="restarted"/>: the installer started this copy), clears
    /// out what's done with, then checks on a timer. Returns how the update went.
    /// </summary>
    public UpdateRecord.Outcome Start(bool restarted)
    {
        var outcome = UpdateRecord.AfterStart(_settings, Updater.CurrentVersion, restarted, Updater.InstallerRunning,
            DateTime.UtcNow, out var wanted, out bool toldBefore);
        if (outcome != UpdateRecord.Outcome.None) Save();
        if (outcome == UpdateRecord.Outcome.Installed)
        {
            _host.Log($"Updated to version {Updater.CurrentVersionText}.");
        }
        else if (outcome == UpdateRecord.Outcome.NotInstalled && wanted != null)
        {
            var text = $"Version {Releases.Text(wanted)} couldn't be installed. It's tried again tomorrow; the log has more " +
                       $"({UpdateLogs.NameFor(Releases.Text(wanted))}).";
            Problem = text;
            if (toldBefore) _host.Log(text);
            else _host.Notify("Update not installed", text);
        }

        _ = Task.Run(TidyUpAsync);
        _nextCheckUtc = DateTime.UtcNow + FirstCheckDelay;
        if (Mode != Updater.Mode.Off) _timer.Start();
        Raise();
        return outcome;
    }

    // Setup's own logs go in the logs folder masked (it may still be writing its last lines: it has just started this
    // copy), and what's left of installed versions goes.
    private async Task TidyUpAsync()
    {
        for (int i = 0; i < 30 && !UpdateLogs.TidyUp(Updater.DownloadFolder, AppLog.Folder); i++)
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        if (Mode != Updater.Mode.Off) Updater.CleanUp();
    }

    public void Stop()
    {
        _timer.Stop();
        _download?.Cancel();
    }

    private bool CheckIsDue =>
        Updater.Quick || _settings.LastUpdateCheckUtc is not { } last || last > DateTime.UtcNow ||
        DateTime.UtcNow - last >= UpdateRecord.RetryAfter;

    private void OnTick()
    {
        if (Installing || IsChecking || IsDownloading || Mode == Updater.Mode.Off) return;
        var now = DateTime.UtcNow;
        if (now >= _nextCheckUtc && (_checkNow || (_settings.CheckForUpdates && CheckIsDue)))
        {
            _checkNow = false;
            _ = CheckAsync(quiet: true);
            return;
        }
        if (!MayGoInByItself(out _)) return;
        bool quiet = _host.IsQuietMoment(now - _readySinceUtc, out var waitingFor);
        if (WaitingFor != waitingFor)
        {
            WaitingFor = waitingFor;
            Raise();
        }
        if (quiet) _ = InstallAsync("auto");
    }

    /// <summary>An update is downloaded and checked, and may go in by itself.</summary>
    private bool MayGoInByItself(out ReleaseInfo u)
    {
        u = Available!;
        return Available != null && ReadyFile != null && Mode == Updater.Mode.Silent && _settings.AutoUpdate &&
               !UpdateRecord.Skipped(_settings, Available.Version) &&
               !UpdateRecord.RecentlyFailed(_settings, Available.Version, DateTime.UtcNow);
    }

    // ------------------------------------------------------------------ checking

    /// <summary>
    /// Asks GitHub for the newest release. A newer one shows on the card; it's downloaded by itself when it can go in by
    /// itself, and otherwise a notification says it's there (once). <paramref name="quiet"/>: a check of the app's own.
    /// </summary>
    public async Task CheckAsync(bool quiet = false)
    {
        if (IsChecking || IsDownloading || Installing || Mode == Updater.Mode.Off) return;
        IsChecking = true;
        if (!quiet) Problem = null;
        Mode = IsViewerFromFullApp ? Updater.Mode.Off : Updater.GetMode();
        Raise();
        ReleaseInfo? found = null;
        bool ok = false;
        try
        {
            var latest = await Updater.LatestAsync(CancellationToken.None);
            ok = true;
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            Save();
            // (The next check is when the last one is a day old; an hour's rest stops a check of the app's own before that.)
            _nextCheckUtc = DateTime.UtcNow + (Updater.Quick ? TimeSpan.FromSeconds(5) : TimeSpan.FromHours(1));
            found = latest.Version > Updater.CurrentVersion ? latest : null;
            if (found?.VersionText != Available?.VersionText)
            {
                ReadyFile = null;
                WaitingFor = null;
            }
            Available = found;
            if (Problem != null && !Problem.StartsWith("Version ", StringComparison.Ordinal)) Problem = null;
            if (found == null)
            {
                _ = Task.Run(Updater.CleanUp);
                if (!quiet) _host.Log($"Checked for updates: version {Updater.CurrentVersionText} is the latest.");
            }
            else if (_logged != found.VersionText)
            {
                _logged = found.VersionText;
                _host.Log($"Version {found.VersionText} is available (this is {Updater.CurrentVersionText}).");
            }
        }
        catch (Exception ex) when (ex is UpdateException or HttpRequestException or TaskCanceledException or IOException)
        {
            _nextCheckUtc = DateTime.UtcNow + RetryAfterError;
            Problem = "Couldn't check for updates just now. " + (ex is UpdateException ? ex.Message : "GitHub couldn't be reached.");
            if (!quiet) _host.Log(Problem);
        }
        finally
        {
            IsChecking = false;
            Raise();
        }

        if (found != null && !UpdateRecord.Skipped(_settings, found.Version))
        {
            if (_settings.AutoUpdate && Mode == Updater.Mode.Silent)
            {
                // (One that didn't go in waits a day; the app said so already.)
                if (ReadyFile == null && !UpdateRecord.RecentlyFailed(_settings, found.Version, DateTime.UtcNow) &&
                    await DownloadAsync(found, quiet: true) is { } file)
                {
                    ReadyFile = file;
                    _readySinceUtc = DateTime.UtcNow;
                    _host.IsQuietMoment(TimeSpan.Zero, out var waitingFor);
                    WaitingFor = waitingFor;
                    _host.Log($"Version {found.VersionText} is downloaded and checked. It installs by itself when the app isn't in use " +
                              "(while recording: at night), or when you exit it.");
                    Raise();
                }
            }
            else if (_settings.UpdateAnnounced != found.VersionText)
            {
                _settings.UpdateAnnounced = found.VersionText;
                Save();
                _host.Notify($"Version {found.VersionText} is available",
                    "What's new, and Download and install, are in Settings, under Updates.");
            }
        }
        if (ok) RunTestAction();
    }

    /// <summary>Skip this version (or stop skipping it).</summary>
    public void Skip(bool skip)
    {
        if (Available is not { } u) return;
        _settings.SkipVersion = skip ? u.VersionText : null;
        Save();
        _host.Log(skip ? $"Version {u.VersionText} is skipped." : $"Version {u.VersionText} isn't skipped any more.");
        Raise();
    }

    /// <summary>"Check for updates automatically" or "Install updates by themselves" changed.</summary>
    public void SwitchesChanged(bool check, bool install)
    {
        bool turnedOn = (check && !_settings.CheckForUpdates) || (install && !_settings.AutoUpdate);
        _settings.CheckForUpdates = check;
        _settings.AutoUpdate = install;
        Save();
        _host.Log($"Updates: check automatically {(check ? "on" : "off")}, install by themselves {(install ? "on" : "off")}.");
        // Turned on: a check happens shortly (and one that's out already is downloaded).
        if (turnedOn)
        {
            _checkNow = true;
            _nextCheckUtc = DateTime.UtcNow;
        }
        Raise();
    }

    // ------------------------------------------------------------------ downloading

    private async Task<string?> DownloadAsync(ReleaseInfo u, bool quiet)
    {
        if (IsDownloading) return null;
        IsDownloading = true;
        _downloadCanceled = false;
        Progress = 0;
        if (!quiet) Problem = null;
        _download = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var progress = new Progress<double>(p =>
        {
            Progress = p;
            Raise();
        });
        Raise();
        try
        {
            if (!quiet || _loggedDownload != u.VersionText) _host.Log($"Downloading version {u.VersionText}…");
            _loggedDownload = u.VersionText;
            _readySha256 = await Updater.ExpectedSha256Async(u, _download.Token);
            var file = await Updater.DownloadAsync(u, _readySha256, progress, _download.Token);
            Progress = 1;
            return file;
        }
        catch (Exception ex)
        {
            bool canceled = _downloadCanceled;
            if (canceled)
            {
                _host.Log("The download was canceled.");
            }
            else
            {
                var problem = ex is UpdateException ? ex.Message
                    : ex is OperationCanceledException ? "The download took too long. Try again."
                    : "The download didn't work. Check the internet connection and try again.";
                _host.Log($"Downloading version {u.VersionText} didn't work: {problem}");
                if (!quiet) Problem = problem;
                _nextCheckUtc = DateTime.UtcNow + RetryAfterError;
                if (quiet) _checkNow = true; // tried again after a while
            }
            return null;
        }
        finally
        {
            IsDownloading = false;
            _download?.Dispose();
            _download = null;
            Raise();
        }
    }

    public void CancelDownload()
    {
        _downloadCanceled = true;
        _download?.Cancel();
    }

    // ------------------------------------------------------------------ installing

    /// <summary>
    /// Download and install: downloads the new version (showing how far it is) and installs it at once, showing the
    /// installer's progress; the app comes back in front, on the Updates card. A copy that can't update itself opens
    /// the release page instead.
    /// </summary>
    public async Task DownloadAndInstallAsync()
    {
        if (Available is not { } u || Installing || IsDownloading || IsChecking) return;
        if (!CanInstallHere)
        {
            OpenInBrowser(u.PageUrl);
            return;
        }
        Problem = null;
        if (ReadyFile == null)
        {
            ReadyFile = await DownloadAsync(u, quiet: false);
            if (ReadyFile == null) return;
            _readySinceUtc = DateTime.UtcNow;
        }
        await InstallAsync("click");
    }

    /// <summary>
    /// Starts the installer of the update that's ready, and closes the app for it: <paramref name="mode"/> "auto"
    /// (nothing shown; the app comes back as it was, without the focus) or "click" (the installer's progress shown; the
    /// app comes back in front, on the Updates card).
    /// </summary>
    private async Task InstallAsync(string mode)
    {
        if (Available is not { } u || ReadyFile is not { } file || Installing) return;
        if (mode == "click" && Updater.OtherSetupRunning())
        {
            Problem = "Another Setup of the app is open. Finish or close it, then try again.";
            _host.Log("The update wasn't started: another Setup of the app is open.");
            Raise();
            return;
        }
        Installing = true;
        Raise();
        try
        {
            await Task.Run(() => Updater.Verify(file, u.Installer?.Size ?? 0, _readySha256 ?? ""));
        }
        catch (Exception ex)
        {
            Installing = false;
            ReadyFile = null;
            Problem = ex is UpdateException ? ex.Message : "The downloaded installer couldn't be checked. Try again.";
            _host.Log("The update couldn't be used: " + Problem);
            _nextCheckUtc = DateTime.UtcNow + RetryAfterError;
            _checkNow = true;
            Raise();
            return;
        }
        if (mode == "auto" && (!MayGoInByItself(out _) || !_host.IsQuietMoment(DateTime.UtcNow - _readySinceUtc, out _)))
        {
            Installing = false;
            Raise();
            return;
        }

        var resume = _host.CaptureResume(manual: mode == "click");
        resume.From = Updater.CurrentVersionText;
        resume.To = u.VersionText;
        try
        {
            resume.Save();
        }
        catch (Exception ex)
        {
            _host.Log("What the app is doing couldn't be saved for after the update: " + ex.Message);
        }
        if (!StartInstaller(u, file, mode))
        {
            UpdateResume.Discard();
            Installing = false;
            if (mode == "auto") UpdateRecord.Failed(_settings, u.Version, DateTime.UtcNow);
            Save();
            Raise();
            return;
        }
        _host.Log($"Installing version {u.VersionText}. The app closes and starts again in a moment" +
                  (resume.Recording ? "; recording carries on." : "."));
        _host.CloseForUpdate();
    }

    /// <summary>
    /// As the app exits: an update that's ready and may go in by itself goes in now, with nothing shown, and the app
    /// isn't started again (not while Windows is shutting down, and not while other copies of the app run).
    /// </summary>
    public void InstallAtExit()
    {
        _timer.Stop();
        if (Installing || !MayGoInByItself(out var u) || ReadyFile is not { } file || Updater.OtherCopiesRunning()) return;
        if (Updater.OtherSetupRunning())
        {
            _host.Log($"Version {u.VersionText} isn't installed now, as another Setup of the app is open.");
            return;
        }
        try
        {
            Updater.Verify(file, u.Installer?.Size ?? 0, _readySha256 ?? "");
        }
        catch (Exception ex)
        {
            _host.Log("The update couldn't be used: " + ex.Message);
            return;
        }
        UpdateResume.Discard();
        if (StartInstaller(u, file, "exit")) _host.Log($"Installing version {u.VersionText} as the app exits.");
    }

    /// <summary>
    /// Runs the installer: /UPDATE=mode makes it wait for this copy (/UPDATEPID) to close, and start it again afterwards
    /// unless it's "exit" (see installer\RtspRecorder.iss). FFmpeg isn't offered again.
    /// </summary>
    private bool StartInstaller(ReleaseInfo u, string file, string mode)
    {
        try
        {
            // Setup's log has the user's folder in it: it's written among the temporary files, and goes in the logs folder
            // masked when the app starts next (TidyUpAsync)
            Directory.CreateDirectory(Updater.DownloadFolder);
            var log = Path.Combine(Updater.DownloadFolder, UpdateLogs.NameFor(u.VersionText));
            var args = new StringBuilder(mode == "click" ? "/SILENT" : "/VERYSILENT");
            args.Append(" /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /SP- /MERGETASKS=\"!ffmpeg\"");
            args.Append($" /LOG=\"{log}\" /UPDATE={mode} /UPDATEPID={Environment.ProcessId} /UPDATEAPP=\"{Environment.ProcessPath}\"");
            UpdateRecord.Starting(_settings, u.Version);
            Save();
            using var setup = Process.Start(new ProcessStartInfo(file, args.ToString())
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(file)!,
            }) ?? throw new UpdateException("The installer didn't start.");
            _settings.UpdateInstallerPid = setup.Id;
            Save();
            return true;
        }
        catch (Exception ex)
        {
            _settings.UpdateInstalling = null;
            _settings.UpdateInstallerPid = 0;
            Save();
            Problem = "The installer couldn't be started" + (ex is UpdateException ? "." : ": " + ex.Message);
            _host.Log(Problem);
            return false;
        }
    }

    public void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { _host.Log("Couldn't open the browser: " + ex.Message); }
    }

    // ------------------------------------------------------------------ tests

    private void RunTestAction()
    {
        if (_testActionDone || Updater.TestAction is not { } action) return;
        if (action == "install" && Available != null)
        {
            _testActionDone = true;
            _ = DownloadAndInstallAsync();
        }
        else if (action == "exit" && ReadyFile != null)
        {
            _testActionDone = true;
            _host.Log("Test: exiting with an update waiting.");
            _host.ExitForTest();
        }
        else if (action.StartsWith("render:", StringComparison.Ordinal))
        {
            _testActionDone = true;
            _host.RenderUpdatesCard(action["render:".Length..]);
        }
    }
}
