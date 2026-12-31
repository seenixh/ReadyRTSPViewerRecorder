using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RtspRecorder.Services;
using RtspRecorder.Services.Mqtt;

namespace RtspRecorder;

/// <summary>
/// The Overlay card's temperature and humidity from your own sensors, over MQTT (Home Assistant's broker, for example):
/// where the broker is, finding the sensors on it, and what they say now. The readings themselves are <see cref="MqttSensor"/>'s,
/// and the weather line takes it from there.
/// </summary>
public partial class MainWindow
{
    private readonly MqttSensor _temperatureSensor = new(SensorKind.Temperature), _humiditySensor = new(SensorKind.Humidity);
    private CancellationTokenSource? _sensorSearch;
    private bool _showingSensorSettings;

    private void SetUpSensor()
    {
        foreach (var sensor in (MqttSensor[])[_temperatureSensor, _humiditySensor])
        {
            sensor.Updated += () => Dispatcher.InvokeAsync(OnSensorUpdated);
            sensor.Log += message => Dispatcher.InvokeAsync(() => AppendLog(message));
        }
        ShowSensorSettings();
    }

    /// <summary>Listens to each sensor while its value is shown (and not otherwise).</summary>
    private void SetSensors(bool overlayOn)
    {
        var weather = _settings.Overlay.Timestamp.Weather;
        _temperatureSensor.SetSource(overlayOn && weather.ShowsOwnTemperature ? _settings.Mqtt.SourceOf(SensorKind.Temperature) : null);
        _humiditySensor.SetSource(overlayOn && weather.ShowsOwnHumidity ? _settings.Mqtt.SourceOf(SensorKind.Humidity) : null);
        UpdateSensorStatus();
    }

    private void OnSensorUpdated()
    {
        if (_closing) return;
        SetWeatherPlace(); // (Open-Meteo is only asked when the sensors' values aren't enough)
        UpdateSensorStatus();
        OnWeatherUpdated();
    }

    /// <summary>The settings into the boxes.</summary>
    private void ShowSensorSettings()
    {
        _showingSensorSettings = true;
        var m = _settings.Mqtt;
        MqttHostBox.Text = m.Host;
        MqttPortBox.Text = m.Port.ToString(CultureInfo.InvariantCulture);
        MqttTlsCheck.IsChecked = m.Tls;
        MqttUserBox.Text = m.User;
        if (MqttPasswordBox.Password != m.Password) MqttPasswordBox.Password = m.Password;
        MqttTopicBox.Text = m.Topic;
        MqttFieldBox.Text = m.Field;
        MqttUnitCombo.SelectedIndex = m.UnitIndex;
        HumidityTopicBox.Text = m.HumidityTopic;
        HumidityFieldBox.Text = m.HumidityField;
        _showingSensorSettings = false;
    }

    /// <summary>What's in the boxes into the settings, and on from there (a changed sensor is listened to a moment later).</summary>
    private void SaveSensorSettings()
    {
        if (!_uiReady || _showingSensorSettings) return;
        var m = _settings.Mqtt;
        var before = (m.Server, m.Topic, m.Field, m.Unit, m.HumidityTopic, m.HumidityField);

        var (host, port, tls) = MqttServer.ParseAddress(MqttHostBox.Text);
        bool secure = tls ?? MqttTlsCheck.IsChecked == true;
        int number = port ?? ParseWhole(MqttPortBox.Text, 1, 65535) ?? m.Port;
        if (secure != m.Tls && port == null)
        {
            // The usual port goes with it; another one is left alone
            if (secure && number == MqttServer.DefaultPort) number = MqttServer.DefaultTlsPort;
            else if (!secure && number == MqttServer.DefaultTlsPort) number = MqttServer.DefaultPort;
        }
        if (number == MqttServer.HomeAssistantPort)
        {
            // Home Assistant's own address and port were typed: MQTT is beside it, on a port of its own
            number = secure ? MqttServer.DefaultTlsPort : MqttServer.DefaultPort;
            MqttPortHint.Text = $"{MqttServer.HomeAssistantPort} is Home Assistant's web page. MQTT has a port of its own, so its usual one, {number}, is filled in.";
            MqttPortHint.Visibility = Visibility.Visible;
        }
        else if (number != m.Port)
        {
            MqttPortHint.Visibility = Visibility.Collapsed;
        }
        m.Host = host;
        m.Port = number;
        m.Tls = secure;
        m.User = MqttUserBox.Text.Trim();
        m.Password = MqttPasswordBox.Password;
        m.Topic = MqttTopicBox.Text.Trim();
        m.Field = MqttFieldBox.Text.Trim();
        m.UnitIndex = MqttUnitCombo.SelectedIndex;
        m.HumidityTopic = HumidityTopicBox.Text.Trim();
        m.HumidityField = HumidityFieldBox.Text.Trim();
        ShowSensorSettings();
        if (before == (m.Server, m.Topic, m.Field, m.Unit, m.HumidityTopic, m.HumidityField)) return;
        OnOverlayChanged(); // (saves the settings, and sets the sensor)
    }

    /// <summary>Clicked: empty, to type another port right away. Left empty, the port stays what it was.</summary>
    private void MqttPortBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource == MqttPortBox) MqttPortBox.Clear();
    }

    private void SensorText_LostFocus(object sender, RoutedEventArgs e) => SaveSensorSettings();

    private void SensorText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SaveSensorSettings();
    }

    private void MqttTls_Changed(object sender, RoutedEventArgs e) => SaveSensorSettings();

    private void MqttUnit_SelectionChanged(object sender, SelectionChangedEventArgs e) => SaveSensorSettings();

    /// <summary>Your own sensor chosen: its temperature is to be shown, then.</summary>
    private void OwnTemperature_Click(object sender, RoutedEventArgs e)
    {
        var weather = _settings.Overlay.Timestamp.Weather;
        if (weather.OwnTemperature) weather.ShowTemperature = true;
    }

    private void OwnHumidity_Click(object sender, RoutedEventArgs e)
    {
        var weather = _settings.Overlay.Timestamp.Weather;
        if (weather.OwnHumidity) weather.ShowHumidity = true;
    }

    private void SensorFind_Click(object sender, RoutedEventArgs e) => _ = FindSensorsAsync();

    private async Task FindSensorsAsync()
    {
        SaveSensorSettings();
        if (_settings.Mqtt.Host.Length == 0)
        {
            ShowSensorSearchHint("Type the broker's address first.");
            MqttHostBox.Focus();
            return;
        }

        _sensorSearch?.Cancel();
        var cancel = _sensorSearch = new CancellationTokenSource();
        SensorFindButton.IsEnabled = false;
        SensorsCombo.Visibility = HumiditiesCombo.Visibility = Visibility.Collapsed;
        ShowSensorSearchHint("Looking (about 5 seconds)…");
        try
        {
            var server = _settings.Mqtt.Server;
            var found = await Task.Run(() => SensorFinder.FindAsync(server, TimeSpan.FromSeconds(5), cancel.Token));
            if (cancel != _sensorSearch || _closing) return;
            var temperatures = found.Where(f => f.Kind == SensorKind.Temperature).ToList();
            var humidities = found.Where(f => f.Kind == SensorKind.Humidity).ToList();
            AppendLog($"Sensors: looked on the MQTT broker; temperatures found: {temperatures.Count}, humidities: {humidities.Count}.");

            var m = _settings.Mqtt;
            ListSensors(SensorsCombo, temperatures, m.Topic, m.Field);
            ListSensors(HumiditiesCombo, humidities, m.HumidityTopic, m.HumidityField);
            var weather = _settings.Overlay.Timestamp.Weather;
            var counts = new List<string>();
            int count = 0;
            if (weather.OwnTemperature)
            {
                count += temperatures.Count;
                counts.Add(temperatures.Count switch { 0 => "no temperature", 1 => "1 temperature", var n => $"{n} temperatures" });
            }
            if (weather.OwnHumidity)
            {
                count += humidities.Count;
                counts.Add(humidities.Count switch { 0 => "no humidity", 1 => "1 humidity", var n => $"{n} humidities" });
            }
            var all = string.Join(" and ", counts);
            ShowSensorSearchHint(count > 0 ? $"Found {all}: choose yours below."
                : $"Connected, but {all} came in. If the sensor only sends one now and then, try again later, or type its topic below.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // A newer search, or the app is closing
        }
        catch (Exception ex)
        {
            if (cancel == _sensorSearch && !_closing)
            {
                var why = (ex as MqttException)?.Message ?? "something unexpected went wrong";
                ShowSensorSearchHint($"Couldn't look: {why}.");
                AppendLog($"Sensors: couldn't look on the MQTT broker: {why}{(ex is MqttException ? "" : $" ({ex.GetType().Name})")}.");
            }
        }
        finally
        {
            if (cancel == _sensorSearch) SensorFindButton.IsEnabled = true;
        }
    }

    private void ListSensors(ComboBox list, List<FoundSensor> found, string topic, string field)
    {
        _showingSensorSettings = true;
        list.ItemsSource = found;
        list.SelectedItem = found.FirstOrDefault(f => f.Topic == topic && f.Field == field);
        _showingSensorSettings = false;
        list.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SensorsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showingSensorSettings || SensorsCombo.SelectedItem is not FoundSensor sensor) return;
        _showingSensorSettings = true;
        MqttTopicBox.Text = sensor.Topic;
        MqttFieldBox.Text = sensor.Field;
        if (sensor.Unit is { } unit) MqttUnitCombo.SelectedIndex = (int)unit;
        _showingSensorSettings = false;
        SaveSensorSettings();
        ShowSensorSearchHint(sensor.Unit != null ? ""
            : "Nothing says whether this sensor sends °F or °C: check The sensor sends, below.");
    }

    private void HumiditiesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showingSensorSettings || HumiditiesCombo.SelectedItem is not FoundSensor sensor) return;
        _showingSensorSettings = true;
        HumidityTopicBox.Text = sensor.Topic;
        HumidityFieldBox.Text = sensor.Field;
        _showingSensorSettings = false;
        SaveSensorSettings();
        ShowSensorSearchHint("");
    }

    private void ShowSensorSearchHint(string text)
    {
        SensorSearchHint.Text = text;
        SensorSearchHint.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>What each sensor says now, or what's missing.</summary>
    private void UpdateSensorStatus()
    {
        var weather = _settings.Overlay.Timestamp.Weather;
        var temperature = weather.OwnTemperature ? SensorStatus(SensorKind.Temperature) : "";
        var humidity = weather.OwnHumidity ? SensorStatus(SensorKind.Humidity) : "";
        // The same trouble with the broker is said once
        if (humidity == temperature && _humiditySensor.State != SensorState.Listening && _settings.Mqtt.HumidityTopic.Length > 0) humidity = "";
        Show(SensorStatusText, temperature);
        Show(HumidityStatusText, humidity);

        static void Show(TextBlock box, string text)
        {
            box.Text = text;
            box.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private string SensorStatus(SensorKind kind)
    {
        var weather = _settings.Overlay.Timestamp.Weather;
        var m = _settings.Mqtt;
        bool isHumidity = kind == SensorKind.Humidity;
        var (sensor, topic, noun) = isHumidity ? (_humiditySensor, m.HumidityTopic, "humidity") : (_temperatureSensor, m.Topic, "temperature");
        if (!weather.Enabled) return "";
        if (!(isHumidity ? weather.ShowHumidity : weather.ShowTemperature)) return $"Tick {(isHumidity ? "Humidity" : "Temperature")} above to show it.";
        if (m.Host.Length == 0) return "Type the broker's address above.";
        if (topic.Length == 0) return "Press Find my sensors, or type the sensor's topic.";

        var reading = MqttSensor.Latest(kind);
        var text = sensor.State switch
        {
            SensorState.Off => "",
            SensorState.Connecting => "Connecting to the broker…",
            SensorState.NotConnected => $"Couldn't connect: {sensor.Problem}. Trying again by itself.",
            _ when sensor.Problem is { } problem => $"Connected, but {problem}.",
            _ when reading == null => $"Connected. Waiting for the sensor's next message (some only send one every few minutes, or when the {noun} changes).",
            _ => "",
        };
        if (sensor.State == SensorState.Off || reading == null) return text;

        if (text.Length > 0) text += " ";
        var when = reading.ReceivedUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        if (reading.IsRecentAt(DateTime.UtcNow))
        {
            bool fahrenheit = m.Unit == TemperatureUnit.Fahrenheit;
            var value = (!isHumidity && fahrenheit ? reading.Value * 9 / 5 + 32 : reading.Value).ToString("0.#", CultureInfo.CurrentCulture);
            return $"{text}The sensor says {value}{(isHumidity ? "%" : fahrenheit ? " °F" : " °C")} ({when})" +
                   (reading.Kept ? ", as the broker had kept it; it can be older." : ".");
        }
        return $"{text}Nothing new from the sensor since {when}, so " +
               (!weather.OnlineWhenSensorQuiet ? $"no {noun} is shown."
                   : weather.HasPlace ? $"Open-Meteo's {noun} is shown."
                   : $"no {noun} is shown (for Open-Meteo's, find your place above).");
    }
}
