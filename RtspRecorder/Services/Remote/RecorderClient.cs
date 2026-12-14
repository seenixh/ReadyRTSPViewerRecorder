using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using RtspRecorder.Services.Web;

namespace RtspRecorder.Services.Remote;

/// <summary>The recording PC asked to sign in again (the password changed, or the sign-in ran out).</summary>
internal sealed class SignInNeededException() : Exception("Please sign in again.");

internal enum SignInResult
{
    Ok,
    /// <summary>Nothing answered (off, another network, web page turned off).</summary>
    Unreachable,
    /// <summary>Wrong password, or too many wrong ones for now.</summary>
    Refused,
    /// <summary>Something else answered, or its web page has no password yet.</summary>
    NotTheApp,
}

/// <summary>
/// The viewer app's line to a PC running the full app: its web page's API (the same one the browser page uses),
/// signed in with the page's password.
/// </summary>
internal sealed partial class RecorderClient : IDisposable
{
    public const string AppName = "Ready RTSP Viewer/Recorder";

    private readonly HttpClient _http;
    private readonly HttpClient _longHttp; // clips: same sign-in, no 20 s limit

    public RecorderClient(Uri baseUri)
    {
        BaseUri = baseUri;
        var cookies = new CookieContainer();
        _http = NewHttpClient(baseUri, TimeSpan.FromSeconds(20), cookies);
        _longHttp = NewHttpClient(baseUri, TimeSpan.FromMinutes(15), cookies);
    }

    /// <summary>http://host:port/</summary>
    public Uri BaseUri { get; }

    /// <summary>"192.168.1.20:8080" (what's shown).</summary>
    public string Address => BaseUri.Authority;

    private static HttpClient NewHttpClient(Uri? baseUri, TimeSpan timeout, CookieContainer? cookies)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = cookies != null,
            CookieContainer = cookies ?? new CookieContainer(),
            ConnectTimeout = TimeSpan.FromSeconds(Math.Min(5, timeout.TotalSeconds)),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseProxy = false, // it's on the home network (or a VPN), never behind the PC's web proxy
        };
        var http = new HttpClient(handler) { Timeout = timeout };
        if (baseUri != null) http.BaseAddress = baseUri;
        http.DefaultRequestHeaders.UserAgent.ParseAdd(WebJson.ViewerAppAgent + Updater.CurrentVersionText);
        http.DefaultRequestHeaders.Add("X-Requested-With", "rrvr");
        return http;
    }

    // ------------------------------------------------------------------ the address

    /// <summary>
    /// Reads what was typed: "192.168.1.20", "192.168.1.20:8080", "my-pc", "http://my-pc:8080/" … Without a port,
    /// the web page's usual one (8080). Null if it isn't an address.
    /// </summary>
    public static Uri? ParseAddress(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return null;
        bool hasScheme = text.Contains("://", StringComparison.Ordinal);
        if (!Uri.TryCreate(hasScheme ? text : "http://" + text, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (uri.Host.Length == 0) return null;
        int port = ExplicitPort().IsMatch(text) ? uri.Port : WebAccessSettings.DefaultPort;
        return new UriBuilder(uri.Scheme, uri.Host, port, "/").Uri;
    }

    [GeneratedRegex(@"^(?:[a-z]+://)?(?:\[[^\]]*\]|[^/:?#\[\]]+):\d+(?:[/?#]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitPort();

    // ------------------------------------------------------------------ signing in

    internal sealed record SessionInfo(bool SignedIn, bool HasPassword, string? App);

    /// <summary>Signs in to the recording PC's web page; the message says what's wrong, for the connect window.</summary>
    public async Task<(SignInResult Result, string? Message)> SignInAsync(string password, CancellationToken ct)
    {
        SessionInfo? session;
        try
        {
            session = await GetAsync<SessionInfo>("api/session", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            return (SignInResult.Unreachable, ct.IsCancellationRequested ? "Cancelled." : $"Couldn't reach {Address}. {Describe(ex)}");
        }
        if (session.App != AppName)
            return (SignInResult.NotTheApp, $"{Address} answered, but it isn't the web page of Ready RTSP Viewer/Recorder.");
        if (!session.HasPassword)
            return (SignInResult.NotTheApp, "The web page on that PC has no password yet. Set one there first (Settings tab, Web access).");

        try
        {
            using var response = await _http.PostAsJsonAsync("api/login", new { password, remember = true }, WebJson.Options, ct)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return (SignInResult.Ok, null);
            var error = await ErrorOf(response, ct).ConfigureAwait(false);
            return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests
                ? (SignInResult.Refused, error)
                : (SignInResult.Unreachable, error);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (SignInResult.Unreachable, ct.IsCancellationRequested ? "Cancelled." : $"Couldn't sign in. {Describe(ex)}");
        }
    }

    // ------------------------------------------------------------------ requests

    public async Task<T> GetAsync<T>(string pathAndQuery, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(pathAndQuery, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new SignInNeededException();
        if (!response.IsSuccessStatusCode) throw new HttpRequestException(await ErrorOf(response, ct).ConfigureAwait(false));
        return await response.Content.ReadFromJsonAsync<T>(WebJson.Options, ct).ConfigureAwait(false)
               ?? throw new JsonException("The answer was empty.");
    }

    /// <summary>Null when done, otherwise why not.</summary>
    public async Task<string?> PostAsync(string path, object body, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(path, body, WebJson.Options, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new SignInNeededException();
            return response.IsSuccessStatusCode ? null : await ErrorOf(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return $"Couldn't reach {Address}. {Describe(ex)}";
        }
    }

    public async Task<JsonElement> PostForJsonAsync(string path, object body, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync(path, body, WebJson.Options, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new SignInNeededException();
        if (!response.IsSuccessStatusCode) throw new HttpRequestException(await ErrorOf(response, ct).ConfigureAwait(false));
        return await response.Content.ReadFromJsonAsync<JsonElement>(WebJson.Options, ct).ConfigureAwait(false);
    }

    /// <summary>Bytes (a picture); null when there aren't any.</summary>
    public async Task<byte[]?> GetBytesAsync(string pathAndQuery, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(pathAndQuery, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new SignInNeededException();
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Saves an answer (a clip) to a file: null when saved, otherwise why not.</summary>
    public async Task<string?> DownloadAsync(string pathAndQuery, string file, CancellationToken ct = default)
    {
        var part = file + ".part";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
            // Making a long clip takes a while before the first byte comes.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(10));
            using var response = await _longHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return "Please sign in again.";
            if (!response.IsSuccessStatusCode) return await ErrorOf(response, ct).ConfigureAwait(false);
            await using (var output = File.Create(part))
                await response.Content.CopyToAsync(output, cts.Token).ConfigureAwait(false);
            File.Move(part, file);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return ct.IsCancellationRequested ? "Stopped." : $"Couldn't get it from {Address}. {Describe(ex)}";
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { /* left behind */ }
        }
    }

    /// <summary>A media address with the media key in it (video players can't send the sign-in cookie).</summary>
    public string MediaUrl(string path, string? query, string key) =>
        new Uri(BaseUri, path + "?" + (string.IsNullOrEmpty(query) ? "" : query + "&") + "k=" + Uri.EscapeDataString(key)).AbsoluteUri;

    private static async Task<string> ErrorOf(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(WebJson.Options, ct).ConfigureAwait(false);
            if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var error) &&
                error.GetString() is { Length: > 0 } text)
                return text;
        }
        catch
        {
            // Not one of the app's answers.
        }
        return $"The answer was {(int)response.StatusCode} {response.ReasonPhrase}.";
    }

    internal static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => "It didn't answer in time.",
        HttpRequestException { InnerException: SocketException s } => s.SocketErrorCode switch
        {
            SocketError.ConnectionRefused => "Nothing answered on that port: is the web page turned on there (Settings tab, Web access)?",
            SocketError.HostNotFound or SocketError.NoData => "That PC name wasn't found on the network.",
            SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable =>
                "The PC didn't answer: is it on, and is this PC on the same network?",
            _ => s.Message.TrimEnd('.') + ".",
        },
        _ => ex.Message.TrimEnd('.') + ".",
    };

    public void Dispose()
    {
        _http.Dispose();
        _longHttp.Dispose();
    }

    // ------------------------------------------------------------------ finding the recording PC

    /// <summary>A PC on the network whose web page answered.</summary>
    internal sealed record FoundRecorder(string Address, string? Name, bool HasPassword);

    /// <summary>
    /// Looks for PCs whose web page answers on <paramref name="port"/>: on this PC's home network (the networks with
    /// a router; up to 510 addresses each), and on this PC itself.
    /// </summary>
    public static async Task<List<FoundRecorder>> FindAsync(int port, CancellationToken ct)
    {
        var networks = new List<(UnicastIPAddressInformation Address, bool HasRouter)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var properties = nic.GetIPProperties();
            bool hasRouter = properties.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (unicast.Address.GetAddressBytes() is [169, 254, ..]) continue; // no network there (no DHCP answer)
                networks.Add((unicast, hasRouter));
            }
        }
        // Virtual machines' and VPN adapters' networks have no router: only looked at when nothing else is there.
        if (networks.Any(n => n.HasRouter)) networks.RemoveAll(n => !n.HasRouter);

        var candidates = new List<IPAddress> { IPAddress.Loopback };
        foreach (var (unicast, _) in networks)
        {
            int prefix = Math.Max(unicast.PrefixLength, 23); // a /16 would be 65,000 addresses: look nearby only
            if (prefix >= 31) continue;
            uint own = ToUInt(unicast.Address);
            uint mask = uint.MaxValue << (32 - prefix);
            uint network = own & mask, broadcast = network | ~mask;
            for (uint a = network + 1; a < broadcast; a++)
                if (a != own) candidates.Add(FromUInt(a));
        }

        using var http = NewHttpClient(null, TimeSpan.FromSeconds(1.5), null);
        using var gate = new SemaphoreSlim(128);
        var found = new List<FoundRecorder>();
        var tasks = candidates.Distinct().Select(async address =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var uri = new UriBuilder("http", address.ToString(), port, "/api/session").Uri;
                var session = await http.GetFromJsonAsync<SessionInfo>(uri, WebJson.Options, ct).ConfigureAwait(false);
                if (session?.App != AppName) return;
                string? name = null;
                if (!IPAddress.IsLoopback(address))
                {
                    try
                    {
                        using var dnsTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        dnsTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                        name = (await Dns.GetHostEntryAsync(address.ToString(), dnsTimeout.Token).ConfigureAwait(false)).HostName;
                        if (name == address.ToString()) name = null;
                    }
                    catch
                    {
                        // No name for it: the address will do.
                    }
                }
                lock (found) found.Add(new FoundRecorder($"{address}:{port}", name, session.HasPassword));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Nothing there (or not the app).
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return found.OrderBy(f => IPAddress.IsLoopback(IPAddress.Parse(f.Address[..f.Address.LastIndexOf(':')])))
                    .ThenBy(f => f.Address, StringComparer.Ordinal).ToList();
    }

    private static uint ToUInt(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static IPAddress FromUInt(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}
