namespace RtspRecorder.Services.Mqtt;

/// <summary>What a sensor measures, of what the overlay can show.</summary>
public enum SensorKind { Temperature, Humidity }

/// <summary>Where the value is: the broker, the topic, its name in the messages ("" for none) and, for a temperature, its unit.</summary>
public sealed record SensorSource(MqttServer Server, string Topic, string Field, TemperatureUnit Unit);

/// <summary>A value from the sensor.</summary>
/// <param name="Value">The temperature in °C, or the humidity in percent.</param>
/// <param name="Kept">The broker had kept it from before, so it can be older than when it came in.</param>
public sealed record SensorReading(double Value, DateTime ReceivedUtc, bool Kept)
{
    /// <summary>How long a reading is shown. Many battery sensors only report about once an hour while nothing changes.</summary>
    public static readonly TimeSpan ShownFor = TimeSpan.FromMinutes(75);

    /// <summary>Recent enough to show (a sensor whose battery died mustn't leave its last value on the picture).</summary>
    public bool IsRecentAt(DateTime nowUtc) => nowUtc - ReceivedUtc < ShownFor;
}

public enum SensorState
{
    Off,
    Connecting,
    /// <summary>Connected; the readings come in as the sensor sends them.</summary>
    Listening,
    /// <summary>The last try didn't work (see <see cref="MqttSensor.Problem"/>); it's tried again by itself.</summary>
    NotConnected,
}

/// <summary>
/// Your own temperature or humidity sensor, over MQTT: stays connected to the broker while it's used, takes the value
/// from each message, and connects again by itself after the broker or the network was away. The two are often different
/// sensors, so each has its own (with its own connection): what's wrong with one doesn't stop the other.
/// </summary>
public sealed class MqttSensor(SensorKind kind) : IDisposable
{
    private static readonly SensorReading?[] Readings = new SensorReading?[Enum.GetValues<SensorKind>().Length];

    /// <summary>The last value from the sensor that's set now (null: none yet). Check <see cref="SensorReading.IsRecentAt"/>.</summary>
    public static SensorReading? Latest(SensorKind kind) => Volatile.Read(ref Readings[(int)kind]);

    /// <summary>The value to show now (°C, or percent), or null when there's none or it's too old.</summary>
    public static double? Current(SensorKind kind) => Latest(kind) is { } r && r.IsRecentAt(DateTime.UtcNow) ? r.Value : null;

    private SensorReading? Last
    {
        get => Latest(kind);
        set => Volatile.Write(ref Readings[(int)kind], value);
    }

    private readonly string _name = kind == SensorKind.Humidity ? "Humidity sensor" : "Temperature sensor";

    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource _changed = new();
    private SensorSource? _source;
    /// <summary>The last message, to read again when only the value's name or the unit is changed.</summary>
    private (byte[] Payload, DateTime ReceivedUtc, bool Kept)? _message;
    private Task? _loop;
    private bool _disposed;

    /// <summary>Raised on a background thread when the value or the state changes.</summary>
    public event Action? Updated;

    /// <summary>For the app's log (on a background thread). Never has the broker's address, the topic or a message in it.</summary>
    public event Action<string>? Log;

    public SensorState State { get; private set; }

    /// <summary>What's wrong, in a few words: with the connection, or with the last message; null when nothing is.</summary>
    public string? Problem { get; private set; }

    /// <summary>
    /// The sensor to listen to, or null to stop. After a change it waits a moment before connecting, so typing in the
    /// settings doesn't try every half-typed address. Another value or unit in the same messages needs no new connection.
    /// </summary>
    public void SetSource(SensorSource? source)
    {
        lock (_lock)
        {
            if (_disposed || _source == source) return;
            bool same = source != null && SameMessages(_source, source);
            _source = source;
            Last = null; // (another sensor's, or in another unit)
            if (same)
            {
                if (State == SensorState.Listening) Problem = null;
                if (_message is { } message) Take(message.Payload, message.ReceivedUtc, message.Kept);
            }
            else
            {
                _message = null;
                Problem = null;
                State = source == null ? SensorState.Off : SensorState.Connecting;
                var old = _changed;
                _changed = new CancellationTokenSource();
                old.Cancel();
                if (_loop == null && source != null) _loop = Task.Run(() => LoopAsync(_stop.Token));
            }
        }
        Updated?.Invoke();
    }

    private static bool SameMessages(SensorSource? a, SensorSource? b) => a?.Server == b?.Server && a?.Topic == b?.Topic;

    /// <summary>
    /// The value from a message (called in the lock). True when it, or the problem with it, is news.
    /// </summary>
    private bool Take(byte[] payload, DateTime receivedUtc, bool kept)
    {
        var (value, problem) = Read(payload, _source!, kind);
        bool news = Problem != problem && State == SensorState.Listening;
        if (State == SensorState.Listening) Problem = problem;
        if (value is not { } number) return news;
        news |= Last is not { } last || last.Value != number || last.Kept != kept;
        Last = new SensorReading(number, receivedUtc, kept);
        return news;
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        SensorSource? tried = null;
        int failures = 0;
        DateTime? connectedUtc = null;
        bool connectedBefore = false; // (to the sensor that's set now)
        while (!stop.IsCancellationRequested)
        {
            SensorSource? source;
            CancellationToken changed;
            lock (_lock)
            {
                source = _source;
                changed = _changed.Token;
            }
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, changed);
            try
            {
                if (source == null)
                {
                    tried = null;
                    await Task.Delay(Timeout.Infinite, either.Token).ConfigureAwait(false);
                    continue;
                }
                if (tried == null || !SameMessages(source, tried))
                {
                    bool first = tried == null;
                    tried = source;
                    failures = 0;
                    connectedBefore = false;
                    if (!first) await Task.Delay(TimeSpan.FromSeconds(1.5), either.Token).ConfigureAwait(false);
                }
                await ListenAsync(source, () =>
                {
                    // (after many tries in a row the log doesn't get a line for each)
                    if (!connectedBefore) Log?.Invoke($"{_name}: connected to the MQTT broker.");
                    else if (failures is > 0 and < 5) Log?.Invoke($"{_name}: connected to the MQTT broker again.");
                    connectedBefore = true;
                    connectedUtc = DateTime.UtcNow;
                }, either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (either.IsCancellationRequested)
            {
                // Stopped, or set to another sensor
            }
            catch (Exception ex)
            {
                var why = (ex as MqttException)?.Message ?? "something unexpected went wrong (" + ex.GetType().Name + ")";
                bool refused = ex is MqttException { Refused: true };
                // (a connection that drops again within a minute counts on, so it's tried less and less often)
                if (DateTime.UtcNow - connectedUtc > TimeSpan.FromMinutes(1)) failures = 0;
                connectedUtc = null;
                failures++;
                if (failures == 1)
                    Log?.Invoke($"{_name}: couldn't {(connectedBefore ? "stay connected" : "connect")} to the MQTT broker ({why}); trying again by itself.");
                if (source == null || !Set(source, SensorState.NotConnected, why)) continue;
                // A refused sign-in is tried rarely: a broker (or Home Assistant) may block an address that keeps trying
                var wait = refused ? TimeSpan.FromMinutes(5)
                    : failures == 1 ? TimeSpan.FromSeconds(5) : failures <= 4 ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(1);
                try { await Task.Delay(wait, either.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { /* changed or stopped */ }
            }
        }
    }

    private async Task ListenAsync(SensorSource source, Action connected, CancellationToken token)
    {
        using var client = await MqttClient.ConnectAsync(source.Server, token).ConfigureAwait(false);
        if (!await client.SubscribeAsync(source.Topic, token).ConfigureAwait(false))
            throw new MqttException("the broker doesn't let this user read the topic", refused: true);
        connected();
        Set(source, SensorState.Listening, null);

        var said = new HashSet<string>();
        while (true)
        {
            var message = await client.ReceiveAsync(token).ConfigureAwait(false);
            bool news;
            string? problem;
            lock (_lock)
            {
                if (_disposed || !SameMessages(_source, source)) return;
                // The broker hands out the message it kept again on every connection: that doesn't make it any newer
                if (!message.Kept || _message is not { } last || !last.Payload.AsSpan().SequenceEqual(message.Payload))
                    _message = (message.Payload, DateTime.UtcNow, message.Kept);
                news = Take(_message.Value.Payload, _message.Value.ReceivedUtc, _message.Value.Kept);
                problem = Problem;
            }
            if (problem != null && said.Add(Kind(problem)))
                Log?.Invoke($"{_name}: a message came in without a value that can be used ({Kind(problem)}).");
            if (news) Updated?.Invoke();
        }
    }

    /// <summary>The value in a message (a temperature in °C, a humidity in percent), or why there's none.</summary>
    public static (double? Value, string? Problem) Read(byte[] payload, SensorSource source, SensorKind kind)
    {
        var (value, problem) = SensorMessage.Read(payload, source.Field, kind);
        if (value is not { } number) return (null, problem);
        if (kind == SensorKind.Humidity)
            // (some sensors go a little over in fog)
            return number is >= 0 and <= 110 ? (Math.Min(number, 100), null) : (null, "the value can't be a humidity: check the value's name");
        double celsius = source.Unit == TemperatureUnit.Fahrenheit ? (number - 32) * 5 / 9 : number;
        // (rounded, so 41.5 °F is still 41.5 when it's turned back, and not a hair less)
        return celsius is > -100 and < 100 ? (Math.Round(celsius, 6), null)
            : (null, "the value can't be an outdoor temperature: check the value's name and the sensor's unit");
    }

    /// <summary>The problem for the log, without the names of values in it (they're yours).</summary>
    private static string Kind(string problem)
    {
        int end = problem.IndexOfAny([':', '(']);
        var kind = end > 0 ? problem[..end].Trim() : problem;
        return kind.StartsWith("the messages have no value called", StringComparison.Ordinal) ? "the messages have no value with that name"
            : kind.StartsWith("the value ", StringComparison.Ordinal) && kind.EndsWith("isn't a number", StringComparison.Ordinal) ? "that value isn't a number"
            : kind;
    }

    /// <summary>False when it's set to another sensor by now.</summary>
    private bool Set(SensorSource source, SensorState state, string? problem)
    {
        lock (_lock)
        {
            if (_disposed || !SameMessages(_source, source)) return false;
            if (State == state && Problem == problem) return true;
            State = state;
            Problem = problem;
        }
        Updated?.Invoke();
        return true;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Updated = null;
        Log = null;
        _stop.Cancel();
    }
}
