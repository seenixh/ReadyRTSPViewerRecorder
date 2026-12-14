using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using RtspRecorder.Services;

namespace RtspRecorder;

/// <summary>The Updates card: on the Settings tab of the full app, and in the viewer app's Connection window.</summary>
public partial class UpdatesCard : UserControl
{
    private UpdateManager? _updates;
    private bool _viewer;
    private bool _loading;

    public UpdatesCard()
    {
        InitializeComponent();
        ProjectLinkText.Text = Updater.ProjectUrl.Replace("https://", "");
        Loaded += (_, _) =>
        {
            if (_updates == null) return;
            _updates.Changed -= Refresh;
            _updates.Changed += Refresh;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            if (_updates != null) _updates.Changed -= Refresh;
        };
    }

    /// <param name="viewer">The viewer app (Ready RTSP Viewer), not the full app.</param>
    internal void Attach(UpdateManager updates, bool viewer)
    {
        _updates = updates;
        _viewer = viewer;
        string name = viewer ? "Ready RTSP Viewer" : "Ready RTSP Viewer/Recorder";
        IntroText.Text = $"New versions of {name} are published on GitHub. The app can look for them and install one for you. " +
                         (viewer ? "Your settings are kept." : "Your settings and recordings are kept.");
        CheckSendsText.Text = "Only a request to GitHub for the newest release, like opening the releases page in a browser. " +
                              (viewer ? "Nothing about you, this PC or the recording PC." : "Nothing about you, this PC, your camera or your recordings.");
        InstallAutoHint.Text = viewer
            ? "A new version is downloaded, checked and put in with nothing shown when the viewer isn't in use: no recording being " +
              "played and no message open, and the PC left alone for 10 minutes (or the viewer minimized). It also goes in when " +
              "you exit the app. The viewer comes back as it was, full screen included, without taking the focus. Off: you're " +
              "told when there's a new version, and nothing is downloaded until you choose to. A skipped version is never installed."
            : "A new version is downloaded, checked and put in with nothing shown when the app isn't in use: no viewer, web page " +
              "or message open, and the PC left alone for 10 minutes (or the window minimized or in the notification area). " +
              "While recording, it waits for the night (2 to 5 AM), and recording carries on afterwards. It also goes in when you " +
              "exit the app. The app comes back as it was, without taking the focus. Off: you're told when there's a new version " +
              "(on the Log tab, and in a notification while the app is in the notification area), and nothing is downloaded until " +
              "you choose to. A skipped version is never installed.";
        _updates.Changed -= Refresh;
        _updates.Changed += Refresh;
        Refresh();
    }

    private void Refresh()
    {
        if (_updates is not { } u) return;
        var settings = u.Settings;
        bool off = u.Mode == Updater.Mode.Off;
        VersionText.Text = $"Version {Updater.CurrentVersionText}";
        StatusText.Text = off ? u.StatusLine : u.LastChecked;
        CheckButton.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
        CheckButton.IsEnabled = !u.IsChecking && !u.IsDownloading && !u.Installing;
        SwitchesPanel.Visibility = off ? Visibility.Collapsed : Visibility.Visible;

        ProblemText.Text = u.Problem ?? "";
        ProblemText.Visibility = u.Problem != null ? Visibility.Visible : Visibility.Collapsed;

        _loading = true;
        try
        {
            CheckAutoBox.IsChecked = settings.CheckForUpdates;
            InstallAutoBox.IsChecked = settings.AutoUpdate;
        }
        finally
        {
            _loading = false;
        }

        if (u.Available is not { } release || off)
        {
            NewVersionPanel.Visibility = Visibility.Collapsed;
            return;
        }
        NewVersionPanel.Visibility = Visibility.Visible;
        NewTitleText.Text = $"Version {release.VersionText} is available" + (u.IsSkipped ? " (skipped)" : "");
        var notes = Releases.NotesToPlainText(release.Notes);
        notes = notes.Length > 0 ? notes : "No notes were published with this version.";
        if (NotesBox.Text != notes) NotesBox.Text = notes;

        DownloadProgress.Visibility = u.IsDownloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Value = u.Progress;
        InstallButton.Content = u.Installing ? "Installing…"
            : u.IsDownloading ? "Cancel"
            : u.CanInstallHere ? "Download and install"
            : "Get it from GitHub";
        InstallButton.IsEnabled = !u.Installing && !u.IsChecking;
        SkipButton.Content = u.IsSkipped ? "Don't skip it" : "Skip this version";
        SkipButton.IsEnabled = !u.Installing;

        string app = _viewer ? "the viewer" : "the app";
        HowText.Text = u.Mode switch
        {
            Updater.Mode.NeedsAdmin => "This copy is installed for all users, so it can't update itself: Get it from GitHub opens the " +
                                       "release page, with the installer.",
            Updater.Mode.NotInstalled => "This copy wasn't installed by Setup, so it can't update itself: Get it from GitHub opens the " +
                                         "release page, with the installer.",
            _ => (u.ReadyFile != null && settings.AutoUpdate && !u.IsSkipped
                     ? $"It's downloaded and checked, and installs by itself when {app} isn't in use" +
                       (u.WaitingFor != null ? $" (waiting for {u.WaitingFor})" : "") + ", or when you exit it. "
                     : "") +
                 $"Download and install gets the new installer from GitHub, checks it and runs it (it shows its progress); then {app} " +
                 (_viewer ? "opens again as it was." : "opens again on this card, carrying on with what it was doing, recording included.") +
                 (_viewer ? " Your settings are kept." : " Your settings and recordings are kept."),
        };
    }

    private void Check_Click(object sender, RoutedEventArgs e) => _ = _updates?.CheckAsync();

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_updates is not { } u) return;
        if (u.IsDownloading) u.CancelDownload();
        else _ = u.DownloadAndInstallAsync();
    }

    private void ReleasePage_Click(object sender, RoutedEventArgs e)
    {
        if (_updates?.Available is { } release) _updates.OpenInBrowser(release.PageUrl);
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (_updates is { } u) u.Skip(!u.IsSkipped);
    }

    private void Switch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _updates == null) return;
        _updates.SwitchesChanged(CheckAutoBox.IsChecked == true, InstallAutoBox.IsChecked == true);
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        var url = sender == ReleasesLink ? Updater.ReleasesUrl : sender == IssuesLink ? Updater.IssuesUrl : Updater.ProjectUrl;
        _updates?.OpenInBrowser(url);
        if (_updates == null)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* no browser */ }
        }
        if (sender is Hyperlink) e.Handled = true;
    }
}
