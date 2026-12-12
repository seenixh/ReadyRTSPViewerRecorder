using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using RtspRecorder.Services;
using RtspRecorder.Services.Remote;

namespace RtspRecorder;

/// <summary>
/// The viewer app's connection window: which recording PC to watch and its web page's password (first run, or the
/// Connection button), plus updates and About, as the viewer app has no settings tab.
/// </summary>
public partial class ConnectWindow : Window
{
    private readonly ViewerUpdates _updates;
    private CancellationTokenSource? _work;   // connecting
    private CancellationTokenSource? _finding;
    private bool _loading = true;

    internal ConnectWindow(RemoteViewerSettings remote, string password, ViewerUpdates updates, string? problem)
    {
        InitializeComponent();
        _updates = updates;
        AddressBox.Text = remote.Address;
        PasswordBox.Password = password;
        RememberCheck.IsChecked = remote.ProtectedPassword != null || remote.Address.Length == 0;
        if (problem != null) ShowError(problem);

        AutoUpdateCheck.IsChecked = updates.Auto;
        AboutVersionText.Text = $"Ready RTSP Viewer, version {Updater.CurrentVersionText}";
        ProjectLink.NavigateUri = new Uri(Updater.ProjectUrl);
        ProjectLinkText.Text = Updater.ProjectUrl.Replace("https://", "");
        LogsText.Text = "Settings and logs: " + AppSettings.SettingsFolder;
        _updates.Changed += UpdateUpdateUi;
        UpdateUpdateUi();
        _loading = false;

        Loaded += (_, _) =>
        {
            if (AddressBox.Text.Length == 0) AddressBox.Focus();
            else PasswordBox.Focus();
        };
        Closed += (_, _) =>
        {
            _updates.Changed -= UpdateUpdateUi;
            _work?.Cancel();
            _finding?.Cancel();
        };
    }

    /// <summary>After Connect: signed in, ready to watch.</summary>
    internal RecorderClient? Client { get; private set; }
    internal string AddressText => AddressBox.Text.Trim();
    internal string Password => PasswordBox.Password;
    internal bool Remember => RememberCheck.IsChecked == true;

    // ------------------------------------------------------------------ connecting

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var uri = RecorderClient.ParseAddress(AddressBox.Text);
        if (uri == null)
        {
            ShowError("Type the recording PC's address, for example 192.168.1.20:8080, or click Find.");
            AddressBox.Focus();
            return;
        }
        if (PasswordBox.Password.Length == 0)
        {
            ShowError("Type the web page's password (set on the recording PC, Settings tab, Web access).");
            PasswordBox.Focus();
            return;
        }

        _work?.Cancel();
        _work = new CancellationTokenSource();
        var ct = _work.Token;
        SetBusy(true, $"Connecting to {uri.Authority}…");
        var client = new RecorderClient(uri);
        var (result, message) = await client.SignInAsync(PasswordBox.Password, ct);
        if (ct.IsCancellationRequested)
        {
            client.Dispose();
            return;
        }
        SetBusy(false, null);
        if (result != SignInResult.Ok)
        {
            client.Dispose();
            ShowError(message ?? "Couldn't connect.");
            if (result == SignInResult.Refused) PasswordBox.Focus();
            return;
        }
        AddressBox.Text = uri.Authority;
        Client = client;
        DialogResult = true;
    }

    private void SetBusy(bool busy, string? text)
    {
        ConnectButton.IsEnabled = !busy;
        AddressBox.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;
        if (text != null) ShowError(text, isError: false);
        else ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string text, bool isError = true)
    {
        ErrorText.Text = text;
        ErrorText.Foreground = isError
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0x11, 0x23))
            : (System.Windows.Media.Brush)FindResource("TextFillColorSecondaryBrush");
        ErrorText.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------------ finding it

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        int port = RecorderClient.ParseAddress(AddressBox.Text)?.Port ?? Services.Web.WebAccessSettings.DefaultPort;
        _finding?.Cancel();
        _finding = new CancellationTokenSource();
        var ct = _finding.Token;
        FindButton.IsEnabled = false;
        FoundList.Visibility = Visibility.Collapsed;
        FindStatusText.Visibility = Visibility.Visible;
        FindStatusText.Text = $"Looking on this network for a web page on port {port}…";
        List<RecorderClient.FoundRecorder> found;
        try
        {
            found = await RecorderClient.FindAsync(port, ct);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            FindStatusText.Text = "Couldn't look: " + ex.Message;
            FindButton.IsEnabled = true;
            return;
        }
        if (ct.IsCancellationRequested) return;
        FindButton.IsEnabled = true;

        if (found.Count == 0)
        {
            FindStatusText.Text = $"None found on port {port}. On the recording PC, check that the web page is on " +
                                  "(Settings tab, Web access) and that its network is set to Private; or type its address.";
            return;
        }
        FindStatusText.Text = found.Count == 1 ? "Found one. Click it to use it:" : $"Found {found.Count}. Click the one to watch:";
        FoundList.Items.Clear();
        foreach (var f in found)
        {
            var label = f.Name != null ? $"{f.Name}  ({f.Address})" : f.Address;
            if (f.Address.StartsWith("127.0.0.1:", StringComparison.Ordinal)) label = $"This PC  ({f.Address})";
            if (!f.HasPassword) label += "  — no password set there yet";
            FoundList.Items.Add(new ListBoxItem { Content = label, Tag = f.Address });
        }
        FoundList.Visibility = Visibility.Visible;
        if (found.Count == 1) FoundList.SelectedIndex = 0;
    }

    private void FoundList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FoundList.SelectedItem is ListBoxItem { Tag: string address })
        {
            AddressBox.Text = address;
            PasswordBox.Focus();
        }
    }

    // ------------------------------------------------------------------ updates and about

    private void UpdateUpdateUi()
    {
        UpdateStatusText.Text = _updates.StatusLine;
        CheckUpdateButton.IsEnabled = _updates.CanCheck;
        InstallUpdateButton.Visibility = _updates.CanInstall || _updates.NewerPage != null ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.Content = _updates.CanInstall ? "Update now" : "Open the download page";
        InstallUpdateButton.IsEnabled = !_updates.Installing;
    }

    private void AutoUpdateCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _updates.Auto = AutoUpdateCheck.IsChecked == true;
    }

    private void CheckUpdate_Click(object sender, RoutedEventArgs e) => _ = _updates.CheckAsync(manual: true);

    private void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updates.CanInstall)
        {
            _ = _updates.InstallAsync(manual: true); // (marks it as installing before this window closes)
            if (IsVisible) DialogResult = false;
        }
        else if (_updates.NewerPage != null)
        {
            OpenInBrowser(_updates.NewerPage);
        }
    }

    private void ProjectLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        OpenInBrowser(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Write("Couldn't open the browser: " + ex.Message); }
    }
}
