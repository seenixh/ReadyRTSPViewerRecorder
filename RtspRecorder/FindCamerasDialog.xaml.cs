using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RtspRecorder.Services;
using RtspRecorder.Services.Onvif;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace RtspRecorder;

/// <summary>
/// Finds the cameras on the network (ONVIF), signs in to the one chosen and lists its streams, so nobody has to know
/// a camera's stream address. A username and password go only to the camera they're typed for.
/// </summary>
public partial class FindCamerasDialog : Window
{
    private static readonly TimeSpan LookFor = TimeSpan.FromSeconds(6);

    /// <summary>What was chosen: where it's watched, and where it's moved.</summary>
    internal sealed record Choice(string Url, string User, string Password, Uri Service, bool CanMove);

    internal sealed record CameraRow(FoundCamera Camera)
    {
        public string Title => Camera.Name;
        public string Details => Camera.Model.Length > 0 ? $"{Camera.Model}  ·  {Camera.Host}" : Camera.Host;
        public string Spoken => $"{Title}, {Details}";
    }

    internal sealed record StreamRow(OnvifStream Stream)
    {
        public string Title => Stream.Name;
        public string Details => Stream.Details;
        public string Spoken => $"{Title}, {Details}";
    }

    private readonly ObservableCollection<CameraRow> _cameras = [];
    private readonly (string Host, string User, string Password)? _current;
    private readonly Action<string> _log;
    private readonly string? _testTarget = Updater.TestEnv(OnvifDiscovery.TestVariable);
    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource? _reading;
    private (string User, string Password) _signedInWith;
    private bool _searching;

    internal FindCamerasDialog(string? currentUrl, Action<string> log)
    {
        InitializeComponent();
        _current = RtspUrl.Parts(currentUrl);
        _log = log;
        CameraList.ItemsSource = _cameras;
        Loaded += (_, _) => Search();
        Closed += (_, _) =>
        {
            _closed.Cancel();
            _reading?.Cancel();
        };
    }

    internal Choice? Chosen { get; private set; }

    // ------------------------------------------------------------------ the cameras

    private async void Search()
    {
        if (_searching) return;
        _searching = true;
        AgainButton.IsEnabled = false;
        NoCamerasText.Visibility = Visibility.Collapsed;
        SearchText.Text = "Looking…";
        try
        {
            await OnvifDiscovery.FindAsync(LookFor, camera => Dispatcher.InvokeAsync(() => Add(camera)), _testTarget, _closed.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _searching = false;
        }
        if (_closed.IsCancellationRequested) return;
        await System.Windows.Threading.Dispatcher.Yield(); // (the last answers are in the list)
        AgainButton.IsEnabled = true;
        ShowFound();
        NoCamerasText.Visibility = _cameras.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _log($"Find cameras: {SearchText.Text}");
    }

    private void ShowFound() => SearchText.Text = _cameras.Count switch
    {
        0 => "None found.",
        1 => "1 found.",
        _ => $"{_cameras.Count} found.",
    };

    private CameraRow Add(FoundCamera camera)
    {
        var row = _cameras.FirstOrDefault(c => c.Camera.Host == camera.Host);
        if (row != null) return row;
        row = new CameraRow(camera);
        int at = 0;
        while (at < _cameras.Count && string.Compare(_cameras[at].Title, row.Title, StringComparison.CurrentCultureIgnoreCase) <= 0) at++;
        _cameras.Insert(at, row);
        NoCamerasText.Visibility = Visibility.Collapsed;
        if (_searching) SearchText.Text = $"Looking… {_cameras.Count} found so far.";
        return row;
    }

    private void Again_Click(object sender, RoutedEventArgs e) => Search();

    private void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Add_Click(sender, e);
    }

    /// <summary>A camera that didn't answer everyone's question (some networks don't pass it on) may answer when asked itself.</summary>
    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!AddButton.IsEnabled || AddressBox.Text.Trim() is not { Length: > 0 } typed) return;
        // An address alone, with a port, or any address of the camera's (its web page, its stream)
        if (!Uri.TryCreate(typed.Contains("://", StringComparison.Ordinal) ? typed : "http://" + typed, UriKind.Absolute, out var address) || address.Host.Length == 0)
        {
            SearchText.Text = "That isn't an address. Type one like 192.168.1.20.";
            return;
        }
        LogPrivacy.AddPrivateHost(address.Host, LogPrivacy.CameraMark);
        AddButton.IsEnabled = false;
        SearchText.Text = "Asking that address…";
        try
        {
            if (await FindAtAsync(address, _closed.Token) is { } camera)
            {
                var row = Add(camera);
                CameraList.SelectedItem = row;
                CameraList.ScrollIntoView(row);
                AddressBox.Clear();
                ShowFound();
            }
            else
            {
                SearchText.Text = "No ONVIF camera answered at that address.";
            }
        }
        catch (OperationCanceledException)
        {
            // Closed.
        }
        finally
        {
            AddButton.IsEnabled = true;
        }
    }

    private async Task<FoundCamera?> FindAtAsync(Uri address, CancellationToken ct)
    {
        IPAddress? ip;
        try
        {
            ip = (await Dns.GetHostAddressesAsync(address.Host, AddressFamily.InterNetwork, ct)).FirstOrDefault();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            ip = null;
        }
        int port = _testTarget != null && IPEndPoint.TryParse(_testTarget, out var test) ? test.Port : OnvifDiscovery.Port;
        bool ownPort = address.Scheme is "http" or "https" && !address.IsDefaultPort;
        if (ip != null && !ownPort && await OnvifDiscovery.AskOneAsync(ip, TimeSpan.FromSeconds(3), ct, port) is { } found) return found;

        // Its service, at the port typed or the usual ones
        var service = await CameraControl.ServiceAtAsync(address.Host, ownPort ? address.Port : null, ct);
        return service == null ? null : new FoundCamera("Camera", "", address.Host, service);
    }

    // ------------------------------------------------------------------ the one chosen

    private void CameraList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _reading?.Cancel();
        ShowStreams(null, "");
        if (CameraList.SelectedItem is not CameraRow row)
        {
            SignInPanel.IsEnabled = false;
            StreamsText.Text = "Choose a camera above.";
            return;
        }
        SignInPanel.IsEnabled = true;
        // The username and password in use are only for the camera they're for
        bool same = _current is { } c && string.Equals(c.Host, row.Camera.Host, StringComparison.OrdinalIgnoreCase);
        UserBox.Text = same ? _current!.Value.User : "";
        PasswordInput.Password = same ? _current!.Value.Password : "";
        ReadStreams(row);
    }

    private void SignIn_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Streams_Click(sender, e);
    }

    private void Streams_Click(object sender, RoutedEventArgs e)
    {
        if (CameraList.SelectedItem is CameraRow row) ReadStreams(row);
    }

    private async void ReadStreams(CameraRow row)
    {
        _reading?.Cancel();
        var reading = _reading = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        var (user, password) = (UserBox.Text.Trim(), PasswordInput.Password);
        ShowStreams(null, "Asking the camera…");
        StreamsButton.IsEnabled = false;
        try
        {
            using var camera = await OnvifCamera.OpenAsync(row.Camera.Service, user, password, reading.Token);
            var streams = await camera.StreamsAsync(reading.Token);
            if (reading.IsCancellationRequested) return;
            _signedInWith = (user, password);
            ShowStreams(streams, "");
        }
        catch (OnvifException ex)
        {
            if (reading.IsCancellationRequested) return;
            ShowStreams(null, ex.SignIn && user.Length == 0 ? "Type the camera's username and password above, then click Show streams." : ex.Message);
            if (ex.SignIn && user.Length > 0) _log("Find cameras: a camera didn't accept the username and password.");
            else if (!ex.SignIn) _log("Find cameras: a camera's streams couldn't be read: " + ex.Message);
            if (ex.SignIn) (user.Length == 0 ? (UIElement)UserBox : PasswordInput).Focus();
        }
        catch (OperationCanceledException)
        {
            // Another camera was chosen, or the window was closed.
        }
        finally
        {
            if (ReferenceEquals(_reading, reading)) StreamsButton.IsEnabled = true;
        }
    }

    private void ShowStreams(IReadOnlyList<OnvifStream>? streams, string text)
    {
        StreamList.ItemsSource = streams?.Select(s => new StreamRow(s)).ToList();
        StreamsText.Text = text;
        StreamsText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (streams is { Count: > 0 }) StreamList.SelectedIndex = 0; // the largest picture
        UseButton.IsEnabled = StreamList.SelectedItem != null;
    }

    private void StreamList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UseButton.IsEnabled = StreamList.SelectedItem != null;

    private void StreamList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as DependencyObject) is { } at && ItemsControl.ContainerFromElement(StreamList, at) is ListBoxItem) Use_Click(sender, e);
    }

    private void Use_Click(object sender, RoutedEventArgs e)
    {
        if (CameraList.SelectedItem is not CameraRow camera || StreamList.SelectedItem is not StreamRow stream) return;
        Chosen = new Choice(stream.Stream.Url, _signedInWith.User, _signedInWith.Password, camera.Camera.Service, StreamList.Items.OfType<StreamRow>().Any(s => s.Stream.CanMove));
        DialogResult = true;
    }
}
