using System.Net;
using System.Net.Sockets;
using System.Text;
using RtspRecorder.Services;
using RtspRecorder.Services.Mqtt;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>Reading a temperature or humidity out of a sensor's message, and finding the sensors on a broker. Example values only.</summary>
public class SensorMessageTests
{
    private static (double? Value, string? Problem) Read(string message, string field = "") =>
        SensorMessage.Read(Encoding.UTF8.GetBytes(message), field);

    [Theory]
    [InlineData("41.2", 41.2)]
    [InlineData(" -3 ", -3)]
    [InlineData("\"41.2\"", 41.2)]
    [InlineData("41.2 °F", 41.2)]
    [InlineData("5.1°C", 5.1)]
    [InlineData("20 C", 20)]
    [InlineData("+0.5", 0.5)]
    public void A_message_that_is_the_number(string message, double value) => Assert.Equal(value, Read(message).Value);

    [Theory]
    [InlineData("""{"temperature":41.2,"humidity":60}""", "temperature", 41.2)]
    [InlineData("""{"temperature":41.2,"humidity":60}""", "Temperature", 41.2)] // (typed with a capital)
    [InlineData("""{"temperature":"41.2"}""", "temperature", 41.2)]
    [InlineData("""{"outside":{"temp":7},"inside":{"temp":21}}""", "outside.temp", 7)]
    [InlineData("""{"sensors":[{"t":1},{"t":2}]}""", "sensors.1.t", 2)]
    [InlineData("""{"DS18B20-1":{"Id":"0","Temperature":3.4},"TempUnit":"C"}""", "DS18B20-1.Temperature", 3.4)]
    [InlineData("""{"a.b":{"c.d":9}}""", "a.b.c.d", 9)]
    [InlineData("41.2", "temperature", 41.2)] // (a name that isn't needed doesn't matter)
    public void A_named_value(string message, string field, double value) => Assert.Equal(value, Read(message, field).Value);

    [Theory]
    [InlineData("""{"temperature":41.2,"humidity":60,"battery":90}""", 41.2)]
    [InlineData("""{"tempf":41.2,"humidity":60}""", 41.2)]
    [InlineData("""{"Time":"2026-01-01T00:00:00","AM2301":{"Temperature":3.4,"Humidity":80},"TempUnit":"C"}""", 3.4)]
    [InlineData("""{"temperature":4,"device_temperature":20}""", 4)]
    [InlineData("""{"temperature":4,"color_temp":370,"temperature_calibration":0,"temperature_unit":"celsius"}""", 4)]
    public void Without_a_name_the_one_that_is_plainly_the_temperature(string message, double value) =>
        Assert.Equal(value, Read(message).Value);

    [Theory]
    [InlineData("", "")]
    [InlineData("unavailable", "")]
    [InlineData("unknown", "")]
    [InlineData("ON", "")]
    [InlineData("12:30", "")]
    [InlineData("1,234", "")]
    [InlineData("NaN", "")]
    [InlineData("{\"temperature\":", "temperature")]
    [InlineData("""{"temperature":null}""", "temperature")]
    [InlineData("""{"temperature":"unavailable"}""", "temperature")]
    [InlineData("""{"temperature":true}""", "temperature")]
    [InlineData("""{"humidity":60}""", "temperature")]
    [InlineData("""{"humidity":60,"battery":90}""", "")]
    [InlineData("""{"indoor_temp":21,"outdoor_temp":4}""", "")]
    [InlineData("[]", "")]
    public void No_temperature_and_why(string message, string field)
    {
        var (value, problem) = Read(message, field);
        Assert.Null(value);
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Fact]
    public void Several_temperatures_are_named_to_choose_from() =>
        Assert.Contains("indoor_temp, outdoor_temp", Read("""{"indoor_temp":21,"outdoor_temp":4}""").Problem);

    [Theory]
    [InlineData("temperature", true)]
    [InlineData("temperature_F", true)]
    [InlineData("outsideTemp", true)]
    [InlineData("outdoortemp", true)]
    [InlineData("temp1", true)]
    [InlineData("tempinf", true)]
    [InlineData("TEMP", true)]
    [InlineData("color_temp", false)]
    [InlineData("TempUnit", false)]
    [InlineData("temperature_offset", false)]
    [InlineData("target_temperature", false)]
    [InlineData("template", false)]
    [InlineData("attempts", false)]
    [InlineData("humidity", false)]
    public void Which_names_are_a_temperature(string name, bool is_) => Assert.Equal(is_, SensorMessage.IsNameOf(name, SensorKind.Temperature));

    [Theory]
    [InlineData("humidity", true)]
    [InlineData("Humidity", true)]
    [InlineData("outdoor_humidity", true)]
    [InlineData("humidity1", true)]
    [InlineData("humidityout", true)]
    [InlineData("hum", true)]
    [InlineData("RH", true)]
    [InlineData("humidity_calibration", false)]
    [InlineData("absolute_humidity", false)]
    [InlineData("humidity_alarm", false)]
    [InlineData("temperature", false)]
    [InlineData("human_presence", false)]
    public void Which_names_are_a_humidity(string name, bool is_) => Assert.Equal(is_, SensorMessage.IsNameOf(name, SensorKind.Humidity));

    [Theory]
    [InlineData("60", "", 60.0)]
    [InlineData("60.4 %", "", 60.4)]
    [InlineData("60%", "", 60.0)]
    [InlineData("101.5", "", 100.0)] // (fog)
    [InlineData("""{"temperature":41.2,"humidity":60.4,"battery":90}""", "", 60.4)]
    [InlineData("""{"Time":"2026-01-01T00:00:00","AM2301":{"Temperature":3.4,"Humidity":80},"TempUnit":"C"}""", "", 80.0)]
    [InlineData("""{"in":{"h":40},"out":{"h":71}}""", "out.h", 71.0)]
    [InlineData("250", "", null)]
    [InlineData("-3", "", null)]
    [InlineData("""{"temperature":41.2}""", "", null)]
    [InlineData("""{"indoor_humidity":40,"outdoor_humidity":60}""", "", null)]
    public void A_humidity(string message, string field, double? value)
    {
        var source = new SensorSource(new MqttServer("broker", 1883, false, "", ""), "t", field, TemperatureUnit.Fahrenheit);
        var read = MqttSensor.Read(Encoding.UTF8.GetBytes(message), source, SensorKind.Humidity);
        Assert.Equal(value, read.Value);
        Assert.Equal(value == null, read.Problem != null);
    }

    [Theory]
    [InlineData(41.5, TemperatureUnit.Fahrenheit, 5.277778)]
    [InlineData(-40, TemperatureUnit.Fahrenheit, -40)]
    [InlineData(5.3, TemperatureUnit.Celsius, 5.3)]
    public void Turned_into_Celsius(double value, TemperatureUnit unit, double celsius)
    {
        var source = new SensorSource(new MqttServer("broker", 1883, false, "", ""), "t", "", unit);
        var read = MqttSensor.Read(Encoding.UTF8.GetBytes(value.ToString(System.Globalization.CultureInfo.InvariantCulture)), source, SensorKind.Temperature);
        Assert.Equal(celsius, read.Value!.Value, 5);
    }

    [Fact]
    public void A_number_that_cannot_be_outdoors_is_not_shown()
    {
        var source = new SensorSource(new MqttServer("broker", 1883, false, "", ""), "t", "", TemperatureUnit.Celsius);
        Assert.Null(MqttSensor.Read("1013"u8.ToArray(), source, SensorKind.Temperature).Value);
    }

    [Theory]
    [InlineData("192.0.2.20", "192.0.2.20", null, null)]
    [InlineData(" homeassistant.local:1884 ", "homeassistant.local", 1884, null)]
    [InlineData("mqtt://broker:1883/", "broker", 1883, false)]
    [InlineData("mqtts://broker", "broker", null, true)]
    [InlineData("mqtt://someone:secret@broker:1883", "broker", 1883, false)]
    [InlineData("http://homeassistant.local:8123/lovelace", "homeassistant.local", null, null)]
    [InlineData("[2001:db8::1]:1883", "2001:db8::1", 1883, null)]
    [InlineData("2001:db8::1", "2001:db8::1", null, null)]
    [InlineData("", "", null, null)]
    public void The_address_as_typed_or_pasted(string text, string host, int? port, bool? tls) =>
        Assert.Equal((host, port, tls), MqttServer.ParseAddress(text));

    // ---- what devices announce to Home Assistant ----

    private static IReadOnlyList<FoundSensor> List(params (string Topic, string Payload)[] messages) =>
        SensorFinder.List(messages.ToDictionary(m => m.Topic, m => Encoding.UTF8.GetBytes(m.Payload)));

    [Fact]
    public void Zigbee2MQTT()
    {
        var found = List(
            ("homeassistant/sensor/0x01/temperature/config", """{"device":{"name":"Outdoor"},"device_class":"temperature","state_topic":"zigbee2mqtt/Outdoor","unit_of_measurement":"°C","value_template":"{{ value_json.temperature }}"}"""),
            ("homeassistant/sensor/0x01/humidity/config", """{"device":{"name":"Outdoor"},"device_class":"humidity","state_topic":"zigbee2mqtt/Outdoor","unit_of_measurement":"%","value_template":"{{ value_json.humidity }}"}"""),
            ("zigbee2mqtt/Outdoor", """{"battery":90,"humidity":80,"temperature":3.4}"""));
        Assert.Equal(
        [
            new FoundSensor("Outdoor", "zigbee2mqtt/Outdoor", "temperature", TemperatureUnit.Celsius, 3.4),
            new FoundSensor("Outdoor", "zigbee2mqtt/Outdoor", "humidity", null, 80, SensorKind.Humidity),
        ], found);
    }

    [Fact]
    public void Humidities_too()
    {
        var found = List(
            ("homeassistant/sensor/1/humidity/config", """{"device_class":"humidity","device":{"name":"Outdoor"},"state_topic":"zigbee2mqtt/Outdoor","unit_of_measurement":"%","value_template":"{{ value_json.humidity }}"}"""),
            ("zigbee2mqtt/Outdoor", """{"temperature":3.4,"humidity":81.5}"""),
            ("homeassistant/sensor/hall_humidity/state", "44"),
            ("garden/temperature/humidity", "70 %"));
        Assert.Equal(["Outdoor: 81.5%", "garden/temperature/humidity: 70%", "homeassistant/sensor/hall_humidity/state: 44%"],
            found.Where(f => f.Kind == SensorKind.Humidity).Select(f => f.ToString()));
        Assert.Equal(["temperature"], found.Where(f => f.Kind == SensorKind.Temperature).Select(f => f.Field));
    }

    [Fact]
    public void ESPHome_with_shortened_names()
    {
        var found = List(
            ("homeassistant/sensor/porch/outside/config", """{"dev_cla":"temperature","unit_of_meas":"°F","name":"Outside","stat_t":"~/state","~":"porch/sensor/outside","dev":{"name":"Porch"}}"""),
            ("porch/sensor/outside/state", "41.2"));
        Assert.Equal([new FoundSensor("Porch, Outside", "porch/sensor/outside/state", "", TemperatureUnit.Fahrenheit, 41.2)], found);
    }

    [Fact]
    public void A_device_with_several_values_in_one_announcement()
    {
        var found = SensorFinder.Announced("""
            {"dev":{"name":"Weather station"},"stat_t":"station/state","cmps":{
              "a":{"p":"sensor","dev_cla":"temperature","unit_of_meas":"°F","val_tpl":"{{ value_json['out']['temp'] | float | round(1) }}","name":"Outside"},
              "b":{"p":"sensor","dev_cla":"humidity","val_tpl":"{{ value_json.hum }}"}}}
            """u8.ToArray());
        Assert.Equal(
        [
            new FoundSensor("Weather station, Outside", "station/state", "out.temp", TemperatureUnit.Fahrenheit, null),
            new FoundSensor("Weather station", "station/state", "hum", null, null, SensorKind.Humidity),
        ], found);
    }

    [Fact]
    public void A_template_that_calculates_is_left_out() => Assert.Empty(SensorFinder.Announced(
        """{"device_class":"temperature","state_topic":"a/b","unit_of_measurement":"°C","value_template":"{{ (value_json.t - 32) * 5 / 9 }}"}"""u8.ToArray()));

    [Fact]
    public void Tasmota_and_Home_Assistants_own_sensors()
    {
        var found = List(
            ("tele/shed/SENSOR", """{"Time":"2026-01-01T00:00:00","AM2301":{"Temperature":41.2,"Humidity":80},"TempUnit":"F"}"""),
            ("homeassistant/sensor/outdoor_temperature/state", "39.9"),
            ("homeassistant/sensor/outdoor_temperature/unit_of_measurement", "\"°F\""),
            ("homeassistant/light/lamp/color_temp", "370"),
            ("homeassistant/sensor/power/state", "120"));
        Assert.Equal(
        [
            new FoundSensor("homeassistant/sensor/outdoor_temperature/state", "homeassistant/sensor/outdoor_temperature/state", "", TemperatureUnit.Fahrenheit, 39.9),
            new FoundSensor("tele/shed/SENSOR, AM2301.Humidity", "tele/shed/SENSOR", "AM2301.Humidity", null, 80, SensorKind.Humidity),
            new FoundSensor("tele/shed/SENSOR, AM2301.Temperature", "tele/shed/SENSOR", "AM2301.Temperature", TemperatureUnit.Fahrenheit, 41.2),
        ], found);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{}")]
    [InlineData("""{"device_class":"temperature"}""")]
    [InlineData("""{"device_class":5,"state_topic":{}}""")]
    public void Something_else_that_ends_in_config(string payload) => Assert.Empty(SensorFinder.Announced(Encoding.UTF8.GetBytes(payload)));
}

/// <summary>The connection, against a practice broker on this PC (they share the one current reading, so one at a time).</summary>
[Collection("Sensor")]
public class SensorTests
{
    private const string Topic = "garden/outdoor";

    private static MqttServer On(PracticeBroker broker, string user = "", string password = "") =>
        new("127.0.0.1", broker.Port, false, user, password);

    private static async Task Until(Func<bool> done, string what)
    {
        for (int i = 0; i < 300 && !done(); i++) await Task.Delay(50);
        Assert.True(done(), what);
    }

    private static double? Fahrenheit => MqttSensor.Current(SensorKind.Temperature) is { } c ? Math.Round(c * 9 / 5 + 32, 3) : null;

    [Fact]
    public async Task Signs_in_listens_and_reads_each_message()
    {
        using var broker = new PracticeBroker { User = "viewer", Password = "example" };
        using var sensor = new MqttSensor(SensorKind.Temperature);
        sensor.SetSource(new SensorSource(On(broker, "viewer", "example"), Topic, "temperature", TemperatureUnit.Fahrenheit));
        await Until(() => sensor.State == SensorState.Listening, "connected");
        Assert.Null(MqttSensor.Latest(SensorKind.Temperature));

        broker.Send(Topic, """{"temperature":41.5}""");
        await Until(() => Fahrenheit == 41.5, "the first reading");
        broker.Send(Topic, new byte[400_000]); // (a picture on the topic is skipped)
        broker.Send(Topic, """{"temperature":42}""");
        await Until(() => Fahrenheit == 42, "the next one");
        broker.Send(Topic, """{"battery":3}""");
        await Until(() => sensor.Problem != null, "a message without it");
        Assert.Equal(42, Fahrenheit); // (the last reading stays)

        // Another unit or value: from the last message that came in, on the same connection
        broker.Send(Topic, """{"temperature":10,"probe_temp":12}""");
        await Until(() => Fahrenheit == 10, "a third");
        sensor.SetSource(new SensorSource(On(broker, "viewer", "example"), Topic, "probe_temp", TemperatureUnit.Celsius));
        Assert.Equal(12, MqttSensor.Current(SensorKind.Temperature));
        Assert.Equal(1, broker.SignIns);

        sensor.SetSource(null);
        Assert.Null(MqttSensor.Latest(SensorKind.Temperature));
        Assert.Equal(SensorState.Off, sensor.State);
    }

    [Fact]
    public async Task Temperature_and_humidity_side_by_side()
    {
        using var broker = new PracticeBroker { Forbidden = ["no/entry"] };
        using var temperature = new MqttSensor(SensorKind.Temperature);
        using var humidity = new MqttSensor(SensorKind.Humidity);
        var both = new SensorSource(On(broker), Topic, "", TemperatureUnit.Fahrenheit); // (one message has both)
        temperature.SetSource(both);
        humidity.SetSource(both);
        await Until(() => broker.Subscriptions.Count == 2 && temperature.State == SensorState.Listening && humidity.State == SensorState.Listening, "connected");
        broker.Send(Topic, """{"temperature":41.5,"humidity":60.4}""");
        await Until(() => Fahrenheit == 41.5 && MqttSensor.Current(SensorKind.Humidity) == 60.4, "both");

        // Trouble with one leaves the other alone
        humidity.SetSource(both with { Topic = "no/entry" });
        Assert.Null(MqttSensor.Latest(SensorKind.Humidity));
        await Until(() => humidity.State == SensorState.NotConnected, "refused");
        Assert.Equal(SensorState.Listening, temperature.State);
        Assert.Equal(41.5, Fahrenheit);
    }

    [Fact]
    public async Task Connects_again_and_a_kept_message_stays_as_old_as_it_was()
    {
        using var broker = new PracticeBroker();
        broker.Kept[Topic] = "7.5"u8.ToArray();
        using var sensor = new MqttSensor(SensorKind.Temperature);
        var log = new List<string>();
        sensor.Log += line => { lock (log) log.Add(line); };
        sensor.SetSource(new SensorSource(On(broker), Topic, "", TemperatureUnit.Celsius));
        await Until(() => MqttSensor.Current(SensorKind.Temperature) == 7.5, "the kept reading");
        var first = MqttSensor.Latest(SensorKind.Temperature)!;
        Assert.True(first.Kept);

        broker.DropEveryone();
        await Until(() => sensor.State == SensorState.NotConnected, "noticed");
        Assert.Equal(7.5, MqttSensor.Current(SensorKind.Temperature)); // (still shown meanwhile)
        await Until(() => broker.SignIns == 2 && sensor.State == SensorState.Listening, "connected again");
        await Task.Delay(300);
        Assert.Equal(first, MqttSensor.Latest(SensorKind.Temperature));

        broker.Send(Topic, "7.5");
        await Until(() => MqttSensor.Latest(SensorKind.Temperature) is { Kept: false }, "a new one with the same temperature");
        Assert.True(MqttSensor.Latest(SensorKind.Temperature)!.ReceivedUtc > first.ReceivedUtc);
        lock (log)
        {
            Assert.Equal(3, log.Count); // (connected, lost, and back)
            Assert.DoesNotContain(log, l => l.Contains(Topic) || l.Contains("127.0.0.1"));
        }
    }

    [Fact]
    public async Task A_refused_sign_in_says_so_and_is_not_tried_again_soon()
    {
        using var broker = new PracticeBroker { User = "viewer", Password = "example" };
        using var sensor = new MqttSensor(SensorKind.Temperature);
        using var nobody = new MqttSensor(SensorKind.Temperature);
        sensor.SetSource(new SensorSource(On(broker, "viewer", "wrong"), Topic, "", TemperatureUnit.Celsius));
        nobody.SetSource(new SensorSource(On(broker), Topic, "", TemperatureUnit.Celsius));
        await Until(() => sensor.State == SensorState.NotConnected && nobody.State == SensorState.NotConnected, "refused");
        Assert.Contains("refused the user name or password", sensor.Problem);
        Assert.Contains("needs a user name", nobody.Problem);
        await Task.Delay(6500);
        Assert.Equal(2, broker.SignIns);
        // Right away with the right password
        sensor.SetSource(new SensorSource(On(broker, "viewer", "example"), Topic, "", TemperatureUnit.Celsius));
        await Until(() => sensor.State == SensorState.Listening, "signed in");
    }

    [Fact]
    public async Task A_topic_that_may_not_be_read_says_so()
    {
        using var broker = new PracticeBroker { Forbidden = [Topic] };
        using var sensor = new MqttSensor(SensorKind.Temperature);
        sensor.SetSource(new SensorSource(On(broker), Topic, "", TemperatureUnit.Celsius));
        await Until(() => sensor.State == SensorState.NotConnected, "refused");
        Assert.Contains("doesn't let this user read the topic", sensor.Problem);
    }

    [Fact]
    public async Task What_answers_is_not_a_broker_or_nothing_does()
    {
        var web = new TcpListener(IPAddress.Loopback, 0);
        web.Start();
        int port = ((IPEndPoint)web.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var client = await web.AcceptTcpClientAsync();
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n400: Bad Request, and some more text"));
            await Task.Delay(1000);
        });
        var problem = await Assert.ThrowsAsync<MqttException>(() => MqttClient.ConnectAsync(new MqttServer("127.0.0.1", port, false, "", ""), default));
        Assert.Contains("isn't an MQTT broker", problem.Message);
        web.Stop();
        problem = await Assert.ThrowsAsync<MqttException>(() => MqttClient.ConnectAsync(new MqttServer("127.0.0.1", port, false, "", ""), default));
        Assert.Contains("nothing answers", problem.Message);
        problem = await Assert.ThrowsAsync<MqttException>(() => MqttClient.ConnectAsync(new MqttServer("no-such-broker.invalid", 1883, false, "", ""), default));
        Assert.Contains("wasn't found", problem.Message);
    }

    [Fact]
    public async Task Asks_whether_the_broker_is_still_there()
    {
        using var broker = new PracticeBroker();
        using var client = await MqttClient.ConnectAsync(On(broker), default, pingEvery: TimeSpan.FromMilliseconds(200));
        Assert.True(await client.SubscribeAsync(Topic, default));
        var receiving = client.ReceiveAsync(default);
        await Until(() => broker.Pings >= 4, "pings");
        Assert.False(receiving.IsCompleted);
        broker.Send(Topic, "5");
        Assert.Equal("5", Encoding.UTF8.GetString((await receiving).Payload));

        receiving = client.ReceiveAsync(default);
        broker.Silent = true;
        var problem = await Assert.ThrowsAsync<MqttException>(() => receiving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("stopped answering", problem.Message);
    }

    /// <summary>A broker ends a connection it gets nothing from, however much it sends itself.</summary>
    [Fact]
    public async Task Pings_while_messages_keep_coming_too()
    {
        using var broker = new PracticeBroker();
        using var client = await MqttClient.ConnectAsync(On(broker), default, pingEvery: TimeSpan.FromMilliseconds(200));
        Assert.True(await client.SubscribeAsync(Topic, default));
        await Until(() => !broker.Subscriptions.IsEmpty, "subscribed");
        for (int i = 0; i < 60; i++)
        {
            broker.Send(Topic, i.ToString());
            Assert.Equal(i.ToString(), Encoding.UTF8.GetString((await client.ReceiveAsync(default)).Payload));
            await Task.Delay(25);
        }
        Assert.InRange(broker.Pings, 4, 20);
    }

    /// <summary>A message just as the next ping is due is only a message (it was once taken for a lost connection).</summary>
    [Fact]
    public async Task A_message_at_the_moment_a_ping_is_due()
    {
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async one =>
        {
            using var broker = new PracticeBroker();
            var every = TimeSpan.FromMilliseconds(60);
            using var client = await MqttClient.ConnectAsync(On(broker), default, pingEvery: every);
            Assert.True(await client.SubscribeAsync(Topic, default));
            await Until(() => !broker.Subscriptions.IsEmpty, "subscribed");
            for (int i = 0; i < 40; i++)
            {
                var receiving = client.ReceiveAsync(default);
                await Task.Delay(every); // (the same clock tick as the ping's)
                Thread.SpinWait(i * one * 20);
                broker.Send(Topic, "5");
                Assert.Equal("5", Encoding.UTF8.GetString((await receiving).Payload));
            }
        }));
    }

    [Fact]
    public async Task Finds_the_sensors()
    {
        using var broker = new PracticeBroker();
        broker.Kept["homeassistant/sensor/1/config"] = """{"dev_cla":"temperature","unit_of_meas":"°F","name":"Fridge","stat_t":"fridge/t"}"""u8.ToArray();
        broker.Kept["homeassistant/sensor/2/config"] = """{"dev_cla":"temperature","unit_of_meas":"°F","name":"Outdoor","stat_t":"garden/outdoor","val_tpl":"{{ value_json.temperature }}"}"""u8.ToArray();
        broker.Kept["fridge/t"] = "38"u8.ToArray();
        var looking = SensorFinder.FindAsync(On(broker), TimeSpan.FromSeconds(1.5), default);
        await Until(() => !broker.Subscriptions.IsEmpty, "looking");
        broker.Send(Topic, """{"temperature":41.2}""");
        var found = await looking;
        Assert.Equal(["Outdoor: 41.2 °F", "Fridge: 38 °F"], found.Select(f => f.ToString()));
    }

    [Fact]
    public async Task Finds_the_announced_ones_when_it_may_not_see_everything()
    {
        using var broker = new PracticeBroker { Forbidden = ["#"] };
        await SensorFinder.FindAsync(On(broker), TimeSpan.FromSeconds(0.3), default);
        Assert.Equal(["#", "homeassistant/#"], broker.Subscriptions);
    }

    // ---- in the weather line ----

    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static WeatherReading Online => new(1, 2, Now) { TemperatureC = 5, WeatherCode = 61 };

    private static WeatherOptions Options(bool place = true) => new()
    {
        Enabled = true, OwnTemperature = true, TemperatureUnit = TemperatureUnit.Fahrenheit,
        Latitude = place ? 1 : null, Longitude = place ? 2 : null,
    };

    [Fact]
    public void The_weather_line_has_the_sensors_temperature()
    {
        var o = Options();
        Assert.Equal("46°F · Light rain", o.Describe(Online, Now, true, ownCelsius: 7.7));
        Assert.Equal("41°F · Light rain", o.Describe(Online, Now, true, ownCelsius: null)); // (quiet: Open-Meteo's)
        o.OnlineWhenSensorQuiet = false;
        Assert.Equal("Light rain", o.Describe(Online, Now, true, ownCelsius: null));
        o.OwnTemperature = false;
        Assert.Equal("41°F · Light rain", o.Describe(Online, Now, true, ownCelsius: 7.7));
    }

    [Fact]
    public void With_a_decimal()
    {
        var o = Options();
        o.ShowFeelsLike = o.ShowHumidity = o.OwnHumidity = true;
        var online = Online with { FeelsLikeC = 3.25, HumidityPercent = 87 };
        Assert.Equal("46°F · 60% · Light rain · Feels like 38°F", o.Describe(online, Now, true, 7.7, 60.4));
        o.ShowDecimals = true;
        Assert.Equal("45.9°F · 60% · Light rain · Feels like 37.9°F", o.Describe(online, Now, true, 7.7, 60.4));
        o.ShowHumidityDecimals = true;
        Assert.Equal("45.9°F · 60.4% · Light rain · Feels like 37.9°F", o.Describe(online, Now, true, 7.7, 60.4));
        o.ShowDecimals = false;
        Assert.Equal("46°F · 60.4% · Light rain · Feels like 38°F", o.Describe(online, Now, true, 7.7, 60.4));
        o.ShowDecimals = true;
        Assert.Equal("41.0°F · 87% · Light rain · Feels like 37.9°F", o.Describe(online, Now, true)); // (quiet: Open-Meteo's)
        // What the sensor sent in °F comes back the same
        foreach (var sent in (double[])[41.2, 0.1, -3.7, 99.9])
            Assert.StartsWith(FormattableString.Invariant($"{sent:0.0}°F"), o.Describe(null, Now, true, MqttSensor.Read(
                Encoding.UTF8.GetBytes(FormattableString.Invariant($"{sent}")), new SensorSource(new MqttServer("b", 1883, false, "", ""), "t", "", TemperatureUnit.Fahrenheit), SensorKind.Temperature).Value));
        o.TemperatureUnit = TemperatureUnit.Celsius;
        Assert.StartsWith("7.7°C", o.Describe(online, Now, true, 7.7));
    }

    [Fact]
    public void Your_own_text_before_the_temperature_and_the_humidity()
    {
        var o = Options();
        o.ShowHumidity = o.OwnHumidity = true;
        o.TemperatureText = "Outside";
        Assert.Equal("Outside 46°F · 60% · Light rain", o.Describe(Online, Now, true, 7.7, 60));
        o.HumidityText = " Humidity: ";
        Assert.Equal("Outside 46°F · Humidity: 60% · Light rain", o.Describe(Online, Now, true, 7.7, 60));
        o.TemperatureText = "  ";
        Assert.Equal("46°F · Humidity: 60% · Light rain", o.Describe(Online, Now, true, 7.7, 60));
        o.ShowTemperature = false;
        Assert.Equal("Humidity: 60% · Light rain", o.Describe(Online, Now, true, 7.7, 60));
        o.OnlineWhenSensorQuiet = false;
        Assert.Equal("Light rain", o.Describe(Online, Now, true)); // (no value, so no text for it)

        // Open-Meteo's humidity, too
        o.OwnHumidity = false;
        Assert.Equal("Humidity: 87% · Light rain", o.Describe(Online with { HumidityPercent = 87 }, Now, true));

        o.HumidityText = "a\r\nb" + new string('x', 100);
        Assert.Equal(WeatherOptions.LongestText, o.HumidityText.Length);
        Assert.StartsWith("a  bx", o.HumidityText);
    }

    [Fact]
    public async Task Text_with_a_percent_or_a_backslash_is_safe_in_recordings()
    {
        using var broker = new PracticeBroker();
        broker.Kept[Topic] = "7"u8.ToArray();
        using var sensor = new MqttSensor(SensorKind.Temperature);
        sensor.SetSource(new SensorSource(On(broker), Topic, "", TemperatureUnit.Celsius));
        await Until(() => MqttSensor.Current(SensorKind.Temperature) == 7, "a reading");
        var clock = new TimestampOverlay { Weather = Options(place: false) };
        clock.Weather.TemperatureText = @"100% C:\ %{pts}";
        Assert.Equal(@"100\% C:\\ \%{pts} 45°F", clock.WeatherFfmpegText());
    }

    [Fact]
    public void Only_the_humidity_from_your_own_sensor()
    {
        var o = Options();
        o.OwnTemperature = o.ShowConditions = false;
        o.ShowHumidity = o.OwnHumidity = true;
        var online = Online with { HumidityPercent = 87 };
        Assert.Equal("41°F · 60%", o.Describe(online, Now, true, null, 60));
        Assert.Equal("41°F · 87%", o.Describe(online, Now, true));
        o.OnlineWhenSensorQuiet = false;
        Assert.Equal("41°F", o.Describe(online, Now, true));
        Assert.True(o.NeedsWeatherWith(null, 60)); // (the temperature)
        o.ShowTemperature = false;
        Assert.False(o.NeedsWeatherWith(null, 60));
        o.OnlineWhenSensorQuiet = true;
        Assert.True(o.NeedsWeatherWith(null));

        o.Latitude = o.Longitude = null;
        Assert.True(o.IsOn);
        Assert.False(o.NeedsPlace);
        Assert.Equal("60%", o.Describe(null, Now, true, null, 60));
    }

    [Fact]
    public void It_needs_no_place_and_no_internet()
    {
        var o = Options(place: false);
        Assert.True(o.IsOn);
        Assert.False(o.NeedsWeatherWith(null));
        Assert.Equal("46°F", o.Describe(null, Now, true, ownCelsius: 7.7));
        o.ShowTemperature = false;
        Assert.False(o.IsOn);

        o = Options();
        Assert.True(o.NeedsWeatherWith(7.7)); // (the conditions)
        o.ShowConditions = false;
        Assert.False(o.NeedsWeatherWith(7.7));
        Assert.True(o.NeedsWeatherWith(null));
        o.OnlineWhenSensorQuiet = false;
        Assert.False(o.NeedsWeatherWith(null));
    }

    [Fact]
    public void The_broker_and_its_sign_in_are_masked_in_the_log()
    {
        LogPrivacy.AddPrivateHost("example-broker.lan");
        LogPrivacy.AddPrivateWord("example-login", LogPrivacy.LoginMark);
        var masked = LogPrivacy.Scrub("mqtt://someone:secret@other-broker:1883 example-broker.lan example-login 192.0.2.20:1883 the MQTT broker");
        Assert.Equal($"mqtt://{LogPrivacy.LoginMark}@{LogPrivacy.HostMark}:1883 {LogPrivacy.HostMark} {LogPrivacy.LoginMark} {LogPrivacy.IpMark}:1883 the MQTT broker", masked);
    }

    [Fact]
    public void An_old_reading_is_not_shown()
    {
        var reading = new SensorReading(5, Now, Kept: false);
        Assert.True(reading.IsRecentAt(Now.AddMinutes(70)));
        Assert.False(reading.IsRecentAt(Now.AddMinutes(80)));
    }
}
