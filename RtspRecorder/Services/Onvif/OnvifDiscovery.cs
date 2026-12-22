using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Xml.Linq;

namespace RtspRecorder.Services.Onvif;

/// <summary>A camera that answered: what it calls itself, its address, and where its ONVIF service is.</summary>
internal sealed record FoundCamera(string Name, string Model, string Host, Uri Service);

/// <summary>
/// Finding cameras: a question to everyone on the home network (WS-Discovery, a multicast that doesn't leave it), which
/// ONVIF cameras answer with their name and address. Nothing is sent to the internet.
/// </summary>
internal static class OnvifDiscovery
{
    /// <summary>Only for tests (copies with their own settings folder): "127.0.0.1:3703" to ask only there.</summary>
    public const string TestVariable = "RTSPRECORDER_TEST_ONVIF";

    public const int Port = 3702;
    private static readonly IPEndPoint Everyone = new(IPAddress.Parse("239.255.255.250"), Port);
    private const int MostCameras = 200;

    /// <summary>
    /// Asks the network for cameras for as long as <paramref name="time"/>, telling of each one once as it answers
    /// (on a background thread). <paramref name="testTarget"/>: see <see cref="TestVariable"/>.
    /// </summary>
    public static async Task FindAsync(TimeSpan time, Action<FoundCamera> found, string? testTarget, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Tell(FoundCamera camera)
        {
            lock (seen)
            {
                if (seen.Count >= MostCameras || !seen.Add(camera.Host)) return;
            }
            found(camera);
        }

        if (testTarget != null)
        {
            if (IPEndPoint.TryParse(testTarget, out var only) && IPAddress.IsLoopback(only.Address))
                await AskAsync(IPAddress.Loopback, only, time, Tell, ct).ConfigureAwait(false);
            return;
        }
        // On every network this PC is on (Wi-Fi, a cable, a separate network for cameras)
        await Task.WhenAll(LocalAddresses().Select(address => AskAsync(address, Everyone, time, Tell, ct))).ConfigureAwait(false);
    }

    /// <summary>Asks one address whether it's a camera; null when it doesn't answer.</summary>
    public static async Task<FoundCamera?> AskOneAsync(IPAddress address, TimeSpan time, CancellationToken ct, int port = Port)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return null;
        FoundCamera? camera = null;
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var from = IPAddress.IsLoopback(address) ? IPAddress.Loopback : IPAddress.Any;
        await AskAsync(from, new IPEndPoint(address, port), time, c =>
        {
            camera ??= c;
            done.Cancel();
        }, done.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return camera;
    }

    private static List<IPAddress> LocalAddresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || !nic.SupportsMulticast) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                list.AddRange(nic.GetIPProperties().UnicastAddresses
                    .Select(a => a.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork));
            }
        }
        catch (NetworkInformationException)
        {
            // No network information: nothing to ask on.
        }
        return list.Distinct().ToList();
    }

    private static async Task AskAsync(IPAddress from, IPEndPoint to, TimeSpan time, Action<FoundCamera> found, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(time);
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(from, 0));
            if (to.Address.Equals(Everyone.Address))
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, from.GetAddressBytes());
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1); // this network only
            }
            var asking = SendProbesAsync(socket, to, limit.Token);
            var buffer = new byte[65536];
            while (!limit.IsCancellationRequested)
            {
                SocketReceiveFromResult got;
                try
                {
                    got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), limit.Token).ConfigureAwait(false);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    continue; // Windows' way of saying nobody listens there (asked again, or the time runs out)
                }
                if (Read(buffer.AsMemory(0, got.ReceivedBytes), ((IPEndPoint)got.RemoteEndPoint).Address) is { } camera) found(camera);
            }
            await asking.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Time's up, or this network can't be asked on (a VPN's, for one): the others still are.
        }
    }

    // UDP gets lost, so it's asked a few times; cameras of the first kind answer the first question, some only the second
    private static async Task SendProbesAsync(Socket socket, IPEndPoint to, CancellationToken ct)
    {
        foreach (int wait in new[] { 0, 250, 700, 1500 })
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
            foreach (bool video in new[] { true, false })
                await socket.SendToAsync(Probe(Guid.NewGuid(), video), SocketFlags.None, to, ct).ConfigureAwait(false);
        }
    }

    internal static byte[] Probe(Guid id, bool video)
    {
        var types = video ? new XElement(Soap.Discovery + "Types", new XAttribute(XNamespace.Xmlns + "dn", Soap.NetworkWsdl), "dn:NetworkVideoTransmitter")
                          : new XElement(Soap.Discovery + "Types", new XAttribute(XNamespace.Xmlns + "tds", Soap.Device), "tds:Device");
        return Soap.Envelope(new XElement(Soap.Discovery + "Probe", types),
            new XElement(Soap.Addressing + "MessageID", "uuid:" + id),
            new XElement(Soap.Addressing + "To", "urn:schemas-xmlsoap-org:ws:2005:04:discovery"),
            new XElement(Soap.Addressing + "Action", "http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe"));
    }

    /// <summary>
    /// A camera's answer. Its service is always at the address the answer came from: an answer can't point somewhere
    /// else (and one that names an address from another network still works).
    /// </summary>
    internal static FoundCamera? Read(ReadOnlyMemory<byte> data, IPAddress sender)
    {
        if (Soap.Parse(data) is not { } answer) return null;
        foreach (var match in answer.All("ProbeMatch"))
        {
            var addresses = (match.Child("XAddrs").Text() ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(a => Uri.TryCreate(a, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) ? u : null)
                .OfType<Uri>().ToList();
            if (addresses.Count == 0) continue;
            var scopes = (match.Child("Scopes").Text() ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // Printers and Windows PCs answer such questions too: only what says it's ONVIF counts
            bool onvif = scopes.Any(s => s.Contains("onvif", StringComparison.OrdinalIgnoreCase)) ||
                         addresses.Any(a => a.AbsolutePath.Contains("onvif", StringComparison.OrdinalIgnoreCase)) ||
                         (match.Child("Types").Text() ?? "").Contains("NetworkVideoTransmitter", StringComparison.OrdinalIgnoreCase);
            if (!onvif) continue;
            var best = addresses.OrderBy(a => a.Scheme == Uri.UriSchemeHttp ? 0 : 1)
                .ThenBy(a => a.Host == sender.ToString() ? 0 : 1).First();
            string name = Scope(scopes, "name"), model = Scope(scopes, "hardware");
            if (name.Length == 0) name = model.Length > 0 ? model : "Camera";
            return new FoundCamera(name, model == name ? "" : model, sender.ToString(), At(best, sender.ToString()));
        }
        return null;
    }

    /// <summary>The same service at another host.</summary>
    internal static Uri At(Uri service, string host) => new UriBuilder(service) { Host = host, UserName = "", Password = "" }.Uri;

    // "onvif://www.onvif.org/name/Front%20Door" → "Front Door"
    private static string Scope(string[] scopes, string kind)
    {
        string start = $"onvif://www.onvif.org/{kind}/";
        var value = scopes.FirstOrDefault(s => s.StartsWith(start, StringComparison.OrdinalIgnoreCase))?[start.Length..] ?? "";
        value = string.Concat(Uri.UnescapeDataString(value).Replace('_', ' ').Where(c => !char.IsControl(c))).Trim();
        return value.Length > 60 ? value[..60] + "…" : value;
    }
}
