using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>
/// A small MQTT broker on this PC for the tests: takes sign-ins (checking the user name and password when it has them),
/// answers subscriptions and pings, and sends what it's told to. It writes the packets by hand from the MQTT 3.1.1
/// standard, so the app's client isn't checked against its own code.
/// </summary>
internal sealed class PracticeBroker : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<TcpClient, bool> _clients = new();
    private readonly CancellationTokenSource _stop = new();

    public string? User { get; init; }
    public string? Password { get; init; }
    /// <summary>Topics that may not be subscribed to.</summary>
    public string[] Forbidden { get; init; } = [];
    /// <summary>Kept messages, sent to everyone who subscribes.</summary>
    public ConcurrentDictionary<string, byte[]> Kept { get; } = new();
    public ConcurrentQueue<string> Subscriptions { get; } = new();
    public int SignIns;
    public int Pings;
    /// <summary>The broker hangs: it takes what's sent, but answers nothing.</summary>
    public volatile bool Silent;

    public int Port { get; }

    public PracticeBroker()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true) { var client = await _listener.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => ServeAsync(client)); }
            }
            catch { /* stopped */ }
        });
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            while (true)
            {
                var (first, body) = await ReadAsync(stream);
                if (Silent) continue;
                switch (first)
                {
                    case 0x10: // CONNECT
                        Interlocked.Increment(ref SignIns);
                        Assert.Equal("MQTT", TextAt(body, 0, out int at));
                        Assert.Equal(4, body[at]);
                        byte flags = body[at + 1];
                        at += 4;
                        Assert.NotEqual("", TextAt(body, at, out at)); // the client's name
                        string? user = (flags & 0x80) != 0 ? TextAt(body, at, out at) : null;
                        string? password = (flags & 0x40) != 0 ? TextAt(body, at, out at) : null;
                        Assert.Equal(body.Length, at);
                        bool fine = User == null || (user == User && password == Password);
                        await stream.WriteAsync(new byte[] { 0x20, 2, 0, (byte)(fine ? 0 : user == null ? 5 : 4) });
                        if (!fine) { client.Dispose(); return; }
                        break;
                    case 0x82: // SUBSCRIBE
                        var topic = TextAt(body, 2, out int end);
                        Assert.Equal(0, body[end]);
                        bool allowed = !Forbidden.Contains(topic);
                        // (a broker may send the kept messages before it answers the subscription)
                        var kept = allowed ? Kept.Where(k => topic == "#" || topic == k.Key).ToList() : [];
                        foreach (var (name, payload) in kept.Take(1)) await stream.WriteAsync(Message(name, payload, keep: true));
                        await stream.WriteAsync(new byte[] { 0x90, 3, body[0], body[1], (byte)(allowed ? 0 : 0x80) });
                        foreach (var (name, payload) in kept.Skip(1)) await stream.WriteAsync(Message(name, payload, keep: true));
                        if (allowed) _clients[client] = true;
                        Subscriptions.Enqueue(topic);
                        break;
                    case 0xC0: // PINGREQ
                        Interlocked.Increment(ref Pings);
                        await stream.WriteAsync(new byte[] { 0xD0, 0 });
                        break;
                    case 0xE0: // DISCONNECT
                        client.Dispose();
                        return;
                    default:
                        throw new InvalidOperationException($"unexpected packet {first:X2}");
                }
            }
        }
        catch { client.Dispose(); }
        finally { _clients.TryRemove(client, out _); }
    }

    public void Send(string topic, string payload) => Send(topic, Encoding.UTF8.GetBytes(payload));

    public void Send(string topic, byte[] payload)
    {
        foreach (var client in _clients.Keys) client.GetStream().Write(Message(topic, payload, keep: false));
    }

    /// <summary>Every connection breaks, as when the broker restarts.</summary>
    public void DropEveryone()
    {
        foreach (var client in _clients.Keys) client.Dispose();
    }

    private static byte[] Message(string topic, byte[] payload, bool keep)
    {
        var name = Encoding.UTF8.GetBytes(topic);
        int length = 2 + name.Length + payload.Length;
        var packet = new List<byte> { (byte)(0x30 | (keep ? 1 : 0)) };
        do { packet.Add((byte)(length % 128 + (length >= 128 ? 128 : 0))); length /= 128; } while (length > 0);
        packet.Add((byte)(name.Length / 256));
        packet.Add((byte)(name.Length % 256));
        return [.. packet, .. name, .. payload];
    }

    private static string TextAt(byte[] body, int at, out int end)
    {
        int length = body[at] * 256 + body[at + 1];
        end = at + 2 + length;
        return Encoding.UTF8.GetString(body, at + 2, length);
    }

    private static async Task<(byte, byte[])> ReadAsync(NetworkStream stream)
    {
        var one = new byte[1];
        await stream.ReadExactlyAsync(one);
        byte first = one[0];
        int length = 0, times = 1;
        do { await stream.ReadExactlyAsync(one); length += (one[0] & 127) * times; times *= 128; } while (one[0] >= 128);
        var body = new byte[length];
        await stream.ReadExactlyAsync(body);
        return (first, body);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        DropEveryone();
    }
}
