using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using RtspRecorder.Services.Detection;

namespace RtspRecorder.Services;

/// <summary>Alerts when something is found while recording (the Detection tab, Alerts).</summary>
public sealed class AlertSettings
{
    public const string DefaultServer = "https://ntfy.sh";

    /// <summary>A Windows notification on this PC (click it to watch in the viewer).</summary>
    public bool Windows { get; set; }

    /// <summary>A notification on a phone, through ntfy (an app for Android and iPhone, and a free service).</summary>
    public bool Phone { get; set; }

    public bool People { get; set; } = true;
    public bool Vehicles { get; set; }
    public bool Animals { get; set; }

    /// <summary>At most one alert per kind (person, vehicle, animal) in this many minutes.</summary>
    public int QuietMinutes { get; set; } = 5;

    /// <summary>The ntfy server: ntfy.sh, or your own.</summary>
    public string NtfyServer { get; set; } = DefaultServer;

    /// <summary>The ntfy topic the phone subscribes to. A random one is made the first time.</summary>
    public string NtfyTopic { get; set; } = "";

    /// <summary>An access token for a server that needs one (encrypted for the Windows account).</summary>
    public string? ProtectedNtfyToken { get; set; }

    /// <summary>Send a picture of what was found with the phone alert.</summary>
    public bool SendPicture { get; set; }

    [JsonIgnore]
    public string NtfyToken
    {
        get => AppSettings.Unprotect(ProtectedNtfyToken) ?? "";
        set => ProtectedNtfyToken = string.IsNullOrWhiteSpace(value) ? null : AppSettings.Protect(value.Trim());
    }

    [JsonIgnore] public bool Any => Windows || Phone;

    public bool Wants(DetectionCategory category) => category switch
    {
        DetectionCategory.Person => People,
        DetectionCategory.Vehicle => Vehicles,
        _ => Animals,
    };

    /// <summary>A topic that's hard to guess (on ntfy.sh, anyone who knows a topic's name can read it).</summary>
    public static string NewTopic()
    {
        const string letters = "abcdefghijkmnpqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(14);
        return "ready-rtsp-" + new string(bytes.Select(b => letters[b % letters.Length]).ToArray());
    }

    /// <summary>Topics are letters, digits, - and _ (up to 64).</summary>
    public static bool IsValidTopic(string? topic) =>
        !string.IsNullOrEmpty(topic) && topic.Length <= 64 && topic.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

/// <summary>Sends phone alerts through ntfy (https://ntfy.sh, or your own ntfy server), and keeps alerts from coming too often.</summary>
public sealed class AlertSender : IDisposable
{
    private readonly HttpClient _http;
    private readonly Dictionary<string, DateTime> _last = [];

    public AlertSender()
    {
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ReadyRTSPViewerRecorder/" + Updater.CurrentVersionText);
    }

    /// <summary>
    /// True (and remembered) if an alert of this kind may go out now: the last one was at least
    /// <paramref name="quiet"/> ago.
    /// </summary>
    public bool Due(string kind, TimeSpan quiet)
    {
        var now = DateTime.UtcNow;
        lock (_last)
        {
            if (_last.TryGetValue(kind, out var last) && now - last < quiet) return false;
            _last[kind] = now;
            return true;
        }
    }

    /// <summary>The ntfy address for the settings, or null (and why) when they're not usable.</summary>
    public static (Uri? Url, string? Problem) Address(AlertSettings s)
    {
        var server = (s.NtfyServer ?? "").Trim().TrimEnd('/');
        if (server.Length == 0) server = AlertSettings.DefaultServer;
        if (!server.Contains("://", StringComparison.Ordinal)) server = "https://" + server;
        if (!Uri.TryCreate(server, UriKind.Absolute, out var baseUri) || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            return (null, "The ntfy server address isn't right.");
        if (!AlertSettings.IsValidTopic(s.NtfyTopic))
            return (null, "The topic can only have letters, digits, - and _ (up to 64).");
        return (new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/" + s.NtfyTopic), null);
    }

    /// <summary>
    /// Sends a phone alert. <paramref name="tags"/> are ntfy's emoji names, e.g. "bust_in_silhouette". Null when sent,
    /// otherwise why not.
    /// </summary>
    public async Task<string?> SendPhoneAsync(AlertSettings s, string title, string message, string tags, byte[]? picture,
        CancellationToken ct = default)
    {
        var (url, problem) = Address(s);
        if (url == null) return problem;
        try
        {
            using var request = new HttpRequestMessage(picture != null ? HttpMethod.Put : HttpMethod.Post, url);
            if (picture != null)
            {
                // The picture is the body; the words go in headers.
                request.Content = new ByteArrayContent(picture);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                request.Headers.TryAddWithoutValidation("X-Message", Ascii(message));
                request.Headers.TryAddWithoutValidation("X-Filename", "picture.jpg");
            }
            else
            {
                request.Content = new StringContent(message, Encoding.UTF8, "text/plain");
            }
            request.Headers.TryAddWithoutValidation("X-Title", Ascii(title));
            request.Headers.TryAddWithoutValidation("X-Tags", tags);
            request.Headers.TryAddWithoutValidation("X-Priority", "high");
            if (s.NtfyToken is { Length: > 0 } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return $"ntfy answered {(int)response.StatusCode} {response.ReasonPhrase}" +
                   (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                       ? " (it needs an access token, or the token isn't right)."
                       : body.Length is > 0 and < 300 ? ": " + body.Trim() : ".");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return "ntfy didn't answer in time.";
        }
        catch (HttpRequestException ex)
        {
            return "Couldn't reach ntfy: " + ex.Message;
        }
    }

    /// <summary>
    /// Header values must be ASCII: anything else (a camera name with accents, the narrow space in some times) goes
    /// MIME-encoded, which ntfy decodes.
    /// </summary>
    private static string Ascii(string text)
    {
        var clean = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return clean.All(c => c < 128)
            ? clean
            : "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(clean)) + "?=";
    }

    public static string TagsFor(DetectionCategory category) => category switch
    {
        DetectionCategory.Person => "bust_in_silhouette",
        DetectionCategory.Vehicle => "car",
        _ => "paw_prints",
    };

    public void Dispose() => _http.Dispose();
}
