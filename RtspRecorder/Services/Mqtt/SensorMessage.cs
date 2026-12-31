using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services.Mqtt;

/// <summary>
/// Reads a number from a sensor's message: the message itself (41.2, or "41.2 °F"), or a value named in it
/// ({"temperature": 41.2, "humidity": 60}; one inside another is written as outside.temperature).
/// Without a name, it's the value that's plainly the temperature, or the humidity.
/// </summary>
public static partial class SensorMessage
{
    /// <summary>The value, or null and why there's none (for the settings; it never has the message in it).</summary>
    public static (double? Value, string? Problem) Read(ReadOnlySpan<byte> payload, string? field, SensorKind kind = SensorKind.Temperature)
    {
        field = field?.Trim() ?? "";
        var text = Encoding.UTF8.GetString(payload).Trim().Trim('\uFEFF');
        if (text.Length == 0) return (null, "the last message was empty");
        if (IsNoValue(text)) return (null, "the sensor says it has no value right now");

        if (text[0] is '{' or '[')
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                return Read(json.RootElement, field, kind);
            }
            catch (JsonException)
            {
                return (null, "the last message couldn't be read");
            }
        }
        if (Number(text) is { } plain) return (plain, null); // (a value's name isn't needed then)
        return (null, "the last message isn't a number");
    }

    private static (double?, string?) Read(JsonElement root, string field, SensorKind kind)
    {
        if (field.Length > 0)
        {
            if (Find(root, field) is not { } found)
            {
                var others = Names(root, kind);
                return (null, $"the messages have no value called {field}" +
                              (others.Count > 0 ? $" (they have {List(others)})" : ""));
            }
            if (found.ValueKind == JsonValueKind.Null || (found.ValueKind == JsonValueKind.String && IsNoValue(found.GetString()!)))
                return (null, "the sensor says it has no value right now");
            return Number(found) is { } value ? (value, null) : (null, $"the value {field} isn't a number");
        }

        // No name given: the one that's plainly it
        var (noun, several) = kind == SensorKind.Humidity ? ("humidity", "humidities") : ("temperature", "temperatures");
        var names = Names(root, kind);
        var only = names.Count == 1 ? names[0]
            : names.FirstOrDefault(n => n.Equals(noun, StringComparison.OrdinalIgnoreCase));
        if (only != null && Find(root, only) is { } one && Number(one) is { } number) return (number, null);
        return (null, names.Count == 0
            ? $"the messages have several values: type the name of the {noun}'s"
            : $"the messages have several {several}: type the name of one ({List(names)})");
    }

    private static string List(List<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? "…" : "");

    /// <summary>The value at a name; names inside each other are separated by dots, and a list's items are numbers (0, 1…).</summary>
    public static JsonElement? Find(JsonElement element, string path)
    {
        if (path.Length == 0) return element;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var comparison in (StringComparison[])[StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase])
            {
                foreach (var property in element.EnumerateObject())
                {
                    // (a name can have a dot of its own, so the whole name is compared rather than the path split)
                    if (property.Name.Length == 0 || !path.StartsWith(property.Name, comparison)) continue;
                    if (path.Length == property.Name.Length) return property.Value;
                    if (path[property.Name.Length] == '.' && Find(property.Value, path[(property.Name.Length + 1)..]) is { } inside)
                        return inside;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int dot = path.IndexOf('.');
            if (int.TryParse(dot < 0 ? path : path[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                && index < element.GetArrayLength())
                return Find(element[index], dot < 0 ? "" : path[(dot + 1)..]);
        }
        return null;
    }

    /// <summary>The names of the values that look like temperatures (not a lamp's color temperature, a setting or a unit), or humidities.</summary>
    public static List<string> Names(JsonElement root, SensorKind kind)
    {
        var names = new List<string>();
        Walk(root, "", 0);
        return names;

        void Walk(JsonElement element, string path, int depth)
        {
            if (depth > 6 || names.Count >= 50) return;
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    var name = path.Length > 0 ? path + "." + property.Name : property.Name;
                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Walk(property.Value, name, depth + 1);
                    else if (IsNameOf(property.Name, kind) && Number(property.Value) != null) names.Add(name);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (index >= 20) break;
                    Walk(item, path.Length > 0 ? $"{path}.{index}" : index.ToString(CultureInfo.InvariantCulture), depth + 1);
                    index++;
                }
            }
        }
    }

    /// <summary>
    /// temperature, outsideTemp, temp1, temperature_F, tempinf…, but not color_temp, tempUnit or a setting; or
    /// humidity, outdoor_hum, RH1…
    /// </summary>
    public static bool IsNameOf(string name, SensorKind kind)
    {
        var words = Words(name);
        if (words.Any(OtherWords.Contains)) return false;
        if (kind == SensorKind.Humidity)
            return words.Any(w => w is "hum" or "rh" || w.Contains("humidity", StringComparison.Ordinal))
                   && !words.Any(w => w is "absolute" or "abs" or "soil" or "deficit"); // (grams of water, not percent; the ground)
        return words.Any(w => w is "temp" or "temps" or "tempf" or "tempc" or "tempin" or "tempout" or "tempinf" or "tempoutf"
                                  || w.StartsWith("temperature", StringComparison.Ordinal) || w.EndsWith("temp", StringComparison.Ordinal));
    }

    // What a value about a temperature (or humidity) is when it isn't the reading itself
    private static readonly HashSet<string> OtherWords =
    [
        "color", "colour", "calibration", "offset", "setpoint", "set", "target", "unit", "units", "alarm", "warning",
        "precision", "limit", "min", "max", "comp", "compensation", "template", "threshold", "trend",
    ];

    /// <summary>The words in a name, in small letters: outsideTemp_F is outside, temp and f.</summary>
    private static List<string> Words(string name) => [.. NameWords().Matches(name).Select(m => m.Value.ToLowerInvariant())];

    /// <summary>°F or °C, as the end of a value's name says (temperature_F, tempC); null when it doesn't.</summary>
    public static TemperatureUnit? UnitOfName(string name)
    {
        var words = Words(name);
        if (words.Count == 0) return null;
        return words[^1] switch
        {
            "f" or "fahrenheit" or "tempf" or "tempinf" or "tempoutf" or "temperaturef" => TemperatureUnit.Fahrenheit,
            "c" or "celsius" or "tempc" or "temperaturec" => TemperatureUnit.Celsius,
            _ => null,
        };
    }

    /// <summary>The unit in words such as °F, "F" or fahrenheit; null for anything else.</summary>
    public static TemperatureUnit? UnitOf(string? text) =>
        text?.Trim().Trim('"').TrimStart('°', 'º').Trim().ToLowerInvariant() switch
        {
            "f" or "℉" or "fahrenheit" => TemperatureUnit.Fahrenheit,
            "c" or "℃" or "celsius" => TemperatureUnit.Celsius,
            _ => null,
        };

    public static double? Number(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetDouble(out double value) && double.IsFinite(value) => value,
        JsonValueKind.String => Number(element.GetString() ?? ""),
        _ => null,
    };

    /// <summary>A number, which a unit can follow: 41.2, -3, "41.2 °F", "60%".</summary>
    public static double? Number(string text)
    {
        var match = PlainNumber().Match(text.Trim().Trim('"').Trim());
        return match.Success && double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
               && double.IsFinite(value) ? value : null;
    }

    private static bool IsNoValue(string text) =>
        text.Trim().Trim('"').ToLowerInvariant() is "" or "unavailable" or "unknown" or "none" or "null" or "nan" or "offline";

    [GeneratedRegex(@"^(?<number>[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)\s*(?:[°º]\s*[CF]?|[℃℉]|[CF]|celsius|fahrenheit|%(?:\s*RH)?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlainNumber();

    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+", RegexOptions.CultureInvariant)]
    private static partial Regex NameWords();
}
