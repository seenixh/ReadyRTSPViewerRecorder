using System.Text.Json.Serialization;

namespace RtspRecorder.Services.Mqtt;

/// <summary>
/// Your own temperature and humidity sensors (Overlay card, Weather): the MQTT broker they're on, and which values they
/// are. Whether they're used is part of the weather (<see cref="WeatherOptions.OwnTemperature"/>, <see cref="WeatherOptions.OwnHumidity"/>).
/// </summary>
public sealed class MqttSettings : ObservableSettings
{
    private string _host = "";
    private int _port = MqttServer.DefaultPort;
    private bool _tls;
    private string _user = "";
    private string? _protectedPassword;
    private string _topic = "";
    private string _field = "";
    private string _humidityTopic = "";
    private string _humidityField = "";
    private TemperatureUnit _unit = new WeatherOptions().TemperatureUnit; // (as used where this PC is set up)

    /// <summary>The broker's name or IP address: often the same as Home Assistant's.</summary>
    public string Host { get => _host; set => Set(ref _host, value ?? ""); }

    public int Port
    {
        get => _port;
        set => Set(ref _port, value is > 0 and <= 65535 ? value : MqttServer.DefaultPort);
    }

    /// <summary>A secure connection (TLS).</summary>
    public bool Tls { get => _tls; set => Set(ref _tls, value); }

    public string User { get => _user; set => Set(ref _user, value ?? ""); }

    /// <summary>Encrypted for the Windows account.</summary>
    public string? ProtectedPassword { get => _protectedPassword; set => Set(ref _protectedPassword, value); }

    [JsonIgnore]
    public string Password
    {
        get => AppSettings.Unprotect(ProtectedPassword) ?? "";
        set
        {
            if (value != Password) ProtectedPassword = string.IsNullOrEmpty(value) ? null : AppSettings.Protect(value);
        }
    }

    /// <summary>The temperature's topic.</summary>
    public string Topic { get => _topic; set => Set(ref _topic, value ?? ""); }

    /// <summary>The temperature's name when a message has several values, e.g. temperature; empty for a message that's just the number.</summary>
    public string Field { get => _field; set => Set(ref _field, value ?? ""); }

    public string HumidityTopic { get => _humidityTopic; set => Set(ref _humidityTopic, value ?? ""); }

    /// <summary>The humidity's name when a message has several values.</summary>
    public string HumidityField { get => _humidityField; set => Set(ref _humidityField, value ?? ""); }

    /// <summary>The unit the sensor sends (not the one shown).</summary>
    public TemperatureUnit Unit
    {
        get => _unit;
        set { if (Set(ref _unit, value)) OnPropertyChanged(nameof(UnitIndex)); }
    }

    [JsonIgnore] public int UnitIndex { get => (int)Unit; set => Unit = (TemperatureUnit)Math.Clamp(value, 0, 1); }

    [JsonIgnore] public MqttServer Server => new(Host, Port, Tls, User, Password);

    /// <summary>The sensor to listen to, or null while the broker or the topic is missing.</summary>
    public SensorSource? SourceOf(SensorKind kind)
    {
        var (topic, field) = kind == SensorKind.Humidity ? (HumidityTopic, HumidityField) : (Topic, Field);
        return Host.Length > 0 && topic.Length > 0 ? new SensorSource(Server, topic, field, Unit) : null;
    }
}
