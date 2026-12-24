using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace RtspRecorder.Services;

public enum OverlayPosition
{
    TopLeft,
    TopCenter,
    TopRight,
    MiddleLeft,
    Center,
    MiddleRight,
    BottomLeft,
    BottomCenter,
    BottomRight,
}

/// <summary>How the lines of one block line up with each other.</summary>
public enum OverlayAlign
{
    Left,
    Center,
    Right,
}

public enum OverlayEncoder
{
    /// <summary>The graphics card's H.264 encoder if there is one that works, otherwise x264.</summary>
    Auto,
    /// <summary>Always x264 on the CPU.</summary>
    Software,
}

/// <summary>Base for settings objects that the overlay tab binds to.</summary>
public abstract class ObservableSettings : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// One block of text drawn on the video: where it goes and how it looks. Sizes are pixels on a 1080-line picture,
/// so the text covers the same share of the picture whatever the camera's resolution.
/// </summary>
public abstract class OverlayItem : ObservableSettings
{
    private bool _enabled;
    private OverlayPosition _position;
    private OverlayAlign _align;
    private string _fontFamily = "Segoe UI";
    private bool _bold;
    private double _size = 36;
    private string _color = "#FFFFFF";
    private string _outlineColor = "#000000";
    private int _outlineWidth = 2, _outlineWhenOn = 2;
    private bool _background;
    private string _backgroundColor = "#000000";
    private int _backgroundOpacity = 50, _backgroundTopBottom = 2, _backgroundSides = 6;
    private double? _x;
    private double? _y;

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    public OverlayPosition Position
    {
        get => _position;
        set
        {
            if (!Set(ref _position, value)) return;
            OnPropertyChanged(nameof(PositionIndex));
            RaisePlaceChanged();
        }
    }

    /// <summary>
    /// Fine position across the picture: 0 = against the left edge, 1 = against the right edge. Which side of the
    /// text sits there follows <see cref="Position"/> (its left side for the left column, its middle for the centre,
    /// its right side for the right). Null = the preset spot for <see cref="Position"/>.
    /// </summary>
    public double? X
    {
        get => _x;
        set { if (Set(ref _x, value is { } v ? Math.Clamp(v, 0, 1) : null)) RaisePlaceChanged(); }
    }

    /// <summary>Fine position down the picture: 0 = against the top, 1 = against the bottom. Null = the preset spot.</summary>
    public double? Y
    {
        get => _y;
        set { if (Set(ref _y, value is { } v ? Math.Clamp(v, 0, 1) : null)) RaisePlaceChanged(); }
    }

    [JsonIgnore] public double EffectiveX => _x ?? DefaultX(Position);
    [JsonIgnore] public double EffectiveY => _y ?? DefaultY(Position);

    /// <summary>The sliders on the Overlay card, in percent.</summary>
    [JsonIgnore] public double XPercent { get => Math.Round(EffectiveX * 100, 2); set => X = value / 100; }
    [JsonIgnore] public double YPercent { get => Math.Round(EffectiveY * 100, 2); set => Y = value / 100; }
    [JsonIgnore] public string XText => $"{EffectiveX * 100:0.0} %";
    [JsonIgnore] public string YText => $"{EffectiveY * 100:0.0} %";
    [JsonIgnore] public bool IsMoved => _x != null || _y != null;

    /// <summary>The preset spots keep a small gap to the edge: 2 % of the picture height (on a 16:9 picture).</summary>
    public static double DefaultX(OverlayPosition p) => ((int)p % 3) switch { 0 => 0.01125, 1 => 0.5, _ => 0.98875 };
    public static double DefaultY(OverlayPosition p) => ((int)p / 3) switch { 0 => 0.02, 1 => 0.5, _ => 0.98 };

    /// <summary>Back to the preset spot of <see cref="Position"/>.</summary>
    public void ResetPlace()
    {
        X = null;
        Y = null;
    }

    private void RaisePlaceChanged()
    {
        OnPropertyChanged(nameof(EffectiveX));
        OnPropertyChanged(nameof(EffectiveY));
        OnPropertyChanged(nameof(XPercent));
        OnPropertyChanged(nameof(YPercent));
        OnPropertyChanged(nameof(XText));
        OnPropertyChanged(nameof(YText));
        OnPropertyChanged(nameof(IsMoved));
    }

    public OverlayAlign Align
    {
        get => _align;
        set { if (Set(ref _align, value)) OnPropertyChanged(nameof(AlignIndex)); }
    }

    public string FontFamily
    {
        get => _fontFamily;
        set => Set(ref _fontFamily, string.IsNullOrWhiteSpace(value) ? "Segoe UI" : value.Trim());
    }

    public bool Bold { get => _bold; set => Set(ref _bold, value); }

    /// <summary>Font size in pixels at 1080p.</summary>
    public double Size
    {
        get => _size;
        set { if (Set(ref _size, Math.Clamp(Math.Round(value), 8, 200))) OnPropertyChanged(nameof(SizeText)); }
    }

    public string Color { get => _color; set => Set(ref _color, NormalizeColor(value, "#FFFFFF")); }

    public string OutlineColor { get => _outlineColor; set => Set(ref _outlineColor, NormalizeColor(value, "#000000")); }

    /// <summary>Outline thickness in pixels of the recorded picture (0 = none).</summary>
    public int OutlineWidth
    {
        get => _outlineWidth;
        set
        {
            if (!Set(ref _outlineWidth, Math.Clamp(value, 0, 10))) return;
            if (_outlineWidth > 0) _outlineWhenOn = _outlineWidth;
            OnPropertyChanged(nameof(HasOutline));
            OnPropertyChanged(nameof(OutlineThickness));
            OnPropertyChanged(nameof(OutlineText));
        }
    }

    /// <summary>The outline's switch on the Overlay card. Turned on again, it's as thick as it was.</summary>
    [JsonIgnore]
    public bool HasOutline
    {
        get => OutlineWidth > 0;
        set { if (value != HasOutline) OutlineWidth = value ? _outlineWhenOn : 0; }
    }

    /// <summary>The outline's slider on the Overlay card, 1 to 10 (only the switch turns the outline off or on).</summary>
    [JsonIgnore]
    public int OutlineThickness
    {
        get => _outlineWhenOn;
        set
        {
            _outlineWhenOn = Math.Clamp(value, 1, 10);
            if (HasOutline) OutlineWidth = _outlineWhenOn;
        }
    }

    /// <summary>What the outline is around, for its switch on the Overlay card.</summary>
    [JsonIgnore] public abstract string OutlineLabel { get; }

    /// <summary>A box in <see cref="BackgroundColor"/> behind the whole block.</summary>
    public bool Background { get => _background; set => Set(ref _background, value); }

    public string BackgroundColor { get => _backgroundColor; set => Set(ref _backgroundColor, NormalizeColor(value, "#000000")); }

    /// <summary>How solid the background is, in percent: 0 = clear, 100 = nothing of the picture shows through.</summary>
    public int BackgroundOpacity
    {
        get => _backgroundOpacity;
        set { if (Set(ref _backgroundOpacity, Math.Clamp(value, 0, 100))) OnPropertyChanged(nameof(BackgroundOpacityText)); }
    }

    /// <summary>How far the background reaches above and below the text (and its outline), in pixels at 1080p.</summary>
    public int BackgroundTopBottom
    {
        get => _backgroundTopBottom;
        set { if (Set(ref _backgroundTopBottom, Math.Clamp(value, 0, 100))) OnPropertyChanged(nameof(BackgroundTopBottomText)); }
    }

    /// <summary>How far the background reaches past the text (and its outline) on the left and right, in pixels at 1080p.</summary>
    public int BackgroundSides
    {
        get => _backgroundSides;
        set { if (Set(ref _backgroundSides, Math.Clamp(value, 0, 100))) OnPropertyChanged(nameof(BackgroundSidesText)); }
    }

    [JsonIgnore] public string BackgroundTopBottomText => $"{BackgroundTopBottom} px";
    [JsonIgnore] public string BackgroundSidesText => $"{BackgroundSides} px";
    [JsonIgnore] public string BackgroundOpacityText => $"{BackgroundOpacity} %";
    [JsonIgnore] public bool HasBackground => Background && BackgroundOpacity > 0;

    /// <summary>What the background is behind, for its switch on the Overlay card.</summary>
    [JsonIgnore] public abstract string BackgroundLabel { get; }

    /// <summary>How far the background reaches above and below the letters, in pixels at 1080p (0 without one).</summary>
    [JsonIgnore] public double BackgroundReach => HasBackground ? OutlineWidth + BackgroundTopBottom : 0;

    /// <summary>
    /// The room the block takes around its letters, in whole pixels of a picture <paramref name="pictureHeight"/>
    /// lines high: the outline, and the background past it. X is on the left and right, Y above and below.
    /// </summary>
    public (int X, int Y) MarginPixels(double pictureHeight)
    {
        if (!HasBackground) return (OutlineWidth, OutlineWidth);
        int Past(int size) => OutlineWidth + (int)Math.Round(size * pictureHeight / 1080, MidpointRounding.AwayFromZero);
        return (Past(BackgroundSides), Past(BackgroundTopBottom));
    }

    /// <summary>The background as drawtext options (none without one).</summary>
    public IReadOnlyList<(string Name, string Value)> FfmpegBackground(double pictureHeight)
    {
        if (!HasBackground) return [];
        var (x, y) = MarginPixels(pictureHeight);
        return
        [
            ("box", "1"),
            ("boxcolor", $"0x{BackgroundColor.TrimStart('#')}@{(BackgroundOpacity / 100.0).ToString("0.##", CultureInfo.InvariantCulture)}"),
            ("boxborderw", string.Create(CultureInfo.InvariantCulture, $"{y}|{x}")), // (top and bottom | left and right)
        ];
    }

    /// <summary>The position list on the Overlay card. Choosing a position there also undoes any fine-tuning.</summary>
    [JsonIgnore]
    public int PositionIndex
    {
        get => (int)Position;
        set
        {
            Position = (OverlayPosition)Math.Clamp(value, 0, 8);
            ResetPlace();
        }
    }
    [JsonIgnore] public int AlignIndex { get => (int)Align; set => Align = (OverlayAlign)Math.Clamp(value, 0, 2); }
    [JsonIgnore] public string SizeText => $"{Size:0} px";
    [JsonIgnore] public string OutlineText => $"{OutlineThickness} px";

    /// <summary>The lines as they read at <paramref name="now"/> (for the live picture).</summary>
    public abstract IReadOnlyList<string> PreviewLines(DateTime now);

    /// <summary>The same lines for FFmpeg's drawtext: your text escaped, the clock as %{localtime} expansions.</summary>
    public abstract IReadOnlyList<string> FfmpegLines();

    /// <summary>Lines to leave room for when two blocks share a spot (can be more than are shown right now).</summary>
    public virtual int LayoutLineCount() => PreviewLines(DateTime.Now).Count;

    /// <summary>On and with something to show.</summary>
    [JsonIgnore] public bool IsShown => Enabled && PreviewLines(DateTime.Now).Count > 0;

    public static string NormalizeColor(string? value, string fallback)
    {
        var hex = (value ?? "").Trim().TrimStart('#');
        if (hex.Length == 8) hex = hex[2..]; // #AARRGGBB: transparency isn't supported, keep the colour
        return hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)
            ? "#" + hex.ToUpperInvariant()
            : fallback;
    }

    /// <summary>Escapes text for drawtext: a backslash or % would otherwise start an escape or an expansion.</summary>
    protected static string EscapeForDrawtext(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%");
}

public sealed class TimestampOverlay : OverlayItem, IJsonOnDeserialized
{
    private string? _parts;
    private WeatherOptions _weather = new();

    public override string BackgroundLabel => "Background behind the date, time and weather";
    public override string OutlineLabel => "Outline around the date, time and weather";

    /// <summary>Between the time and the weather when they share a line.</summary>
    private const string WeatherGap = "   ";

    public TimestampOverlay()
    {
        Position = OverlayPosition.TopLeft;
        _weather.PropertyChanged += OnWeatherChanged;
    }

    /// <summary>The current weather, shown with the date and time (in the same font, size and colours).</summary>
    public WeatherOptions Weather
    {
        get => _weather;
        set
        {
            _weather.PropertyChanged -= OnWeatherChanged;
            _weather = value ?? new WeatherOptions();
            _weather.PropertyChanged += OnWeatherChanged;
            OnPropertyChanged();
        }
    }

    private void OnWeatherChanged(object? sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(Weather));

    /// <summary>The parts of the date and time, in the order they appear (see <see cref="ClockFormat"/>).</summary>
    public string Parts
    {
        get => _parts ?? ClockFormat.Default;
        set
        {
            var parts = ClockFormat.Normalize(value);
            if (parts == _parts) return;
            _parts = parts;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TwelveHour));
        }
    }

    // Settings from before 1.16, when a format was picked from a list: only read, and carried on with.
    [JsonPropertyName("Format"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimestampFormat? OldFormat { get => null; set => _oldFormat = value; }

    [JsonPropertyName("TwoLines"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? OldTwoLines { get => null; set => _oldTwoLines = value; }

    [JsonPropertyName("HourWithoutZero"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? OldHourWithoutZero { get => null; set => _oldHourWithoutZero = value; }

    [JsonPropertyName("DateSeparator"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OldDateSeparator { get => null; set => _oldDateSeparator = value; }

    private TimestampFormat? _oldFormat;
    private bool? _oldTwoLines, _oldHourWithoutZero;
    private string? _oldDateSeparator;

    /// <summary>The settings have been read: older ones become a format.</summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (_parts != null) _parts = ClockFormat.WithDateSeparator(_parts, _oldDateSeparator);
        else if (_oldFormat is { } format) _parts = ClockFormat.FromOld(format, _oldHourWithoutZero ?? false, _oldTwoLines ?? false);
    }

    public override IReadOnlyList<string> PreviewLines(DateTime now) =>
        WithWeather(ClockLines(now), Weather.CurrentText(TwelveHour), Weather.Side);

    public override IReadOnlyList<string> FfmpegLines() =>
        WithWeather(ClockFfmpegLines(), WeatherFfmpegText(), Weather.Side);

    /// <summary>A line for the weather above or below the time is counted even before the weather has come in.</summary>
    public override int LayoutLineCount() =>
        ClockLines(DateTime.Now).Count + (Weather.IsOn && Weather.Side is WeatherSide.Below or WeatherSide.Above ? 1 : 0);

    /// <summary>The clock reads 02:05 PM, so the sun's times do too.</summary>
    [JsonIgnore] public bool TwelveHour => ClockFormat.IsTwelveHour(Parts);

    /// <summary>The date and time alone.</summary>
    public IReadOnlyList<string> ClockLines(DateTime now) => ClockFormat.Lines(Parts, now);

    /// <summary>The date and time alone, for FFmpeg.</summary>
    public IReadOnlyList<string> ClockFfmpegLines() => ClockFormat.FfmpegLines(Parts, DateTime.Now);

    /// <summary>The weather line for FFmpeg (escaped), or null when there's none to show.</summary>
    public string? WeatherFfmpegText() => Weather.CurrentText(TwelveHour) is { } text ? EscapeForDrawtext(text) : null;

    /// <summary>
    /// Puts the weather next to the time: at the end or start of the time's line (the last line), or on a line of
    /// its own below or above the date and time.
    /// </summary>
    public static IReadOnlyList<string> WithWeather(IReadOnlyList<string> clock, string? weather, WeatherSide side)
    {
        if (string.IsNullOrEmpty(weather) || clock.Count == 0) return clock;
        var lines = clock.ToList();
        switch (side)
        {
            case WeatherSide.Left:
                lines[^1] = weather + WeatherGap + lines[^1];
                break;
            case WeatherSide.Below:
                lines.Add(weather);
                break;
            case WeatherSide.Above:
                lines.Insert(0, weather);
                break;
            default:
                lines[^1] += WeatherGap + weather;
                break;
        }
        return lines;
    }
}

public sealed class TextOverlay : OverlayItem
{
    private int _lineCount = 1;
    private string _line1 = "Camera 1";
    private string _line2 = "";
    private string _line3 = "";

    public TextOverlay()
    {
        Position = OverlayPosition.BottomLeft;
    }

    public override string BackgroundLabel => "Background behind the text";
    public override string OutlineLabel => "Outline around the text";

    public int LineCount
    {
        get => _lineCount;
        set
        {
            if (!Set(ref _lineCount, Math.Clamp(value, 1, 3))) return;
            OnPropertyChanged(nameof(LineCountIndex));
            OnPropertyChanged(nameof(ShowLine2));
            OnPropertyChanged(nameof(ShowLine3));
        }
    }

    public string Line1 { get => _line1; set => Set(ref _line1, OneLine(value)); }
    public string Line2 { get => _line2; set => Set(ref _line2, OneLine(value)); }
    public string Line3 { get => _line3; set => Set(ref _line3, OneLine(value)); }

    [JsonIgnore] public int LineCountIndex { get => LineCount - 1; set => LineCount = value + 1; }
    [JsonIgnore] public bool ShowLine2 => LineCount >= 2;
    [JsonIgnore] public bool ShowLine3 => LineCount >= 3;

    public override IReadOnlyList<string> PreviewLines(DateTime now)
    {
        var lines = new List<string> { Line1, Line2, Line3 }.Take(LineCount).ToList();
        // Empty lines at the end would only push the text away from the edge.
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    public override IReadOnlyList<string> FfmpegLines() => PreviewLines(DateTime.Now).Select(EscapeForDrawtext).ToList();

    private static string OneLine(string? value) => (value ?? "").Replace("\r", " ").Replace("\n", " ");
}

/// <summary>Date/time and text drawn onto the video.</summary>
public sealed class OverlaySettings : ObservableSettings
{
    private TimestampOverlay _timestamp = new();
    private TextOverlay _text = new();
    private bool _burnIntoRecordings = true;
    private bool _showOnLive = true;
    private OverlayEncoder _encoder;

    public OverlaySettings()
    {
        _timestamp.PropertyChanged += OnItemChanged;
        _text.PropertyChanged += OnItemChanged;
    }

    /// <summary>Raised when anything in the overlay settings changes.</summary>
    public event Action? Changed;

    public TimestampOverlay Timestamp
    {
        get => _timestamp;
        set
        {
            _timestamp.PropertyChanged -= OnItemChanged;
            _timestamp = value ?? new TimestampOverlay();
            _timestamp.PropertyChanged += OnItemChanged;
        }
    }

    public TextOverlay Text
    {
        get => _text;
        set
        {
            _text.PropertyChanged -= OnItemChanged;
            _text = value ?? new TextOverlay();
            _text.PropertyChanged += OnItemChanged;
        }
    }

    public bool BurnIntoRecordings { get => _burnIntoRecordings; set { if (Set(ref _burnIntoRecordings, value)) Changed?.Invoke(); } }

    public bool ShowOnLive { get => _showOnLive; set { if (Set(ref _showOnLive, value)) Changed?.Invoke(); } }

    public OverlayEncoder Encoder
    {
        get => _encoder;
        set
        {
            if (!Set(ref _encoder, value)) return;
            OnPropertyChanged(nameof(EncoderIndex));
            Changed?.Invoke();
        }
    }

    [JsonIgnore] public int EncoderIndex { get => (int)Encoder; set => Encoder = (OverlayEncoder)Math.Clamp(value, 0, 1); }

    /// <summary>The blocks to draw, date/time first (it goes above the text when both share a corner).</summary>
    [JsonIgnore]
    public IReadOnlyList<OverlayItem> ShownItems =>
        new OverlayItem[] { Timestamp, Text }.Where(i => i.IsShown).ToList();

    /// <summary>Recordings will get the overlay (and so are re-encoded instead of copied).</summary>
    [JsonIgnore] public bool AppliesToRecordings => BurnIntoRecordings && ShownItems.Count > 0;

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e) => Changed?.Invoke();
}
