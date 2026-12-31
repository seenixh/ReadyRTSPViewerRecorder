using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using RtspRecorder.Services.Mqtt;

namespace RtspRecorder.Services;

/// <summary>Where the weather goes, next to the date and time.</summary>
public enum WeatherSide
{
    Right,
    Left,
    Below,
    Above,
}

public enum TemperatureUnit
{
    Celsius,
    Fahrenheit,
}

public enum WindSpeedUnit
{
    KilometresPerHour,
    MetresPerSecond,
    MilesPerHour,
    Knots,
}

public enum PrecipitationUnit
{
    /// <summary>Rain in millimetres, snow in centimetres.</summary>
    Millimetres,
    Inches,
}

public enum PressureUnit
{
    Hectopascals,
    InchesOfMercury,
}

/// <summary>
/// The current weather from Open-Meteo, shown with the date and time on the video (in the same font, size and colours).
/// Every value Open-Meteo gives for the current weather can be shown; temperature and conditions are on at first.
/// The temperature and the humidity can come from your own sensors instead (see <see cref="MqttSensor"/>).
/// </summary>
public sealed class WeatherOptions : ObservableSettings
{
    private bool _enabled;
    private string _placeName = "";
    private double? _latitude;
    private double? _longitude;
    private WeatherSide _side;

    private bool _showTemperature = true;
    private bool _showConditions = true;
    private bool _showFeelsLike;
    private bool _showHumidity;
    private bool _showWindSpeed;
    private bool _showWindDirection;
    private bool _showWindGusts;
    private bool _showCloudCover;
    private bool _showPrecipitation;
    private bool _showRain;
    private bool _showShowers;
    private bool _showSnowfall;
    private bool _showPressure;
    private bool _showSurfacePressure;
    private bool _showDayNight;

    private bool _showDecimals;
    private bool _showHumidityDecimals;
    private string _temperatureText = "";
    private string _humidityText = "";
    private bool _ownTemperature;
    private bool _ownHumidity;
    private bool _onlineWhenSensorQuiet = true;

    // The sun, worked out here from the place (see Sun)
    private bool _showSunPhase;
    private bool _showAstronomicalDawn;
    private bool _showNauticalDawn;
    private bool _showCivilDawn;
    private bool _showSunrise;
    private bool _showSunset;
    private bool _showNauticalTwilight;
    private bool _showAstronomicalTwilight;
    private bool _showNight;
    private bool _showDaylight;

    private TemperatureUnit _temperatureUnit;
    private WindSpeedUnit _windSpeedUnit;
    private PrecipitationUnit _precipitationUnit;
    private PressureUnit _pressureUnit;

    public WeatherOptions()
    {
        // Units as people use them where this PC is set up (saved settings replace these).
        bool metric = true;
        try { metric = RegionInfo.CurrentRegion.IsMetric; }
        catch { /* no region: metric */ }
        _temperatureUnit = metric ? TemperatureUnit.Celsius : TemperatureUnit.Fahrenheit;
        _windSpeedUnit = metric ? WindSpeedUnit.KilometresPerHour : WindSpeedUnit.MilesPerHour;
        _precipitationUnit = metric ? PrecipitationUnit.Millimetres : PrecipitationUnit.Inches;
        _pressureUnit = metric ? PressureUnit.Hectopascals : PressureUnit.InchesOfMercury;
    }

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    /// <summary>The chosen place as the search showed it, e.g. "Springfield, Illinois, United States".</summary>
    public string PlaceName
    {
        get => _placeName;
        set { if (Set(ref _placeName, value ?? "")) OnPropertyChanged(nameof(PlaceText)); }
    }

    public double? Latitude
    {
        get => _latitude;
        set { if (Set(ref _latitude, value)) RaisePlaceChanged(); }
    }

    public double? Longitude
    {
        get => _longitude;
        set { if (Set(ref _longitude, value)) RaisePlaceChanged(); }
    }

    public WeatherSide Side
    {
        get => _side;
        set { if (Set(ref _side, value)) OnPropertyChanged(nameof(SideIndex)); }
    }

    public bool ShowTemperature { get => _showTemperature; set => Set(ref _showTemperature, value); }
    public bool ShowConditions { get => _showConditions; set => Set(ref _showConditions, value); }
    public bool ShowFeelsLike { get => _showFeelsLike; set => Set(ref _showFeelsLike, value); }
    public bool ShowHumidity { get => _showHumidity; set => Set(ref _showHumidity, value); }
    public bool ShowWindSpeed { get => _showWindSpeed; set => Set(ref _showWindSpeed, value); }
    public bool ShowWindDirection { get => _showWindDirection; set => Set(ref _showWindDirection, value); }
    public bool ShowWindGusts { get => _showWindGusts; set => Set(ref _showWindGusts, value); }
    public bool ShowCloudCover { get => _showCloudCover; set => Set(ref _showCloudCover, value); }
    public bool ShowPrecipitation { get => _showPrecipitation; set => Set(ref _showPrecipitation, value); }
    public bool ShowRain { get => _showRain; set => Set(ref _showRain, value); }
    public bool ShowShowers { get => _showShowers; set => Set(ref _showShowers, value); }
    public bool ShowSnowfall { get => _showSnowfall; set => Set(ref _showSnowfall, value); }
    public bool ShowPressure { get => _showPressure; set => Set(ref _showPressure, value); }
    public bool ShowSurfacePressure { get => _showSurfacePressure; set => Set(ref _showSurfacePressure, value); }
    public bool ShowDayNight { get => _showDayNight; set => Set(ref _showDayNight, value); }

    /// <summary>The temperature is your own sensor's (over MQTT; see MqttSettings for where it is), not Open-Meteo's.</summary>
    public bool OwnTemperature
    {
        get => _ownTemperature;
        set { if (Set(ref _ownTemperature, value)) OnPropertyChanged(nameof(UsesOwnSensor)); }
    }

    /// <summary>The humidity is your own sensor's too.</summary>
    public bool OwnHumidity
    {
        get => _ownHumidity;
        set { if (Set(ref _ownHumidity, value)) OnPropertyChanged(nameof(UsesOwnSensor)); }
    }

    [JsonIgnore] public bool UsesOwnSensor => OwnTemperature || OwnHumidity;

    /// <summary>Temperatures with a decimal, 41.2°F instead of 41°F (Feels like too).</summary>
    public bool ShowDecimals { get => _showDecimals; set => Set(ref _showDecimals, value); }

    /// <summary>The humidity with a decimal, 60.4% instead of 60% (your own sensor's: Open-Meteo only has whole ones).</summary>
    public bool ShowHumidityDecimals { get => _showHumidityDecimals; set => Set(ref _showHumidityDecimals, value); }

    /// <summary>Your own words before the temperature, e.g. Outside: "Outside 41°F". Empty for just the temperature.</summary>
    public string TemperatureText { get => _temperatureText; set => Set(ref _temperatureText, ShortLine(value)); }

    /// <summary>Your own words before the humidity.</summary>
    public string HumidityText { get => _humidityText; set => Set(ref _humidityText, ShortLine(value)); }

    /// <summary>The longest text before a value (the settings' boxes take no more either).</summary>
    public const int LongestText = 60;

    private static string ShortLine(string? text)
    {
        text = (text ?? "").Replace("\r", " ").Replace("\n", " ");
        return text.Length > LongestText ? text[..LongestText] : text;
    }

    /// <summary>
    /// Without a recent reading from your own sensor, Open-Meteo's value is shown (when a place is chosen);
    /// off, there's none then.
    /// </summary>
    public bool OnlineWhenSensorQuiet { get => _onlineWhenSensorQuiet; set => Set(ref _onlineWhenSensorQuiet, value); }

    /// <summary>The part of the day it is now: Night, Astronomical dawn, ..., Day, Civil twilight, ...</summary>
    public bool ShowSunPhase { get => _showSunPhase; set => Set(ref _showSunPhase, value); }
    // When each part of today starts
    public bool ShowAstronomicalDawn { get => _showAstronomicalDawn; set => Set(ref _showAstronomicalDawn, value); }
    public bool ShowNauticalDawn { get => _showNauticalDawn; set => Set(ref _showNauticalDawn, value); }
    public bool ShowCivilDawn { get => _showCivilDawn; set => Set(ref _showCivilDawn, value); }
    public bool ShowSunrise { get => _showSunrise; set => Set(ref _showSunrise, value); }
    /// <summary>Sunset, when civil twilight starts.</summary>
    public bool ShowSunset { get => _showSunset; set => Set(ref _showSunset, value); }
    public bool ShowNauticalTwilight { get => _showNauticalTwilight; set => Set(ref _showNauticalTwilight, value); }
    public bool ShowAstronomicalTwilight { get => _showAstronomicalTwilight; set => Set(ref _showAstronomicalTwilight, value); }
    public bool ShowNight { get => _showNight; set => Set(ref _showNight, value); }
    /// <summary>How long the sun is up today.</summary>
    public bool ShowDaylight { get => _showDaylight; set => Set(ref _showDaylight, value); }

    public TemperatureUnit TemperatureUnit
    {
        get => _temperatureUnit;
        set { if (Set(ref _temperatureUnit, value)) OnPropertyChanged(nameof(TemperatureUnitIndex)); }
    }

    public WindSpeedUnit WindSpeedUnit
    {
        get => _windSpeedUnit;
        set { if (Set(ref _windSpeedUnit, value)) OnPropertyChanged(nameof(WindSpeedUnitIndex)); }
    }

    public PrecipitationUnit PrecipitationUnit
    {
        get => _precipitationUnit;
        set { if (Set(ref _precipitationUnit, value)) OnPropertyChanged(nameof(PrecipitationUnitIndex)); }
    }

    public PressureUnit PressureUnit
    {
        get => _pressureUnit;
        set { if (Set(ref _pressureUnit, value)) OnPropertyChanged(nameof(PressureUnitIndex)); }
    }

    // The lists on the Overlay card
    [JsonIgnore] public int SideIndex { get => (int)Side; set => Side = (WeatherSide)Math.Clamp(value, 0, 3); }
    [JsonIgnore] public int TemperatureUnitIndex { get => (int)TemperatureUnit; set => TemperatureUnit = (TemperatureUnit)Math.Clamp(value, 0, 1); }
    [JsonIgnore] public int WindSpeedUnitIndex { get => (int)WindSpeedUnit; set => WindSpeedUnit = (WindSpeedUnit)Math.Clamp(value, 0, 3); }
    [JsonIgnore] public int PrecipitationUnitIndex { get => (int)PrecipitationUnit; set => PrecipitationUnit = (PrecipitationUnit)Math.Clamp(value, 0, 1); }
    [JsonIgnore] public int PressureUnitIndex { get => (int)PressureUnit; set => PressureUnit = (PressureUnit)Math.Clamp(value, 0, 1); }

    [JsonIgnore] public bool HasPlace => Latitude != null && Longitude != null;
    [JsonIgnore] public string PlaceText => HasPlace && PlaceName.Length > 0 ? PlaceName : HasPlace ? "the chosen place" : "";

    /// <summary>Something chosen about the weather.</summary>
    [JsonIgnore] public bool ShowsWeather => ShowTemperature || ShowHumidity || ShowsOtherWeather;

    /// <summary>Something chosen that only Open-Meteo has (so not the temperature or the humidity).</summary>
    [JsonIgnore]
    public bool ShowsOtherWeather =>
        ShowConditions || ShowFeelsLike || ShowWindSpeed || ShowWindDirection ||
        ShowWindGusts || ShowCloudCover || ShowPrecipitation || ShowRain || ShowShowers || ShowSnowfall ||
        ShowPressure || ShowSurfacePressure || ShowDayNight;

    /// <summary>Something chosen about the sun (worked out here, no internet needed).</summary>
    [JsonIgnore]
    public bool ShowsSun =>
        ShowSunPhase || ShowAstronomicalDawn || ShowNauticalDawn || ShowCivilDawn || ShowSunrise || ShowSunset ||
        ShowNauticalTwilight || ShowAstronomicalTwilight || ShowNight || ShowDaylight;

    [JsonIgnore] public bool ShowsAnything => ShowsWeather || ShowsSun;

    /// <summary>The temperature is shown, and it's your own sensor's (this needs no place).</summary>
    [JsonIgnore] public bool ShowsOwnTemperature => ShowTemperature && OwnTemperature;

    [JsonIgnore] public bool ShowsOwnHumidity => ShowHumidity && OwnHumidity;

    /// <summary>Something chosen that your own sensors don't give.</summary>
    [JsonIgnore]
    public bool NeedsPlace =>
        ShowsOtherWeather || ShowsSun || (ShowTemperature && !OwnTemperature) || (ShowHumidity && !OwnHumidity);

    /// <summary>On, with something to show (and a place, for all but your own sensors' values).</summary>
    [JsonIgnore] public bool IsOn => Enabled && ((HasPlace && ShowsAnything) || ShowsOwnTemperature || ShowsOwnHumidity);

    /// <summary>
    /// On, with a place and something from Open-Meteo to show (so the weather is fetched). With only the temperature
    /// or humidity chosen, your own sensors' readings make that unnecessary for as long as they come in.
    /// </summary>
    [JsonIgnore] public bool NeedsWeather => NeedsWeatherWith(MqttSensor.Current(SensorKind.Temperature), MqttSensor.Current(SensorKind.Humidity));

    public bool NeedsWeatherWith(double? ownCelsius, double? ownHumidity = null)
    {
        bool Online(bool shown, bool own, double? value) => shown && (!own || (OnlineWhenSensorQuiet && value == null));
        return Enabled && HasPlace &&
               (ShowsOtherWeather || Online(ShowTemperature, OwnTemperature, ownCelsius) || Online(ShowHumidity, OwnHumidity, ownHumidity));
    }

    public void SetPlace(WeatherPlace place)
    {
        PlaceName = place.Name;
        Latitude = place.Latitude;
        Longitude = place.Longitude;
    }

    private void RaisePlaceChanged()
    {
        OnPropertyChanged(nameof(HasPlace));
        OnPropertyChanged(nameof(PlaceText));
    }

    /// <summary>
    /// The weather line to show now, or null (off, no place or nothing chosen). Without recent weather from
    /// Open-Meteo, only your own sensors' values and the sun's part (if any) are shown.
    /// </summary>
    /// <param name="twelveHour">Times as 7:12 AM (as the date and time is shown) instead of 07:12.</param>
    public string? CurrentText(bool twelveHour)
    {
        if (!IsOn) return null;
        var reading = WeatherService.Latest;
        if (reading != null && (!HasPlace || !reading.IsFor(Latitude!.Value, Longitude!.Value) || !reading.IsRecent)) reading = null;
        return Describe(reading, DateTime.UtcNow, twelveHour, MqttSensor.Current(SensorKind.Temperature), MqttSensor.Current(SensorKind.Humidity));
    }

    /// <summary>
    /// The chosen values of <paramref name="r"/> in the chosen units, then the sun's at <paramref name="nowUtc"/>
    /// (in this PC's time zone), e.g. "41°F · Light rain · Sunset 4:21 PM".
    /// </summary>
    /// <param name="ownCelsius">What your own sensor says now, if there's a recent reading (used when it's chosen).</param>
    /// <param name="ownHumidity">The same for the humidity.</param>
    public string? Describe(WeatherReading? r, DateTime nowUtc, bool twelveHour, double? ownCelsius = null, double? ownHumidity = null)
    {
        var parts = new List<string>();
        var temperature = !OwnTemperature ? r?.TemperatureC : ownCelsius ?? (OnlineWhenSensorQuiet ? r?.TemperatureC : null);
        if (ShowTemperature && temperature is { } t) parts.Add(WithText(TemperatureText, Temperature(t)));
        // The humidity is always right after the temperature
        if (ShowsOwnHumidity && ownHumidity is { } own) parts.Add(WithText(HumidityText, Number(own, ShowHumidityDecimals ? "0.0" : "0") + "%"));
        else if (ShowHumidity && (!OwnHumidity || OnlineWhenSensorQuiet) && r?.HumidityPercent is { } humidity) parts.Add(WithText(HumidityText, Whole(humidity) + "%"));
        if (r != null && ShowConditions && r.WeatherCode is { } code && WeatherReading.Conditions(code) is { } words) parts.Add(words);
        if (r != null && ShowFeelsLike && r.FeelsLikeC is { } feels) parts.Add("Feels like " + Temperature(feels));
        if (r != null) AddWind(parts, r);
        if (HasPlace && ShowsSun)
        {
            try { AddSun(parts, nowUtc, twelveHour); }
            catch (Exception) { /* (never stop the overlay being drawn) */ }
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    private void AddSun(List<string> parts, DateTime nowUtc, bool twelveHour)
    {
        double latitude = Latitude!.Value, longitude = Longitude!.Value;
        if (ShowSunPhase) parts.Add(Sun.Name(Sun.PhaseAt(nowUtc, latitude, longitude)));

        var zone = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        var times = Sun.TimesOn(today, zone, latitude, longitude);
        void Time(bool show, string name, DateTime? utc)
        {
            if (!show || utc is not { } when) return; // (the sun doesn't get there today: left out)
            var local = TimeZoneInfo.ConvertTimeFromUtc(when.AddSeconds(30), zone); // to the nearest minute
            parts.Add(name + " " + local.ToString(twelveHour ? "h:mm tt" : "HH:mm", CultureInfo.InvariantCulture));
        }
        Time(ShowAstronomicalDawn, "Astronomical dawn", times.AstronomicalDawn);
        Time(ShowNauticalDawn, "Nautical dawn", times.NauticalDawn);
        Time(ShowCivilDawn, "Civil dawn", times.CivilDawn);
        Time(ShowSunrise, "Sunrise", times.Sunrise);
        Time(ShowSunset, "Sunset", times.Sunset);
        Time(ShowNauticalTwilight, "Nautical twilight", times.NauticalTwilight);
        Time(ShowAstronomicalTwilight, "Astronomical twilight", times.AstronomicalTwilight);
        Time(ShowNight, "Night", times.Night);
        if (ShowDaylight)
        {
            int minutes = (int)Math.Round(times.Daylight.TotalMinutes, MidpointRounding.AwayFromZero);
            parts.Add($"Daylight {minutes / 60}h {minutes % 60:00}m");
        }
    }

    /// <summary>The wind and what follows it.</summary>
    private void AddWind(List<string> parts, WeatherReading r)
    {
        if (ShowWindSpeed && r.WindKmh is { } wind)
            parts.Add("Wind " + Speed(wind) + (ShowWindDirection && r.WindDirection is { } d ? " " + Compass(d) : ""));
        else if (ShowWindDirection && r.WindDirection is { } from)
            parts.Add("Wind from " + Compass(from));
        if (ShowWindGusts && r.GustsKmh is { } gusts) parts.Add("Gusts " + Speed(gusts));
        if (ShowCloudCover && r.CloudCoverPercent is { } clouds) parts.Add($"Clouds {Whole(clouds)}%");
        if (ShowPrecipitation && r.PrecipitationMm is { } precipitation) parts.Add("Precipitation " + Amount(precipitation));
        if (ShowRain && r.RainMm is { } rain) parts.Add("Rain " + Amount(rain));
        if (ShowShowers && r.ShowersMm is { } showers) parts.Add("Showers " + Amount(showers));
        if (ShowSnowfall && r.SnowfallCm is { } snow) parts.Add("Snowfall " + Snow(snow));
        if (ShowPressure && r.PressureHpa is { } pressure) parts.Add("Pressure " + Pressure(pressure));
        if (ShowSurfacePressure && r.SurfacePressureHpa is { } surface) parts.Add("Surface pressure " + Pressure(surface));
        if (ShowDayNight && r.IsDay is { } day) parts.Add(day ? "Day" : "Night");
    }

    private static string WithText(string text, string value) => text.Trim() is { Length: > 0 } words ? words + " " + value : value;

    private string Temperature(double celsius) => TemperatureUnit == TemperatureUnit.Fahrenheit
        ? Number(celsius * 9 / 5 + 32, ShowDecimals ? "0.0" : "0") + "°F"
        : Number(celsius, ShowDecimals ? "0.0" : "0") + "°C";

    private string Speed(double kmh) => WindSpeedUnit switch
    {
        WindSpeedUnit.MetresPerSecond => Number(kmh / 3.6, "0.0") + " m/s",
        WindSpeedUnit.MilesPerHour => Whole(kmh / 1.609344) + " mph",
        WindSpeedUnit.Knots => Whole(kmh / 1.852) + " kn",
        _ => Whole(kmh) + " km/h",
    };

    private string Amount(double mm) => PrecipitationUnit == PrecipitationUnit.Inches
        ? Number(mm / 25.4, "0.00") + " in"
        : Number(mm, "0.0") + " mm";

    private string Snow(double cm) => PrecipitationUnit == PrecipitationUnit.Inches
        ? Number(cm / 2.54, "0.0") + " in"
        : Number(cm, "0.0") + " cm";

    private string Pressure(double hpa) => PressureUnit == PressureUnit.InchesOfMercury
        ? Number(hpa * 0.02953, "0.00") + " inHg"
        : Whole(hpa) + " hPa";

    private static readonly string[] CompassPoints = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];

    /// <summary>Where the wind comes from, as one of 8 compass points.</summary>
    private static string Compass(double degrees) =>
        CompassPoints[(int)Math.Round(((degrees % 360) + 360) % 360 / 45, MidpointRounding.AwayFromZero) % 8];

    private static string Whole(double value) => Number(value, "0");

    private static string Number(double value, string format)
    {
        var text = value.ToString(format, CultureInfo.InvariantCulture);
        // A small minus rounded to nothing would read "-0"
        return text.TrimStart('-').All(c => c is '0' or '.') ? text.TrimStart('-') : text;
    }
}

/// <summary>A place found by name or postal code.</summary>
public sealed record WeatherPlace(string Name, double Latitude, double Longitude)
{
    public override string ToString() => Name;
}

/// <summary>The current weather at a place, as Open-Meteo gave it (metric units; any value can be missing).</summary>
public sealed record WeatherReading(double Latitude, double Longitude, DateTime FetchedUtc)
{
    public double? TemperatureC { get; init; }
    public double? FeelsLikeC { get; init; }
    public double? HumidityPercent { get; init; }
    public bool? IsDay { get; init; }
    /// <summary>The 15 minutes before (as are rain, showers and snowfall).</summary>
    public double? PrecipitationMm { get; init; }
    public double? RainMm { get; init; }
    public double? ShowersMm { get; init; }
    public double? SnowfallCm { get; init; }
    public int? WeatherCode { get; init; }
    public double? CloudCoverPercent { get; init; }
    public double? PressureHpa { get; init; }
    public double? SurfacePressureHpa { get; init; }
    public double? WindKmh { get; init; }
    /// <summary>Where the wind comes from, in degrees (0 = north).</summary>
    public double? WindDirection { get; init; }
    public double? GustsKmh { get; init; }

    public bool IsFor(double latitude, double longitude) => latitude == Latitude && longitude == Longitude;

    /// <summary>
    /// Recent enough to show. It's fetched every 15 minutes; when that fails for a while (no internet), the weather
    /// goes off the picture rather than staying there out of date.
    /// </summary>
    public bool IsRecent => DateTime.UtcNow - FetchedUtc < TimeSpan.FromMinutes(75);

    /// <summary>The words for a WMO weather code, as Open-Meteo uses them (null for a code it doesn't list).</summary>
    public static string? Conditions(int code) => code switch
    {
        0 => "Clear",
        1 => "Mainly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 => "Fog",
        48 => "Freezing fog",
        51 => "Light drizzle",
        53 => "Drizzle",
        55 => "Heavy drizzle",
        56 => "Light freezing drizzle",
        57 => "Freezing drizzle",
        61 => "Light rain",
        63 => "Rain",
        65 => "Heavy rain",
        66 => "Light freezing rain",
        67 => "Freezing rain",
        71 => "Light snow",
        73 => "Snow",
        75 => "Heavy snow",
        77 => "Snow grains",
        80 => "Light rain showers",
        81 => "Rain showers",
        82 => "Heavy rain showers",
        85 => "Light snow showers",
        86 => "Heavy snow showers",
        95 => "Thunderstorm",
        96 => "Thunderstorm with hail",
        97 => "Heavy thunderstorm",
        99 => "Thunderstorm with heavy hail",
        _ => null,
    };
}

/// <summary>
/// Gets the current weather from Open-Meteo (free, no account) every 15 minutes for the chosen place, and finds
/// places by name or postal code. Weather data by Open-Meteo.com (CC BY 4.0); place search based on GeoNames.
/// </summary>
public sealed class WeatherService : IDisposable
{
    public const string OpenMeteoUrl = "https://open-meteo.com/";
    public const string GeoNamesUrl = "https://www.geonames.org/";

    /// <summary>Every value Open-Meteo offers for the current weather.</summary>
    private const string CurrentFields =
        "temperature_2m,relative_humidity_2m,apparent_temperature,is_day,precipitation,rain,showers,snowfall," +
        "weather_code,cloud_cover,pressure_msl,surface_pressure,wind_speed_10m,wind_direction_10m,wind_gusts_10m";

    /// <summary>Open-Meteo works out the current weather every 15 minutes.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(15);

    private static readonly HttpClient Http = CreateClient();
    private static volatile WeatherReading? _latest;

    /// <summary>The last weather fetched (for any place: check <see cref="WeatherReading.IsFor"/>).</summary>
    public static WeatherReading? Latest => _latest;

    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private (double Latitude, double Longitude)? _place;
    private DateTime _notBeforeUtc = DateTime.MinValue;
    private int _failures;
    private Task? _loop;

    /// <summary>Raised on a background thread after each try, whether it worked or not.</summary>
    public event Action? Updated;

    /// <summary>For the app's log (on a background thread).</summary>
    public event Action<string>? Log;

    /// <summary>Why the last try didn't work, or null when it did.</summary>
    public string? LastError { get; private set; }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ReadyRTSPViewerRecorder/{Updater.CurrentVersion.ToString(3)}");
        return client;
    }

    /// <summary>
    /// The place to get the weather for, or null to stop. A new place is fetched right away; the same place again
    /// only when its weather is 15 minutes old.
    /// </summary>
    public void SetPlace(double? latitude, double? longitude)
    {
        (double, double)? place = latitude is { } lat && longitude is { } lon ? (lat, lon) : null;
        lock (_lock)
        {
            if (_place == place) return;
            _place = place;
            _failures = 0;
            _notBeforeUtc = DateTime.MinValue;
            LastError = null;
            _loop ??= Task.Run(LoopAsync);
        }
        Wake();
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* already woken */ }
    }

    private async Task LoopAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            (double Latitude, double Longitude)? place;
            DateTime due;
            lock (_lock)
            {
                place = _place;
                due = _notBeforeUtc;
            }

            var wait = Timeout.InfiniteTimeSpan;
            if (place is { } p)
            {
                if (_latest is { } latest && latest.IsFor(p.Latitude, p.Longitude) && latest.FetchedUtc + Every > due)
                    due = latest.FetchedUtc + Every;
                var now = DateTime.UtcNow;
                if (due <= now)
                {
                    await FetchAsync(p.Latitude, p.Longitude, token).ConfigureAwait(false);
                    continue;
                }
                wait = due - now;
            }

            try { await _wake.WaitAsync(wait, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task FetchAsync(double latitude, double longitude, CancellationToken token)
    {
        try
        {
            _latest = await GetCurrentAsync(latitude, longitude, token).ConfigureAwait(false);
            bool recovered;
            lock (_lock)
            {
                recovered = _failures > 0;
                _failures = 0;
                _notBeforeUtc = DateTime.MinValue;
                LastError = null;
            }
            if (recovered) Log?.Invoke("Weather: getting it again.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            int failures;
            string why = Describe(ex);
            lock (_lock)
            {
                failures = ++_failures;
                // Soon after the first failure (a moment without internet), then less often.
                _notBeforeUtc = DateTime.UtcNow + (failures == 1 ? TimeSpan.FromMinutes(1)
                    : failures <= 3 ? TimeSpan.FromMinutes(5) : Every);
                LastError = why;
            }
            if (failures == 1) Log?.Invoke($"Weather: couldn't get it ({why}); trying again shortly.");
        }
        Updated?.Invoke();
    }

    /// <summary>The current weather at a place.</summary>
    public static async Task<WeatherReading> GetCurrentAsync(double latitude, double longitude, CancellationToken token)
    {
        var url = "https://api.open-meteo.com/v1/forecast?latitude=" + Coordinate(latitude) +
                  "&longitude=" + Coordinate(longitude) + "&current=" + CurrentFields;
        using var json = await GetJsonAsync(url, token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("current", out var current) || current.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("the answer had no current weather");

        double? Value(string name) =>
            current.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

        return new WeatherReading(latitude, longitude, DateTime.UtcNow)
        {
            TemperatureC = Value("temperature_2m"),
            HumidityPercent = Value("relative_humidity_2m"),
            FeelsLikeC = Value("apparent_temperature"),
            IsDay = Value("is_day") is { } day ? day >= 0.5 : null,
            PrecipitationMm = Value("precipitation"),
            RainMm = Value("rain"),
            ShowersMm = Value("showers"),
            SnowfallCm = Value("snowfall"),
            WeatherCode = Value("weather_code") is { } code ? (int)Math.Round(code) : null,
            CloudCoverPercent = Value("cloud_cover"),
            PressureHpa = Value("pressure_msl"),
            SurfacePressureHpa = Value("surface_pressure"),
            WindKmh = Value("wind_speed_10m"),
            WindDirection = Value("wind_direction_10m"),
            GustsKmh = Value("wind_gusts_10m"),
        };
    }

    /// <summary>
    /// Places matching a name or postal code (a state or country can follow a comma: "Springfield, Illinois"),
    /// best first.
    /// </summary>
    public static async Task<IReadOnlyList<WeatherPlace>> FindPlacesAsync(string search, CancellationToken token)
    {
        var url = "https://geocoding-api.open-meteo.com/v1/search?count=10&language=en&format=json&name=" +
                  Uri.EscapeDataString(search.Trim());
        using var json = await GetJsonAsync(url, token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return [];

        var found = new List<(string Name, string Admin1, string Admin2, string Country, double Lat, double Lon)>();
        foreach (var r in results.EnumerateArray())
        {
            if (!r.TryGetProperty("latitude", out var lat) || lat.ValueKind != JsonValueKind.Number ||
                !r.TryGetProperty("longitude", out var lon) || lon.ValueKind != JsonValueKind.Number) continue;
            found.Add((Text(r, "name"), Text(r, "admin1"), Text(r, "admin2"), Text(r, "country"), lat.GetDouble(), lon.GetDouble()));
        }

        // "Name, state, country"; the county too where two would otherwise read the same.
        var names = found.Select(f => Join(f.Name, f.Admin1 == f.Name ? "" : f.Admin1, f.Country)).ToList();
        var places = new List<WeatherPlace>();
        for (int i = 0; i < found.Count; i++)
        {
            var f = found[i];
            var name = names.Count(n => n == names[i]) > 1 && f.Admin2.Length > 0
                ? Join(f.Name, f.Admin2, f.Admin1 == f.Name ? "" : f.Admin1, f.Country)
                : names[i];
            places.Add(new WeatherPlace(name, f.Lat, f.Lon));
        }
        return places;

        static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? "" : "";
        static string Join(params string[] parts) => string.Join(", ", parts.Where(p => p.Length > 0));
    }

    private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
    {
        using var response = await Http.GetAsync(url, token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? reason = null;
            try
            {
                using var error = JsonDocument.Parse(body);
                if (error.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String) reason = r.GetString();
            }
            catch (JsonException) { /* not JSON */ }
            throw new HttpRequestException(reason ?? $"the weather service answered {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        return JsonDocument.Parse(body);
    }

    private static string Coordinate(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

    /// <summary>Why it didn't work, in a few words.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => "no answer from the weather service",
        HttpRequestException { InnerException: System.Net.Sockets.SocketException } => "no connection to the weather service",
        JsonException => "the weather service's answer couldn't be read",
        _ => ex.Message,
    };

    public void Dispose()
    {
        _stop.Cancel();
        Updated = null;
        Log = null;
    }
}
