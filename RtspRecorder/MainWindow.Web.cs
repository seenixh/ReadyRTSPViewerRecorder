using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using RtspRecorder.Services.Onvif;
using RtspRecorder.Services.Web;

namespace RtspRecorder;

// Web access: watching and controlling the app from a browser (Settings, Web access), and what the web page can see and do.
public partial class MainWindow
{
    private WebServer? _webServer;
    private WebBridge? _webBridge;
    private int _webGeneration;
    private string? _webError;
    private bool _webStarting;
    private bool _settingWebQuietly;
    private long _webChanges; // bumped when recordings or what was found in them change (the page reloads them)

    // ------------------------------------------------------------------ Web access card

    private void LoadWebSettingsIntoUi()
    {
        var web = _settings.Web;
        if (!WebAccessSettings.IsValidPort(web.Port)) web.Port = WebAccessSettings.DefaultPort;
        SetWebCheckQuietly(WebEnabledCheck, web.Enabled && web.HasPassword);
        SetWebCheckQuietly(WebOutsideCheck, web.AllowOutsideNetwork);
        WebPortBox.Text = web.Port.ToString(CultureInfo.InvariantCulture);
        UpdateWebUi();
    }

    private void SetWebCheckQuietly(System.Windows.Controls.CheckBox check, bool value)
    {
        _settingWebQuietly = true;
        try { check.IsChecked = value; }
        finally { _settingWebQuietly = false; }
    }

    private void WebEnabledCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _settingWebQuietly) return;
        bool on = WebEnabledCheck.IsChecked == true;
        if (on && !_settings.Web.HasPassword)
        {
            SetWebCheckQuietly(WebEnabledCheck, false);
            _webError = "Set a password first (at least 8 characters), then turn this on.";
            UpdateWebUi();
            WebPasswordBox.Focus();
            return;
        }
        _settings.Web.Enabled = on;
        _settings.Save();
        _ = RestartWebServerAsync();
    }

    private void WebOutsideCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _settingWebQuietly) return;
        _settings.Web.AllowOutsideNetwork = WebOutsideCheck.IsChecked == true;
        _settings.Save();
        if (_settings.Web.Enabled) _ = RestartWebServerAsync();
    }

    private void WebSetPassword_Click(object sender, RoutedEventArgs e)
    {
        var password = WebPasswordBox.Password;
        if (password.Length < WebAccessSettings.MinPasswordLength)
        {
            _webError = $"The password needs at least {WebAccessSettings.MinPasswordLength} characters.";
            UpdateWebUi();
            return;
        }
        bool hadPassword = _settings.Web.HasPassword;
        _settings.Web.SetPassword(password);
        _settings.Save();
        WebPasswordBox.Clear();
        _webError = null;
        AppendLog(hadPassword
            ? "Web access: password changed. Browsers signed in with the old one have to sign in again."
            : "Web access: password set.");
        if (_settings.Web.Enabled) _ = RestartWebServerAsync();
        else UpdateWebUi();
    }

    private void WebPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) WebSetPassword_Click(sender, e);
    }

    private void WebPortBox_LostFocus(object sender, RoutedEventArgs e) => ApplyWebPort();

    private void WebPortBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyWebPort();
    }

    private void ApplyWebPort()
    {
        if (!int.TryParse(WebPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ||
            !WebAccessSettings.IsValidPort(port))
        {
            WebPortBox.Text = _settings.Web.Port.ToString(CultureInfo.InvariantCulture);
            _webError = "Choose a port from 1024 to 65535 (8080 is usual).";
            UpdateWebUi();
            return;
        }
        if (port == _settings.Web.Port) return;
        _settings.Web.Port = port;
        _settings.Save();
        if (_settings.Web.Enabled) _ = RestartWebServerAsync();
        else UpdateWebUi();
    }

    private void OpenWebPage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo($"http://localhost:{_settings.Web.Port}/") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError("Couldn't open the browser: " + ex.Message);
        }
    }

    private void CopyWebAddress_Click(object sender, RoutedEventArgs e)
    {
        var address = WebServer.PageAddresses(_settings.Web.Port).FirstOrDefault() ?? $"http://localhost:{_settings.Web.Port}";
        try
        {
            Clipboard.SetText(address);
            WebStatusText.Text = $"Copied {address}";
        }
        catch
        {
            // The clipboard is busy; try again.
        }
    }

    private void UpdateWebUi()
    {
        var web = _settings.Web;
        WebPasswordStatusText.Text = web.HasPassword
            ? "A password is set. To change it, type a new one and click Change password."
            : $"No password yet. Choose one of at least {WebAccessSettings.MinPasswordLength} characters.";
        WebSetPasswordButton.Content = web.HasPassword ? "Change password" : "Set password";
        bool running = _webServer != null;
        OpenWebPageButton.IsEnabled = running;
        CopyWebAddressButton.IsEnabled = running && !_webServer!.LoopbackOnly;

        string text;
        bool problem = false;
        if (_webError != null)
        {
            text = _webError;
            problem = true;
        }
        else if (running)
        {
            var server = _webServer!;
            var addresses = WebServer.PageAddresses(server.Port);
            text = server.LoopbackOnly
                ? $"On, for this PC only (testing): http://localhost:{server.Port}"
                : addresses.Count > 0
                    ? $"On. On a phone or computer on this network, open {addresses[0]}" +
                      (addresses.Count > 1 ? $" (or {string.Join(", ", addresses.Skip(1))})" : "")
                    : $"On, at port {server.Port}. This PC isn't connected to a network right now.";
        }
        else if (web.Enabled && _webStarting)
        {
            text = "Starting…";
        }
        else
        {
            text = web.HasPassword ? "Off." : "Off. Set a password to turn it on.";
        }
        WebStatusText.Text = text;
        WebStatusText.Foreground = problem ? (System.Windows.Media.Brush)FindResource("RecRedBrush") : ThemeBrush("TextFillColorPrimaryBrush");
    }

    /// <summary>Starts, restarts (new port, password or setting) or stops the web page to match the settings.</summary>
    private async Task RestartWebServerAsync()
    {
        int generation = ++_webGeneration;
        var old = _webServer;
        _webServer = null;
        _webError = null;
        if (old != null)
        {
            await old.DisposeAsync();
            AppendLog("Web access: stopped.");
        }

        var web = _settings.Web;
        if (!web.Enabled || !web.HasPassword || _closing)
        {
            UpdateWebUi();
            return;
        }

        _webStarting = true;
        UpdateWebUi();
        _webBridge ??= new WebBridge(this);
        var bridge = _webBridge;
        try
        {
            var server = await Task.Run(() => WebServer.StartAsync(bridge, web));
            if (generation != _webGeneration || _closing)
            {
                await server.DisposeAsync();
                return;
            }
            _webServer = server;
            _settings.Save(); // keeps a signing key made just now
            AppendLog(server.LoopbackOnly
                ? $"Web access: on at http://localhost:{server.Port} (this PC only)."
                : $"Web access: on at port {server.Port}" +
                  (WebServer.PageAddresses(server.Port) is { Count: > 0 } a ? $" ({string.Join(", ", a)})." : "."));
        }
        catch (Exception ex)
        {
            if (generation != _webGeneration) return;
            _webError = IsAddressInUse(ex)
                ? $"Port {web.Port} is already used by another program. Choose another port, such as {web.Port + 1}."
                : "Couldn't start: " + ex.Message;
            AppendLog("Web access: " + _webError);
        }
        finally
        {
            if (generation == _webGeneration)
            {
                _webStarting = false;
                UpdateWebUi();
            }
        }
    }

    private static bool IsAddressInUse(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }) return true;
            if (e.GetType().Name == "AddressInUseException") return true;
        }
        return false;
    }

    private void StopWebServerForExit()
    {
        _webGeneration++;
        var server = _webServer;
        _webServer = null;
        if (server == null) return;
        try { server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); }
        catch { /* closing anyway */ }
    }

    // ------------------------------------------------------------------ what the web page sees (UI thread)

    private WebStatus BuildWebStatus()
    {
        var now = DateTime.Now;
        var recorder = _recorder;

        string state, text;
        if (recorder == null)
        {
            (state, text) = ("idle", "Not recording");
        }
        else
        {
            (state, text) = (_stopping ? RecorderState.Stopping : recorder.State) switch
            {
                RecorderState.Connecting => ("connecting", "Connecting to camera…"),
                RecorderState.Recording => ("recording", "Recording"),
                RecorderState.Reconnecting => ("reconnecting", "Connection lost — reconnecting…"),
                RecorderState.Stopping => ("stopping", "Finishing the current file…"),
                _ => ("starting", "Starting…"),
            };
        }

        var countdown = NextFileCountdown();
        var recording = new WebRecording(
            Active: recorder != null,
            Stopping: _stopping,
            State: state,
            Text: text,
            Since: recorder != null ? WebTime.Ms(_sessionStart) : null,
            File: recorder != null ? _activeFile?.FileName : null,
            FileSince: recorder != null && _activeFile != null ? WebTime.Ms(_activeFileStart) : null,
            NextFileIn: countdown is { } c ? Math.Max(0, Math.Round(c.Remaining.TotalSeconds)) : null,
            NextFileProgress: countdown?.Progress,
            Bitrate: recorder != null && BitrateValue.Text != "—" ? BitrateValue.Text : null,
            Session: recorder != null ? SessionValue.Text : _sessionFileCount > 0 ? $"Last session: {_sessionFileCount} file(s)" : null,
            Error: RecorderErrorText.Visibility == Visibility.Visible ? RecorderErrorText.Text : null);

        var url = RtspUrl.Normalize(UrlBox.Text);
        string? host = url.Length > 0 && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;

        bool low = _diskLow;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(RecordingsFolder));
            if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
                low |= new DriveInfo(root).AvailableFreeSpace < LowDisk;
        }
        catch
        {
            // Unknown.
        }

        var d = _settings.Detection;
        var detection = new WebDetection(d.Enabled, d.People, d.Vehicles, d.Animals, d.Sensitivity, d.UseGraphicsCard,
            DetectStatusText.Text, ScanStatusText.Text, _detections.IsScanning, d.CloseUp != null);

        TryParseNumber(SegmentLengthBox.Text, out var length);
        var settings = new WebRecordingSettings(
            Editable: recorder == null,
            Format: SelectedFormat switch { ContainerFormat.Mkv => "mkv", ContainerFormat.Ts => "ts", _ => "mp4" },
            Split: SplitCheck.IsChecked == true,
            Length: length,
            Unit: SelectedUnit switch { SegmentUnit.Seconds => "seconds", SegmentUnit.Hours => "hours", _ => "minutes" },
            AlignToClock: AlignCheck.IsChecked == true,
            Audio: AudioCheck.IsChecked == true,
            AutoStart: AutoStartCheck.IsChecked == true);

        return new WebStatus(
            App: "Ready RTSP Viewer/Recorder",
            Version: AppVersion,
            Now: WebTime.Ms(now),
            Camera: new WebCamera(host != null, host, FfmpegPath != null, CameraMoves),
            Recording: recording,
            Disk: new WebDisk(FreeSpaceValue.Text, low, RecordingsFolder),
            Detection: detection,
            Settings: settings,
            Prune: new WebPrune(_settings.PruneEnabled, _settings.PruneDays),
            Viewer: new WebViewer(AppSettings.ClampStep(_settings.ViewerBackSeconds), AppSettings.ClampStep(_settings.ViewerForwardSeconds)),
            Changes: _webChanges,
            Update: UpdateStatusLine,
            Project: Updater.ProjectUrl);
    }

    private static string AppVersion => Updater.CurrentVersionText;

    private string? ApplyWebSettings(WebSettingsUpdate update, string who)
    {
        var changed = new List<string>();
        if (update.Recording is { } r)
        {
            if (_recorder != null) return "Stop recording first: these settings can't change while recording.";

            int format = r.Format switch { null => FormatCombo.SelectedIndex, "mp4" => 0, "mkv" => 1, "ts" => 2, _ => -1 };
            int unit = r.Unit switch { null => SegmentUnitCombo.SelectedIndex, "seconds" => 0, "minutes" => 1, "hours" => 2, _ => -1 };
            if (format < 0) return "Unknown file format.";
            if (unit < 0) return "Unknown unit.";
            bool split = r.Split ?? SplitCheck.IsChecked == true;
            double length = r.Length ?? (TryParseNumber(SegmentLengthBox.Text, out var current) ? current : 0);
            if (split)
            {
                double seconds = length * unit switch { 0 => 1, 2 => 3600, _ => 60 };
                if (!double.IsFinite(seconds) || seconds < 5) return "Each file must be at least 5 seconds long.";
                if (seconds > TimeSpan.FromDays(7).TotalSeconds) return "Each file can be at most 7 days long.";
            }

            FormatCombo.SelectedIndex = format;
            SegmentUnitCombo.SelectedIndex = unit;
            SplitCheck.IsChecked = split;
            if (r.Length != null) SegmentLengthBox.Text = length.ToString(CultureInfo.CurrentCulture);
            if (r.AlignToClock is { } align) AlignCheck.IsChecked = align;
            if (r.Audio is { } audio) AudioCheck.IsChecked = audio;
            if (r.AutoStart is { } autoStart) AutoStartCheck.IsChecked = autoStart;
            SaveSettingsFromUi();
            UpdateOptionHints();
            changed.Add("recording");
        }

        if (update.Detection is { } d)
        {
            // Through the Detection card's own controls, which apply and save the settings as usual.
            if (d.Enabled is { } enabled) DetectEnabledCheck.IsChecked = enabled;
            if (d.People is { } people) DetectPeopleCheck.IsChecked = people;
            if (d.Vehicles is { } vehicles) DetectVehiclesCheck.IsChecked = vehicles;
            if (d.Animals is { } animals) DetectAnimalsCheck.IsChecked = animals;
            if (d.Sensitivity is { } sensitivity) DetectSensitivityCombo.SelectedIndex = Math.Clamp(sensitivity, 0, 2);
            if (d.Gpu is { } gpu) DetectDeviceCombo.SelectedIndex = gpu ? 0 : 1;
            changed.Add("detection");
        }

        if (changed.Count > 0) AppendLog($"Web: {string.Join(" and ", changed)} settings changed by {who}.");
        return null;
    }

    private string CheckRecordingsFromWeb(IReadOnlyList<string> names, string who)
    {
        var folder = RecordingsFolder;
        int queued = 0, inProgress = 0;
        foreach (var name in names)
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path)) continue;
            var file = _files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))
                       ?? _sessionFiles.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))
                       ?? new RecordingFile(path, RecordingFile.TimeFromName(name) ?? File.GetCreationTime(path));
            if (file.IsActive)
            {
                inProgress++;
                continue;
            }
            ScanForDetections(file);
            queued++;
        }
        if (queued > 0) AppendLog($"Web: {queued} recording(s) queued for checking by {who}.");

        var message = queued switch
        {
            0 => "Nothing to check.",
            1 => "Checking 1 recording for people and vehicles…",
            _ => $"Checking {queued} recordings for people and vehicles…",
        };
        if (inProgress > 0)
        {
            message += _settings.Detection.Enabled
                ? " The recording being made now is checked as it's recorded."
                : " The recording being made now can't be checked until it's finished (or turn on detection to check it as it's recorded).";
        }
        return message;
    }

    private string CheckStateOf(string path)
    {
        if (_detections.IsWorkingOn(path)) return "working";
        if (_detections.IsChecked(path)) return "checked";
        if (_detections.IsOutdated(path)) return "outdated";
        return _detections.EventsFor(path) != null ? "partial" : "none";
    }

    /// <summary>What the web server calls; moves work to the UI thread where the app's state lives.</summary>
    private sealed class WebBridge(MainWindow main) : IWebApp
    {
        private Dispatcher Ui => main.Dispatcher;

        public Task<WebStatus> StatusAsync() => Ui.InvokeAsync(main.BuildWebStatus).Task;

        public Task<RecordingsContext> RecordingsContextAsync() => Ui.InvokeAsync(() => new RecordingsContext(
            main.RecordingsFolder,
            main._recorder != null,
            main._sessionFiles.Select(f => new SessionFile(f.Path, f.Started, f.Ended, f.IsActive)).ToList())).Task;

        public Task<(IReadOnlyList<ClipMaker.Source> Sources, string FileName)> ClipSourcesAsync(DateTime from, DateTime to) =>
            Ui.InvokeAsync(() => ((IReadOnlyList<ClipMaker.Source>)main.ClipSources(), ClipMaker.FileName(main.FilePrefix, from))).Task;

        public Task<string?> StartRecordingAsync(string who) => Ui.InvokeAsync(() =>
        {
            if (main._recorder != null) return null;
            var error = main.TryStartRecording(quiet: true);
            main.AppendLog(error == null ? $"Web: recording started by {who}." : $"Web: {who} couldn't start recording: {error}");
            return error;
        }).Task;

        public async Task StopRecordingAsync(string who)
        {
            await Ui.InvokeAsync(async () =>
            {
                if (main._recorder == null) return;
                main.AppendLog($"Web: recording stopped by {who}.");
                await main.StopRecordingAsync();
            }).Task.Unwrap();
        }

        public Task<string?> ApplySettingsAsync(WebSettingsUpdate update, string who) =>
            Ui.InvokeAsync(() => main.ApplyWebSettings(update, who)).Task;

        public Task<string> CheckRecordingsAsync(IReadOnlyList<string> fileNames, string who) =>
            Ui.InvokeAsync(() => main.CheckRecordingsFromWeb(fileNames, who)).Task;

        public Task StopChecksAsync() => Ui.InvokeAsync(() => main.StopScan_Click(main, new RoutedEventArgs())).Task;

        private string? _movedBy;
        private DateTime _movedAt;

        public async Task<string?> MoveCameraAsync(CameraMove move, string hold, string who)
        {
            // (in the log once, not for every press)
            if (who != _movedBy || DateTime.UtcNow - _movedAt > TimeSpan.FromMinutes(10)) Log($"Web: the camera is moved by {who}.");
            (_movedBy, _movedAt) = (who, DateTime.UtcNow);
            var camera = await Ui.InvokeAsync(() => main.Steering).Task.ConfigureAwait(false);
            return await camera.MoveAsync(move, hold).ConfigureAwait(false);
        }

        public async Task<string?> StopCameraAsync(string hold)
        {
            var camera = await Ui.InvokeAsync(() => main.Steering).Task.ConfigureAwait(false);
            return await camera.StopAsync(hold).ConfigureAwait(false);
        }

        public async Task<string?> CameraGoToAsync(string? preset, string who)
        {
            Log($"Web: the camera is sent to {(preset == null ? "its home position" : "a saved position")} by {who}.");
            var camera = await Ui.InvokeAsync(() => main.Steering).Task.ConfigureAwait(false);
            return await camera.GoToAsync(preset).ConfigureAwait(false);
        }

        public Task<LiveSource?> LiveSourceAsync() => Ui.InvokeAsync(() =>
        {
            var url = main.GetStreamUrl(out _);
            var ffmpeg = main.FfmpegPath;
            return url != null && ffmpeg != null ? new LiveSource(url, main.SelectedTransport, ffmpeg) : null;
        }).Task;

        public Task<string?> FfmpegAsync() => Ui.InvokeAsync(() => main.FfmpegPath).Task;

        public IReadOnlyList<DetectedEvent>? EventsFor(string path) => main._detections.EventsFor(path);

        public string CheckStateOf(string path) => main.CheckStateOf(path);

        public bool Shows(DetectionCategory category) => main._settings.Detection.Shows(category);

        public void Log(string message) => Ui.InvokeAsync(() => main.AppendLog(message));
    }
}
