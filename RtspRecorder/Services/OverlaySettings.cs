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

public enum TimestampFormat
{
    YearMonthDay,     // 2026-11-28 14:05:09
    DayMonthYear,     // 28/11/2026 14:05:09
    MonthDayYear12h,  // 11/28/2026 02:05:09 PM (or 2:05:09 PM, see TimestampOverlay.HourWithoutZero)
    WeekdayDate,      // Sat 28 Nov 2026 14:05:09
    TimeOnly,         // 14:05:09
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
    private int _outlineWidth = 2;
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
        set { if (Set(ref _outlineWidth, Math.Clamp(value, 0, 10))) OnPropertyChanged(nameof(OutlineText)); }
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
    [JsonIgnore] public string OutlineText => OutlineWidth == 0 ? "None" : $"{OutlineWidth} px";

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

public sealed class TimestampOverlay : OverlayItem
{
    private TimestampFormat _format;
    private bool _twoLines;
    private bool _hourWithoutZero;
    private WeatherOptions _weather = new();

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

    public TimestampFormat Format
    {
        get => _format;
        set
        {
            if (!Set(ref _format, value)) return;
            OnPropertyChanged(nameof(FormatIndex));
            OnPropertyChanged(nameof(HasDate));
            OnPropertyChanged(nameof(TwelveHour));
        }
    }

    /// <summary>The format includes a date (so it can go on its own line).</summary>
    [JsonIgnore] public bool HasDate => Format != TimestampFormat.TimeOnly;

    /// <summary>Date on one line and the time below it.</summary>
    public bool TwoLines
    {
        get => _twoLines;
        set { if (Set(ref _twoLines, value)) OnPropertyChanged(nameof(LinesIndex)); }
    }

    /// <summary>12-hour time without the hour's leading zero: 2:05:09 PM rather than 02:05:09 PM.</summary>
    public bool HourWithoutZero
    {
        get => _hourWithoutZero;
        set => Set(ref _hourWithoutZero, value);
    }

    [JsonIgnore] public int FormatIndex { get => (int)Format; set => Format = (TimestampFormat)Math.Clamp(value, 0, 4); }
    [JsonIgnore] public int LinesIndex { get => TwoLines ? 1 : 0; set => TwoLines = value == 1; }

    /// <summary>Example of each format, in the order of <see cref="TimestampFormat"/>.</summary>
    public static IReadOnlyList<string> FormatExamples(DateTime now) =>
        Enum.GetValues<TimestampFormat>().Select(f =>
        {
            var (date, time, _, _) = Pattern(f, hourWithoutZero: false);
            var c = CultureInfo.InvariantCulture;
            return date.Length == 0 ? now.ToString(time, c) : now.ToString(date, c) + " " + now.ToString(time, c);
        }).ToList();

    public override IReadOnlyList<string> PreviewLines(DateTime now) =>
        WithWeather(ClockLines(now), Weather.CurrentText(TwelveHour), Weather.Side);

    public override IReadOnlyList<string> FfmpegLines() =>
        WithWeather(ClockFfmpegLines(), WeatherFfmpegText(), Weather.Side);

    /// <summary>A line for the weather above or below the time is counted even before the weather has come in.</summary>
    public override int LayoutLineCount() =>
        ClockLines(DateTime.Now).Count + (Weather.IsOn && Weather.Side is WeatherSide.Below or WeatherSide.Above ? 1 : 0);

    /// <summary>The clock reads 02:05 PM, so the sun's times do too.</summary>
    [JsonIgnore] public bool TwelveHour => Format == TimestampFormat.MonthDayYear12h;

    /// <summary>The date and time alone.</summary>
    public IReadOnlyList<string> ClockLines(DateTime now)
    {
        var (date, time, _, _) = Pattern(Format, HourWithoutZero);
        var c = CultureInfo.InvariantCulture;
        if (date.Length == 0) return [now.ToString(time, c)];
        return TwoLines
            ? [now.ToString(date, c), now.ToString(time, c)]
            : [now.ToString(date, c) + " " + now.ToString(time, c)];
    }

    /// <summary>The date and time alone, for FFmpeg.</summary>
    public IReadOnlyList<string> ClockFfmpegLines()
    {
        var (_, _, date, time) = Pattern(Format, HourWithoutZero);
        if (date.Length == 0) return [Clock(time)];
        return TwoLines ? [Clock(date), Clock(time)] : [Clock(date + " " + time)];

        // Inside %{...} a colon separates arguments, so the ones in the format are escaped.
        static string Clock(string strftime) => "%{localtime:" + strftime.Replace(":", "\\:") + "}";
    }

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

    // .NET patterns use the invariant culture so they match FFmpeg's strftime (C locale: English names, AM/PM).
    // %#I is the hour without its leading zero in Windows' strftime, which FFmpeg's drawtext uses.
    private static (string NetDate, string NetTime, string StrfDate, string StrfTime) Pattern(TimestampFormat f, bool hourWithoutZero) => f switch
    {
        TimestampFormat.DayMonthYear => ("dd/MM/yyyy", "HH:mm:ss", "%d/%m/%Y", "%H:%M:%S"),
        TimestampFormat.MonthDayYear12h when hourWithoutZero => ("MM/dd/yyyy", "h:mm:ss tt", "%m/%d/%Y", "%#I:%M:%S %p"),
        TimestampFormat.MonthDayYear12h => ("MM/dd/yyyy", "hh:mm:ss tt", "%m/%d/%Y", "%I:%M:%S %p"),
        TimestampFormat.WeekdayDate => ("ddd dd MMM yyyy", "HH:mm:ss", "%a %d %b %Y", "%H:%M:%S"),
        TimestampFormat.TimeOnly => ("", "HH:mm:ss", "", "%H:%M:%S"),
        _ => ("yyyy-MM-dd", "HH:mm:ss", "%Y-%m-%d", "%H:%M:%S"),
    };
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
