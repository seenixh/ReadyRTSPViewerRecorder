using System.Windows;
using RtspRecorder.Services;
using RtspRecorder.Services.Mqtt;

namespace RtspRecorder;

/// <summary>
/// The Log tab and Settings › Problems and logs: the app's log as it's written (masked for personal details, as in the
/// file), and saving the logs in one file to send (see <see cref="LogReport"/>).
/// </summary>
public partial class MainWindow
{
    private void AppendLog(string message) => AppendLog(message, null);

    /// <summary>A line in the log (masked) and on the Log tab; without a level, it goes by what the line says.</summary>
    private void AppendLog(string message, LogKind? level)
    {
        var masked = AppLog.Write(message, level);

        bool atEnd = LogBox.VerticalOffset + LogBox.ViewportHeight >= LogBox.ExtentHeight - 2;
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {masked}{Environment.NewLine}");
        _logLineCount++;

        if (_logLineCount > MaxLogLines)
        {
            // Drop the oldest third to keep the box responsive.
            var text = LogBox.Text;
            int cut = 0;
            for (int i = 0; i < MaxLogLines / 3 && cut >= 0; i++) cut = text.IndexOf('\n', cut + 1);
            if (cut > 0)
            {
                LogBox.Text = text[(cut + 1)..];
                _logLineCount -= MaxLogLines / 3;
            }
        }

        if (atEnd) LogBox.ScrollToEnd();
    }

    /// <summary>The camera's name, the weather's place, and the MQTT broker and the sign-in to it are masked wherever they come up in the log.</summary>
    private void MaskPrivateNames()
    {
        LogPrivacy.AddPrivateHost(RtspUrl.Normalize(UrlBox.Text), LogPrivacy.CameraMark);
        LogPrivacy.AddPrivateHost(_settings.Mqtt.Host);
        LogPrivacy.AddPrivateWord(_settings.Mqtt.User, LogPrivacy.LoginMark);
        var place = _settings.Overlay.Timestamp.Weather.PlaceName;
        if (!string.IsNullOrWhiteSpace(place))
        {
            LogPrivacy.AddPrivateWord(place, LogPrivacy.PlaceMark);
            LogPrivacy.AddPrivateWord(place.Split(',')[0], LogPrivacy.PlaceMark); // the town alone
        }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        LogBox.Clear();
        _logLineCount = 0;
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppLog.Folder);
        OpenWithShell(AppLog.Folder);
    }

    private void SaveLogs_Click(object sender, RoutedEventArgs e) => SaveLogs(reporting: false);

    private void ReportProblem_Click(object sender, RoutedEventArgs e) => SaveLogs(reporting: true);

    /// <summary>Saves the logs where you choose; where they went shows by the buttons (Settings card and Log tab).</summary>
    private void SaveLogs(bool reporting)
    {
        MaskPrivateNames();
        if (LogReport.SaveWithDialog(this, AboutThisCopy()) is not { } path) return; // (canceled)
        if (reporting) LogReport.OpenIssueForm();
        LogReport.ShowSaved(SavedLogsText, path, reporting);
        LogReport.ShowSaved(LogTabSavedText, path, reporting);
    }

    /// <summary>How the app is set up and what it's doing, for the saved logs (nothing personal: no addresses, folders
    /// or names).</summary>
    private List<string> AboutThisCopy()
    {
        var s = _settings;
        var overlay = s.Overlay;
        var timestamp = overlay.Timestamp;
        var weather = timestamp.Weather;
        string OnOff(bool on) => on ? "on" : "off";
        string BackgroundOf(OverlayItem item) => item.Background ? $"{item.BackgroundColor} {item.BackgroundOpacityText}, {item.BackgroundTopBottom}/{item.BackgroundSides} px" : "off";
        string OutlineOf(OverlayItem item) => item.HasOutline ? item.OutlineText : "off";
        var lines = new List<string>();
        try
        {
            lines.Add($"FFmpeg: {FfmpegLocator.Find(s.FfmpegPath ?? "") ?? "not found"}");
            lines.Add($"Recording: {(_recorder != null ? _recorder.State.ToString() : "not recording")}; {s.Format}, " +
                      (s.SplitEnabled ? $"a new file every {s.SegmentValue} {s.SegmentUnit.ToString().ToLowerInvariant()}" : "one file") +
                      $"{(s.AlignToClock ? " (on the clock)" : "")}; transport {s.Transport}; sound {OnOff(s.RecordAudio)}; " +
                      $"starts with the app: {(s.AutoStartOnLaunch ? "yes" : "no")}");
            if (_recorder?.VideoEncoder is { } encoder) lines.Add($"The recording is encoded with {FfmpegRecorder.DescribeEncoder(encoder)}.");
            lines.Add($"Overlay: date and time {OnOff(timestamp.Enabled)} ({string.Join(" / ", timestamp.ClockLines(DateTime.Now))}" +
                      $"; format \"{timestamp.Parts}\"; outline {OutlineOf(timestamp)}; background {BackgroundOf(timestamp)}); " +
                      $"text {OnOff(overlay.Text.Enabled)} (outline {OutlineOf(overlay.Text)}; background {BackgroundOf(overlay.Text)}); " +
                      $"in recordings {OnOff(overlay.BurnIntoRecordings)}; on the live picture {OnOff(overlay.ShowOnLive)}; " +
                      $"encoder {overlay.Encoder}");
            lines.Add(weather.Enabled
                ? $"Weather: on, {weather.Side}; place {(weather.HasPlace ? "chosen" : "not chosen")}; weather values {OnOff(weather.ShowsWeather)}, " +
                  $"sun times {OnOff(weather.ShowsSun)}; units {weather.TemperatureUnit}, {weather.WindSpeedUnit}, {weather.PrecipitationUnit}, " +
                  $"{weather.PressureUnit}; decimals: temperature {OnOff(weather.ShowDecimals)}, humidity {OnOff(weather.ShowHumidityDecimals)}; " +
                  $"own text before them: {(weather.TemperatureText.Trim().Length + weather.HumidityText.Trim().Length > 0 ? "yes" : "no")}" +
                  (WeatherService.Latest is { } reading ? $"; last update {reading.FetchedUtc.ToLocalTime():yyyy-MM-dd HH:mm}" : "") +
                  (_weather.LastError is { } error ? $"; last error: {error}" : "")
                : "Weather: off");
            if (weather.UsesOwnSensor)
            {
                string Port() => s.Mqtt.Port is MqttServer.DefaultPort or MqttServer.DefaultTlsPort ? s.Mqtt.Port.ToString() : "another one";
                string Sensor(MqttSensor sensor, string topic, string field) =>
                    $"{sensor.State}; topic {(topic.Length > 0 ? "set" : "not set")}; value's name {(field.Length > 0 ? "set" : "not set")}";
                string Reading(SensorKind kind) => MqttSensor.Latest(kind) is { } last
                    ? $"; last reading {last.ReceivedUtc.ToLocalTime():yyyy-MM-dd HH:mm}{(last.Kept ? " (kept by the broker)" : "")}" : "; no reading yet";
                lines.Add($"Your own sensors (MQTT): port {Port()}{(s.Mqtt.Tls ? ", TLS" : "")}; signs in with a user name: " +
                          $"{(s.Mqtt.User.Length > 0 ? "yes" : "no")}; Open-Meteo when they're quiet: {OnOff(weather.OnlineWhenSensorQuiet)}");
                if (weather.OwnTemperature)
                    lines.Add($"  Temperature: {Sensor(_temperatureSensor, s.Mqtt.Topic, s.Mqtt.Field)}; sends {s.Mqtt.Unit}{Reading(SensorKind.Temperature)}");
                if (weather.OwnHumidity)
                    lines.Add($"  Humidity: {Sensor(_humiditySensor, s.Mqtt.HumidityTopic, s.Mqtt.HumidityField)}{Reading(SensorKind.Humidity)}");
            }
            lines.Add($"Detection: {OnOff(s.Detection.Enabled)}, on the {(s.Detection.UseGraphicsCard ? "graphics card if possible" : "CPU")}; " +
                      $"people {OnOff(s.Detection.People)}, vehicles {OnOff(s.Detection.Vehicles)}, animals {OnOff(s.Detection.Animals)}");
            lines.Add($"Alerts: Windows {OnOff(s.Alerts.Windows)}, phone {OnOff(s.Alerts.Phone)}");
            lines.Add($"Web access: {OnOff(s.Web.Enabled)}{(s.Web.Enabled && s.Web.AllowOutsideNetwork ? ", from outside the home network too" : "")}");
            lines.Add($"Delete old recordings: {(s.PruneEnabled ? $"after {s.PruneDays} days" : "off")}; keep free space: " +
                      $"{(s.KeepFreeEnabled ? $"{s.KeepFreeGb} GB" : "off")}; keep only activity: {OnOff(s.KeepOnlyActivity)}");
            lines.Add($"Closes to the tray: {(s.CloseToTray ? "yes" : "no")}; updates: {(s.CheckForUpdates ? "checked automatically" : "checked by hand")}, " +
                      $"{(s.AutoUpdate ? "installed by themselves" : "installed when chosen")}");
        }
        catch (Exception ex)
        {
            lines.Add("(the rest of the setup couldn't be read: " + ex.Message + ")");
        }
        return lines;
    }
}
