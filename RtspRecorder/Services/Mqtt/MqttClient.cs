using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace RtspRecorder.Services.Mqtt;

/// <summary>An MQTT broker, such as Home Assistant's Mosquitto, and how to sign in to it.</summary>
public sealed record MqttServer(string Host, int Port, bool Tls, string User, string Password)
{
    public const int DefaultPort = 1883, DefaultTlsPort = 8883;

    /// <summary>Home Assistant's web page: the port people know, but MQTT is never there.</summary>
    public const int HomeAssistantPort = 8123;

    /// <summary>
    /// The host, and the port if there's one, in what was typed or pasted: "192.168.1.20", "homeassistant.local:1883",
    /// "mqtt://broker:1883" (or Home Assistant's own address, http://homeassistant.local:8123: its port isn't MQTT's).
    /// </summary>
    public static (string Host, int? Port, bool? Tls) ParseAddress(string? text)
    {
        text = text?.Trim() ?? "";
        bool? tls = null;
        bool portCounts = true;
        int scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            switch (text[..scheme].ToLowerInvariant())
            {
                case "mqtt" or "tcp": tls = false; break;
                case "mqtts" or "ssl" or "tls": tls = true; break;
                default: portCounts = false; break; // (a web page's port)
            }
            text = text[(scheme + 3)..];
        }
        int end = text.IndexOfAny(['/', '?', '#']);
        if (end >= 0) text = text[..end];
        int login = text.LastIndexOf('@');
        if (login >= 0) text = text[(login + 1)..];

        int? port = null;
        int colon = text.LastIndexOf(':');
        // (an IPv6 address has colons of its own: a port follows it only after brackets)
        if (colon >= 0 && (text.IndexOf(':') == colon || (colon > 0 && text[colon - 1] == ']')))
        {
            if (int.TryParse(text[(colon + 1)..], out int number) && number is > 0 and <= 65535 && portCounts) port = number;
            text = text[..colon];
        }
        return (text.Trim().Trim('[', ']'), port, tls);
    }
}

/// <summary>A message on a topic. Kept: the broker had kept it from before (its age isn't known).</summary>
public sealed record MqttMessage(string Topic, byte[] Payload, bool Kept);

/// <summary>Why the broker couldn't be used, in words for the settings and the log (never with its address).</summary>
public sealed class MqttException(string message, bool refused = false) : Exception(message)
{
    /// <summary>The broker didn't accept the sign-in: trying again soon won't help.</summary>
    public bool Refused { get; } = refused;
}

/// <summary>
/// A connection to an MQTT broker that only listens: MQTT 3.1.1 (which every broker speaks), over TCP or TLS. It
/// signs in, subscribes, and hands out the messages; the app never publishes anything.
/// </summary>
public sealed class MqttClient : IDisposable
{
    /// <summary>How long the broker has to answer while connecting, signing in and subscribing.</summary>
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(10);

    /// <summary>Larger messages (pictures, say) are skipped.</summary>
    private const int LargestMessage = 256 * 1024;

    private const byte Connect = 0x10, ConnectAnswer = 0x20, Publish = 0x30, PublishAnswer = 0x40, Subscribe = 0x82,
        SubscribeAnswer = 0x90, Ping = 0xC0, Disconnect = 0xE0;

    private readonly TcpClient _tcp = new() { NoDelay = true };
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly TimeSpan _pingEvery;
    private Stream _stream = Stream.Null;
    private ushort _lastId;
    private long _lastSent = Environment.TickCount64;

    /// <summary>Messages that came in while waiting for the answer to a subscription (kept ones often do).</summary>
    private readonly Queue<MqttMessage> _early = new();

    private MqttClient(TimeSpan pingEvery) => _pingEvery = pingEvery;

    /// <summary>Connects and signs in. Throws <see cref="MqttException"/> when that doesn't work.</summary>
    public static async Task<MqttClient> ConnectAsync(MqttServer server, CancellationToken token, TimeSpan? pingEvery = null)
    {
        var client = new MqttClient(pingEvery ?? TimeSpan.FromSeconds(30));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(AnswerTime);
        try
        {
            await client.SignInAsync(server, limit.Token).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            token.ThrowIfCancellationRequested();
            throw Explain(ex);
        }
    }

    private async Task SignInAsync(MqttServer server, CancellationToken token)
    {
        await _tcp.ConnectAsync(server.Host, server.Port, token).ConfigureAwait(false);
        _stream = _tcp.GetStream();
        if (server.Tls)
        {
            var secure = new SslStream(_stream);
            _stream = secure;
            try
            {
                await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = server.Host }, token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                throw new MqttException("a secure connection couldn't be made (is this the broker's port for TLS?)");
            }
        }

        // Protocol level 4 (MQTT 3.1.1), a new session each time, and a made-up name (nothing about this PC in it)
        bool user = server.User.Length > 0, password = user && server.Password.Length > 0;
        var body = new List<byte>();
        AddText(body, "MQTT");
        body.Add(4);
        body.Add((byte)(0x02 | (user ? 0x80 : 0) | (password ? 0x40 : 0)));
        AddNumber(body, (ushort)Math.Clamp(_pingEvery.TotalSeconds * 2, 5, 600));
        AddText(body, "ReadyRTSP" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)));
        if (user) AddText(body, server.User);
        if (password) AddText(body, server.Password);
        await SendAsync(Connect, body, token).ConfigureAwait(false);

        var (kind, answer) = await ReadAsync(token).ConfigureAwait(false);
        if (kind != ConnectAnswer || answer is not { Length: >= 2 })
            throw new MqttException("what answers at that address and port isn't an MQTT broker");
        switch (answer[1])
        {
            case 0: return;
            case 4: throw new MqttException("the broker refused the user name or password", refused: true);
            case 5:
                throw new MqttException(user ? "the broker refused the user name or password"
                    : "the broker needs a user name and password", refused: true);
            case 3: throw new MqttException("the broker isn't available right now");
            default: throw new MqttException("the broker refused the connection", refused: true);
        }
    }

    /// <summary>Asks for the messages on a topic (or a pattern: "#" is every topic). False when the broker doesn't allow it.</summary>
    public async Task<bool> SubscribeAsync(string topic, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(AnswerTime);
        try
        {
            ushort id = ++_lastId;
            var body = new List<byte>();
            AddNumber(body, id);
            AddText(body, topic);
            body.Add(0); // at most once: a reading that's lost is followed by the next one
            await SendAsync(Subscribe, body, limit.Token).ConfigureAwait(false);
            while (true)
            {
                var (kind, answer) = await ReadAsync(limit.Token).ConfigureAwait(false);
                if (kind == SubscribeAnswer && answer is { Length: >= 3 } && BinaryPrimitives.ReadUInt16BigEndian(answer) == id)
                    return answer[2] < 0x80;
                if (await MessageAsync(kind, answer, limit.Token).ConfigureAwait(false) is { } early) _early.Enqueue(early);
            }
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            throw Explain(ex);
        }
    }

    /// <summary>
    /// The next message, however long it takes. Meanwhile the broker gets a ping now and then: without one it ends the
    /// connection (even while its own messages keep coming), and when it doesn't answer them, this throws.
    /// </summary>
    public async Task<MqttMessage> ReceiveAsync(CancellationToken token)
    {
        if (_early.TryDequeue(out var early)) return early;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task reading = Task.CompletedTask;
        long heard = Environment.TickCount64;
        try
        {
            while (true)
            {
                var packet = ReadAsync(stop.Token);
                reading = packet;
                while (true)
                {
                    // By when something was last sent, not received
                    var due = _pingEvery - TimeSpan.FromMilliseconds(Environment.TickCount64 - _lastSent);
                    if (due <= TimeSpan.Zero)
                    {
                        if (!packet.IsCompleted && Environment.TickCount64 - heard > _pingEvery.TotalMilliseconds * 2.5)
                            throw new MqttException("the broker stopped answering");
                        await SendAsync(Ping, [], token).WaitAsync(AnswerTime, token).ConfigureAwait(false);
                        continue;
                    }
                    try
                    {
                        await packet.WaitAsync(due, token).ConfigureAwait(false);
                        break;
                    }
                    catch (TimeoutException)
                    {
                        // Time for a ping, unless something came in at that very moment
                        if (packet.IsCompleted) break;
                    }
                }
                var (kind, body) = await packet.ConfigureAwait(false);
                heard = Environment.TickCount64;
                if (await MessageAsync(kind, body, token).ConfigureAwait(false) is { } message) return message;
            }
        }
        catch (Exception ex)
        {
            stop.Cancel();
            _ = reading.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // (it ends with the connection)
            token.ThrowIfCancellationRequested();
            throw Explain(ex);
        }
    }

    /// <summary>The message in a packet, or null for another kind of packet, or a message too large to be a reading.</summary>
    private async Task<MqttMessage?> MessageAsync(byte kind, byte[]? body, CancellationToken token)
    {
        if ((kind & 0xF0) != Publish || body == null) return null;
        if (body.Length < 2) throw new MqttException("the broker sent something that isn't MQTT");
        int at = 2 + BinaryPrimitives.ReadUInt16BigEndian(body);
        int quality = kind >> 1 & 3;
        if (body.Length < at + (quality > 0 ? 2 : 0)) throw new MqttException("the broker sent something that isn't MQTT");
        var topic = Encoding.UTF8.GetString(body, 2, at - 2);
        if (quality > 0)
        {
            // (not asked for, but a broker that sends it this way waits for an answer)
            if (quality == 1) await SendAsync(PublishAnswer, body[at..(at + 2)], token).ConfigureAwait(false);
            at += 2;
        }
        return new MqttMessage(topic, body[at..], Kept: (kind & 1) != 0);
    }

    /// <summary>The next packet: its first byte, and what's in it (null when it's larger than the app reads).</summary>
    private async Task<(byte Kind, byte[]? Body)> ReadAsync(CancellationToken token)
    {
        var one = new byte[1];
        await _stream.ReadExactlyAsync(one, token).ConfigureAwait(false);
        byte kind = one[0];
        int length = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (shift > 21) throw new MqttException("what answers at that address and port isn't an MQTT broker");
            await _stream.ReadExactlyAsync(one, token).ConfigureAwait(false);
            length |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0) break;
        }
        if (length <= LargestMessage)
        {
            var body = new byte[length];
            await _stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
            return (kind, body);
        }
        var skipped = new byte[32 * 1024];
        while (length > 0)
        {
            int part = Math.Min(length, skipped.Length);
            await _stream.ReadExactlyAsync(skipped.AsMemory(0, part), token).ConfigureAwait(false);
            length -= part;
        }
        return (kind, null);
    }

    private async Task SendAsync(byte kind, IReadOnlyCollection<byte> body, CancellationToken token)
    {
        var packet = new List<byte>(body.Count + 5) { kind };
        int length = body.Count;
        do
        {
            byte part = (byte)(length & 0x7F);
            length >>= 7;
            packet.Add(length > 0 ? (byte)(part | 0x80) : part);
        }
        while (length > 0);
        packet.AddRange(body);
        await _sending.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(packet.ToArray(), token).ConfigureAwait(false);
            await _stream.FlushAsync(token).ConfigureAwait(false);
            _lastSent = Environment.TickCount64;
        }
        finally
        {
            _sending.Release();
        }
    }

    private static void AddNumber(List<byte> to, ushort number)
    {
        to.Add((byte)(number >> 8));
        to.Add((byte)number);
    }

    private static void AddText(List<byte> to, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > ushort.MaxValue) throw new MqttException("the topic, user name or password is too long", refused: true);
        AddNumber(to, (ushort)bytes.Length);
        to.AddRange(bytes);
    }

    /// <summary>Why it didn't work, in a few words, without the broker's address.</summary>
    private static MqttException Explain(Exception ex) => ex switch
    {
        MqttException known => known,
        OperationCanceledException or TimeoutException => new MqttException("no answer from the broker"),
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain or SocketError.NoRecovery } =>
            new MqttException("the broker's address wasn't found"),
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => new MqttException("nothing answers at that address and port"),
        SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.TimedOut } =>
            new MqttException("the broker can't be reached"),
        AuthenticationException { InnerException: null } =>
            new MqttException("the broker's certificate isn't trusted by this PC (its name or who issued it)"),
        AuthenticationException => new MqttException("a secure connection couldn't be made"),
        ArgumentException => new MqttException("that isn't an address"),
        EndOfStreamException or IOException or SocketException or ObjectDisposedException => new MqttException("the broker closed the connection"),
        _ => new MqttException("something unexpected went wrong (" + ex.GetType().Name + ")"),
    };

    public void Dispose()
    {
        try
        {
            // A proper goodbye if it can go out at once; the broker notices the closed connection anyway
            if (_tcp.Connected && _sending.Wait(0)) _stream.WriteAsync(new byte[] { Disconnect, 0 }).AsTask().Wait(200);
        }
        catch { /* already gone */ }
        try { _stream.Dispose(); } catch { /* already gone */ }
        _tcp.Dispose();
    }
}
