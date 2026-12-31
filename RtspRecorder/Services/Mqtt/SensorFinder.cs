using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services.Mqtt;

/// <summary>A temperature or humidity found on the broker: where it is, and what it says now.</summary>
/// <param name="Field">The value's name in the message ("" when the message is the number).</param>
/// <param name="Unit">The unit a temperature is in, or null when nothing says so.</param>
/// <param name="Value">The last value, or null when none came in while looking.</param>
public sealed record FoundSensor(string Name, string Topic, string Field, TemperatureUnit? Unit, double? Value,
    SensorKind Kind = SensorKind.Temperature)
{
    public override string ToString()
    {
        if (Value is not { } value) return Name + " (no reading yet)";
        var unit = Kind == SensorKind.Humidity ? "%" : Unit switch { TemperatureUnit.Fahrenheit => " °F", TemperatureUnit.Celsius => " °C", _ => "" };
        return $"{Name}: {value.ToString("0.#", CultureInfo.InvariantCulture)}{unit}";
    }
}

/// <summary>
/// Finds the temperatures and humidities on a broker. Devices that announce themselves to Home Assistant (Zigbee2MQTT, ESPHome and
/// many others) say what they measure, where and in which unit; the broker keeps those announcements. Other messages
/// are looked through for values that are called one.
/// </summary>
public static partial class SensorFinder
{
    private const int MostTopics = 20_000, MostFound = 200;

    /// <summary>Listens for a few seconds (longer only while kept messages are still coming in) and lists what's there.</summary>
    public static async Task<IReadOnlyList<FoundSensor>> FindAsync(MqttServer server, TimeSpan listen, CancellationToken token)
    {
        using var client = await MqttClient.ConnectAsync(server, token).ConfigureAwait(false);
        // Every topic; a sign-in that may not see them all is likely to be allowed the announcements at least
        if (!await client.SubscribeAsync("#", token).ConfigureAwait(false)
            && !await client.SubscribeAsync("homeassistant/#", token).ConfigureAwait(false))
            throw new MqttException("the broker doesn't let this user list its topics; type the topic instead");

        var messages = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        end.CancelAfter(listen);
        try
        {
            while (messages.Count < MostTopics)
            {
                var message = await client.ReceiveAsync(end.Token).ConfigureAwait(false);
                messages[message.Topic] = message.Payload;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Time's up
        }
        return List(messages);
    }

    /// <summary>The temperatures and humidities in the last message of each topic: the announced ones first, those that sound like outdoors at the top.</summary>
    public static IReadOnlyList<FoundSensor> List(IReadOnlyDictionary<string, byte[]> messages)
    {
        var found = new List<(FoundSensor Sensor, bool Announced)>();
        var seen = new HashSet<(string, string)>();
        void Add(FoundSensor sensor, bool announced)
        {
            if (found.Count < MostFound && seen.Add((sensor.Topic, sensor.Field))) found.Add((sensor, announced));
        }

        foreach (var (topic, payload) in messages)
        {
            if (!topic.EndsWith("/config", StringComparison.Ordinal)) continue;
            foreach (var sensor in Announced(payload))
            {
                double? value = messages.TryGetValue(sensor.Topic, out var last) ? SensorMessage.Read(last, sensor.Field, sensor.Kind).Value : null;
                Add(sensor with { Value = value }, announced: true);
            }
        }
        foreach (var (topic, payload) in messages)
        {
            if (topic.EndsWith("/config", StringComparison.Ordinal)) continue;
            foreach (var sensor in InMessage(topic, payload, messages)) Add(sensor, announced: false);
        }

        return [.. found
            .OrderByDescending(f => OutdoorName().IsMatch(f.Sensor.Name))
            .ThenByDescending(f => f.Announced)
            .ThenBy(f => f.Sensor.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Sensor)];
    }

    /// <summary>
    /// The temperature and humidity sensors in a device's announcement to Home Assistant: one sensor, or a device with several
    /// ("components"). Names are often shortened in them (stat_t for state_topic).
    /// </summary>
    public static IReadOnlyList<FoundSensor> Announced(ReadOnlyMemory<byte> payload)
    {
        var list = new List<FoundSensor>();
        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return list;
            if (Part(root, "components", "cmps") is { ValueKind: JsonValueKind.Object } components)
            {
                foreach (var component in components.EnumerateObject())
                {
                    if (component.Value.ValueKind == JsonValueKind.Object && Sensor(component.Value, root) is { } one) list.Add(one);
                }
            }
            else if (Sensor(root, root) is { } sensor)
            {
                list.Add(sensor);
            }
        }
        catch (JsonException) { /* not an announcement */ }
        return list;
    }

    private static FoundSensor? Sensor(JsonElement sensor, JsonElement device)
    {
        SensorKind kind;
        switch (Text(sensor, "device_class", "dev_cla")?.ToLowerInvariant())
        {
            case "temperature": kind = SensorKind.Temperature; break;
            case "humidity": kind = SensorKind.Humidity; break;
            default: return null;
        }
        // (a setting, such as a thermostat's, takes commands: it isn't a reading)
        if (Text(sensor, "command_topic", "cmd_t") != null) return null;
        var topic = Text(sensor, "state_topic", "stat_t") ?? Text(device, "state_topic", "stat_t");
        if (string.IsNullOrEmpty(topic)) return null;
        var start = Text(sensor, "~", "~") ?? Text(device, "~", "~");
        if (start != null)
        {
            if (topic.StartsWith('~')) topic = start + topic[1..];
            else if (topic.EndsWith('~')) topic = topic[..^1] + start;
        }

        // Only a template that just takes the value: with a calculation in it, the message's number isn't the value
        string field = "";
        if (Text(sensor, "value_template", "val_tpl") is { Length: > 0 } template)
        {
            var match = SimpleTemplate().Match(template);
            if (!match.Success) return null;
            field = string.Join(".", TemplateName().Matches(match.Groups["path"].Value)
                .Select(m => m.Groups["word"].Success ? m.Groups["word"].Value : m.Groups["quoted"].Success ? m.Groups["quoted"].Value : m.Groups["index"].Value));
        }

        var named = Text(sensor, "name", "name");
        var of = Part(device, "device", "dev") is { ValueKind: JsonValueKind.Object } about ? Text(about, "name", "name") : null;
        var name = of is { Length: > 0 }
            ? named is { Length: > 0 } && !named.Equals(of, StringComparison.OrdinalIgnoreCase)
                ? named.StartsWith(of, StringComparison.OrdinalIgnoreCase) ? named : $"{of}, {named}"
                : of
            : named is { Length: > 0 } ? named : topic;
        return new FoundSensor(name, topic, field, SensorMessage.UnitOf(Text(sensor, "unit_of_measurement", "unit_of_meas")), null, kind);
    }

    /// <summary>The values in a message that are called a temperature or a humidity, or the message itself when its topic is.</summary>
    private static IEnumerable<FoundSensor> InMessage(string topic, byte[] payload, IReadOnlyDictionary<string, byte[]> messages)
    {
        int first = 0;
        while (first < payload.Length && payload[first] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') first++;
        if (first < payload.Length && payload[first] is (byte)'{' or (byte)'[')
        {
            JsonDocument json;
            try { json = JsonDocument.Parse(payload); }
            catch (JsonException) { yield break; }
            using (json)
            {
                var root = json.RootElement;
                // (Tasmota says the unit beside the values: "TempUnit": "F")
                var unit = root.ValueKind == JsonValueKind.Object ? SensorMessage.UnitOf(Text(root, "TempUnit", "temperature_unit")) : null;
                foreach (var name in SensorMessage.Names(root, SensorKind.Humidity))
                {
                    if (SensorMessage.Find(root, name) is { } value)
                        yield return new FoundSensor($"{topic}, {name}", topic, name, null, SensorMessage.Number(value), SensorKind.Humidity);
                }
                foreach (var name in SensorMessage.Names(root, SensorKind.Temperature))
                {
                    if (SensorMessage.Find(root, name) is { } value)
                        yield return new FoundSensor($"{topic}, {name}", topic, name, SensorMessage.UnitOfName(name) ?? unit, SensorMessage.Number(value));
                }
            }
            yield break;
        }

        var levels = topic.Split('/');
        // (the last level that says it counts: garden/temperature/humidity is a humidity)
        var named = levels.LastOrDefault(l => SensorMessage.IsNameOf(l, SensorKind.Temperature) || SensorMessage.IsNameOf(l, SensorKind.Humidity));
        if (payload.Length > 40 || named == null) yield break;
        var text = Encoding.UTF8.GetString(payload);
        if (SensorMessage.Number(text) is not { } number) yield break;
        if (SensorMessage.IsNameOf(named, SensorKind.Humidity))
        {
            yield return new FoundSensor(topic, topic, "", null, number, SensorKind.Humidity);
            yield break;
        }
        // Home Assistant's own sensors, when it's set up to put them on MQTT, have their unit on a topic beside them
        int last = topic.LastIndexOf('/');
        var beside = last > 0 && messages.TryGetValue(topic[..last] + "/unit_of_measurement", out var unitText)
            ? SensorMessage.UnitOf(Encoding.UTF8.GetString(unitText)) : null;
        yield return new FoundSensor(topic, topic, "", beside ?? SensorMessage.UnitOf(text.TrimStart("+-0123456789.eE \"".ToCharArray())) ?? SensorMessage.UnitOfName(named), number);
    }

    private static JsonElement? Part(JsonElement element, string name, string shortName) =>
        element.TryGetProperty(name, out var part) || element.TryGetProperty(shortName, out part) ? part : null;

    private static string? Text(JsonElement element, string name, string shortName) =>
        Part(element, name, shortName) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    // {{ value }}, {{ value_json.temperature }}, {{ value_json['outside']['temp'] | float | round(1) }}
    [GeneratedRegex(@"^\s*\{\{-?\s*value(?:_json(?<path>(?:\.\w+|\[\s*(?:'[^']*'|""[^""]*""|\d+)\s*\])+))?\s*(?:\|\s*(?:float|round|int|default|is_defined)\s*(?:\([^(){}]*\))?\s*)*-?\}\}\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleTemplate();

    [GeneratedRegex(@"\.(?<word>\w+)|\[\s*(?:'(?<quoted>[^']*)'|""(?<quoted>[^""]*)""|(?<index>\d+))\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateName();

    [GeneratedRegex(@"out(?:side|door|temp|_|\b)|exterior|garden|back ?yard|front ?yard|\byard|patio|porch|balcony|weather|deck\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OutdoorName();
}
