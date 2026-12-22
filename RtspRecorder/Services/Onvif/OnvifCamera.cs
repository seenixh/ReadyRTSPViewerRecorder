using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Xml;
using System.Xml.Linq;

namespace RtspRecorder.Services.Onvif;

/// <summary>One of a camera's streams (a profile, in ONVIF's words): "Main stream", 2560 × 1440, H.265.</summary>
internal sealed record OnvifStream(string Profile, string Name, string Codec, int Width, int Height, double Fps, string Url, bool CanMove)
{
    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (Width > 0 && Height > 0) parts.Add($"{Width} × {Height}");
            if (Codec.Length > 0) parts.Add(Codec);
            if (Fps > 0) parts.Add($"{Fps.ToString("0.#", CultureInfo.CurrentCulture)} fps");
            if (CanMove) parts.Add("can be moved");
            return string.Join("  ·  ", parts);
        }
    }
}

/// <summary>A position saved in the camera.</summary>
internal sealed record PtzPreset(string Token, string Name);

/// <summary>What a camera can do when it comes to moving.</summary>
internal sealed record PtzInfo(bool PanTilt, bool Zoom, bool Home, IReadOnlyList<PtzPreset> Presets);

/// <summary>How fast to move: each from -1 (left, down, out) to 1 (right, up, in).</summary>
internal readonly record struct CameraMove(double Pan, double Tilt, double Zoom)
{
    public bool IsStill => Pan == 0 && Tilt == 0 && Zoom == 0;

    public static CameraMove Of(double pan, double tilt, double zoom)
    {
        static double Fit(double v) => double.IsFinite(v) ? Math.Clamp(Math.Round(v, 2), -1, 1) : 0;
        return new CameraMove(Fit(pan), Fit(tilt), Fit(zoom));
    }
}

/// <summary>
/// Talks to one ONVIF camera: its streams, and moving it. It only ever talks to the host it was opened with, and
/// signs in without sending the password (a digest of it, in the message or as HTTP Digest, whichever it takes).
/// </summary>
internal sealed class OnvifCamera : IDisposable
{
    private const int MostPresets = 100;
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(6);

    private readonly HttpClient _http;
    private readonly string _user, _password;
    private TimeSpan _clockOffset; // the camera's clock minus this PC's
    private long _clockReadAt;
    private Uri? _media, _ptz;
    private bool _media2;

    // For moving it (see PtzAsync)
    private string _profile = "";
    private (double Min, double Max) _panRange = (-1, 1), _tiltRange = (-1, 1), _zoomRange = (-1, 1);
    private bool _panTilt, _zoom;
    private TimeSpan _shortest = TimeSpan.Zero, _longest = TimeSpan.FromMinutes(1);

    private OnvifCamera(Uri service, string user, string password)
    {
        Service = service;
        _user = user;
        _password = password;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,          // it's on the home network
            AllowAutoRedirect = false, // (and stays there)
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        if (user.Length > 0)
            handler.Credentials = new CredentialCache { { new Uri(service.GetLeftPart(UriPartial.Authority)), "Digest", new NetworkCredential(user, password) } };
        _http = new HttpClient(handler) { Timeout = AnswerWithin, MaxResponseContentBufferSize = Soap.MaxAnswer };
    }

    public Uri Service { get; }
    public string Host => Service.Host;
    public bool HasPtz => _ptz != null;

    public void Dispose() => _http.Dispose();

    /// <summary>Is there an ONVIF camera at this address? (Asks it the time, which needs no signing in.)</summary>
    public static async Task<bool> IsThereAsync(Uri service, CancellationToken ct)
    {
        using var camera = new OnvifCamera(service, "", "");
        try
        {
            var answer = await camera.AskAsync(service, Soap.Device, new XElement(Soap.Device + "GetSystemDateAndTime"), signIn: false, ct).ConfigureAwait(false);
            return answer.First("SystemDateAndTime") != null;
        }
        catch (OnvifException ex)
        {
            return ex.SignIn; // (some want signing in even for that)
        }
    }

    /// <summary>Opens a camera: its clock (signing in goes by it) and where its services are.</summary>
    public static async Task<OnvifCamera> OpenAsync(Uri service, string? user, string? password, CancellationToken ct)
    {
        var camera = new OnvifCamera(service, user?.Trim() ?? "", password ?? "");
        try
        {
            await camera.ReadClockAsync(ct).ConfigureAwait(false);
            await camera.ReadServicesAsync(ct).ConfigureAwait(false);
            return camera;
        }
        catch
        {
            camera.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------ what it has

    private async Task ReadClockAsync(CancellationToken ct)
    {
        _clockReadAt = Environment.TickCount64;
        try
        {
            var answer = await AskAsync(Service, Soap.Device, new XElement(Soap.Device + "GetSystemDateAndTime"), signIn: false, ct).ConfigureAwait(false);
            if (answer.First("UTCDateTime") is not { } utc) return;
            int N(string name) => (int)(Soap.Number(utc.First(name).Text()) ?? -1);
            var time = new DateTime(N("Year"), N("Month"), N("Day"), N("Hour"), N("Minute"), Math.Min(59, N("Second")), DateTimeKind.Utc);
            _clockOffset = time - DateTime.UtcNow;
        }
        catch (ArgumentOutOfRangeException)
        {
            // A clock that makes no sense: this PC's is used.
        }
        catch (OnvifException ex) when (!ex.Unreachable)
        {
            // It doesn't say: this PC's clock is used.
        }
    }

    private async Task ReadServicesAsync(CancellationToken ct)
    {
        OnvifException? why = null;
        try
        {
            var answer = await AskAsync(Service, Soap.Device,
                new XElement(Soap.Device + "GetServices", new XElement(Soap.Device + "IncludeCapability", "false")), signIn: true, ct).ConfigureAwait(false);
            foreach (var s in answer.All("Service"))
            {
                var at = Here(s.Child("XAddr").Text());
                var space = s.Child("Namespace").Text();
                if (space == Soap.Media.NamespaceName) (_media, _media2) = (at, false);
                else if (space == Soap.Media2.NamespaceName && _media == null) (_media, _media2) = (at, true);
                else if (space == Soap.Ptz.NamespaceName) _ptz = at;
            }
        }
        catch (OnvifException ex) when (ex is { Unreachable: false, SignIn: false })
        {
            why = ex; // Older cameras have only GetCapabilities. (A wrong password isn't tried twice: some lock you out.)
        }
        if (_media != null) return;

        try
        {
            var answer = await AskAsync(Service, Soap.Device,
                new XElement(Soap.Device + "GetCapabilities", new XElement(Soap.Device + "Category", "All")), signIn: true, ct).ConfigureAwait(false);
            _media = Here(answer.First("Media").Child("XAddr").Text());
            _media2 = false;
            _ptz ??= Here(answer.First("PTZ").Child("XAddr").Text());
        }
        catch (OnvifException ex) when (!ex.Unreachable)
        {
            throw ex.SignIn ? ex : why ?? ex;
        }
        if (_media == null) throw new OnvifException("This device has no video streams to offer.");
    }

    // A service's address, at the host this camera answers at (whatever address it thinks it has)
    private Uri? Here(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? OnvifDiscovery.At(u, Host)
            : null;

    private async Task<List<XElement>> ProfilesAsync(CancellationToken ct)
    {
        var ns = _media2 ? Soap.Media2 : Soap.Media;
        var ask = new XElement(ns + "GetProfiles", _media2 ? new XElement(ns + "Type", "All") : null);
        var answer = await AskAsync(_media!, ns, ask, signIn: true, ct).ConfigureAwait(false);
        return answer.All("Profiles").Where(p => p.Attribute("token") != null).Take(32).ToList();
    }

    /// <summary>The camera's streams, the largest picture first.</summary>
    public async Task<IReadOnlyList<OnvifStream>> StreamsAsync(CancellationToken ct)
    {
        var list = new List<OnvifStream>();
        OnvifException? why = null;
        foreach (var p in await ProfilesAsync(ct).ConfigureAwait(false))
        {
            var video = p.First("VideoEncoderConfiguration") ?? p.First("VideoEncoder");
            if (video == null) continue; // (sound only, or not set up)
            var token = p.Attribute("token")!.Value;
            try
            {
                if (await StreamUrlAsync(token, ct).ConfigureAwait(false) is not { } url) continue;
                var size = video.Child("Resolution");
                list.Add(new OnvifStream(token,
                    p.Child("Name").Text() ?? token,
                    CodecName(video.Child("Encoding").Text()),
                    (int)(Soap.Number(size.Child("Width").Text()) ?? 0),
                    (int)(Soap.Number(size.Child("Height").Text()) ?? 0),
                    Soap.Number(video.First("FrameRateLimit").Text()) ?? 0,
                    url,
                    HasPtz && (p.First("PTZConfiguration") ?? p.First("PTZ")) != null));
            }
            catch (OnvifException ex) when (!ex.Unreachable)
            {
                why = ex; // the others may still have an address
            }
        }
        if (list.Count == 0) throw why ?? new OnvifException("This camera has no video streams set up.");
        return list.OrderByDescending(s => (long)s.Width * s.Height).ToList();
    }

    private async Task<string?> StreamUrlAsync(string profile, CancellationToken ct)
    {
        XDocument answer;
        if (_media2)
        {
            answer = await AskAsync(_media!, Soap.Media2, new XElement(Soap.Media2 + "GetStreamUri",
                new XElement(Soap.Media2 + "Protocol", "RtspUnicast"),
                new XElement(Soap.Media2 + "ProfileToken", profile)), signIn: true, ct).ConfigureAwait(false);
        }
        else
        {
            answer = await AskAsync(_media!, Soap.Media, new XElement(Soap.Media + "GetStreamUri",
                new XElement(Soap.Media + "StreamSetup",
                    new XElement(Soap.Schema + "Stream", "RTP-Unicast"),
                    new XElement(Soap.Schema + "Transport", new XElement(Soap.Schema + "Protocol", "RTSP"))),
                new XElement(Soap.Media + "ProfileToken", profile)), signIn: true, ct).ConfigureAwait(false);
        }
        return StreamAt(answer.First("Uri").Text(), Host);
    }

    /// <summary>
    /// The stream's address: at this camera's own host (some give an address from another network, or none), without
    /// a username and password in it. Null for anything but RTSP.
    /// </summary>
    internal static string? StreamAt(string? address, string host)
    {
        if (address == null) return null;
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0 || address[..scheme].ToLowerInvariant() is not ("rtsp" or "rtsps") || address.Any(char.IsWhiteSpace)) return null;
        int start = scheme + 3;
        int path = address.IndexOfAny(['/', '?', '#'], start);
        var authority = path < 0 ? address[start..] : address[start..path];
        var rest = path < 0 ? "/" : address[path..];
        authority = authority[(authority.LastIndexOf('@') + 1)..];
        int colon = authority.LastIndexOf(':');
        var port = colon > authority.LastIndexOf(']') && int.TryParse(authority[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n is > 0 and < 65536
            ? ":" + n.ToString(CultureInfo.InvariantCulture) : "";
        return address[..scheme].ToLowerInvariant() + "://" + host + port + rest;
    }

    private static string CodecName(string? encoding) => encoding?.ToUpperInvariant() switch
    {
        null => "",
        "H264" => "H.264",
        "H265" or "HEVC" => "H.265",
        var other => other,
    };

    // ------------------------------------------------------------------ moving it

    /// <summary>What the camera can do; null when it can't be moved.</summary>
    public async Task<PtzInfo?> PtzAsync(CancellationToken ct)
    {
        if (_ptz == null) return null;
        XElement? config = null;
        foreach (var p in await ProfilesAsync(ct).ConfigureAwait(false))
        {
            if ((p.First("PTZConfiguration") ?? p.First("PTZ")) is not { } c) continue;
            config = c;
            _profile = p.Attribute("token")!.Value;
            break;
        }
        if (config == null) return null;

        XDocument? options = null;
        if (config.Attribute("token")?.Value is { Length: > 0 } token)
            options = await TryAsync(() => AskAsync(_ptz, Soap.Ptz, new XElement(Soap.Ptz + "GetConfigurationOptions",
                new XElement(Soap.Ptz + "ConfigurationToken", token)), signIn: true, ct)).ConfigureAwait(false);
        if (options.First("Spaces") is { } spaces)
        {
            var move = spaces.Child("ContinuousPanTiltVelocitySpace");
            var zoom = spaces.Child("ContinuousZoomVelocitySpace");
            _panTilt = move != null;
            _zoom = zoom != null;
            _panRange = Range(move.Child("XRange"));
            _tiltRange = Range(move.Child("YRange"));
            _zoomRange = Range(zoom.Child("XRange"));
            _shortest = Span(options.First("PTZTimeout").Child("Min").Text()) ?? _shortest;
            _longest = Span(options.First("PTZTimeout").Child("Max").Text()) ?? _longest;
        }
        else
        {
            // It doesn't say: what its set-up mentions, or else what nearly every such camera can do
            _panTilt = config.Child("DefaultContinuousPanTiltVelocitySpace") != null;
            _zoom = config.Child("DefaultContinuousZoomVelocitySpace") != null;
            if (!_panTilt && !_zoom) _panTilt = true;
        }
        if (!_panTilt && !_zoom) return null;

        bool home = false;
        if (config.Child("NodeToken").Text() is { } node)
        {
            var answer = await TryAsync(() => AskAsync(_ptz, Soap.Ptz, new XElement(Soap.Ptz + "GetNode",
                new XElement(Soap.Ptz + "NodeToken", node)), signIn: true, ct)).ConfigureAwait(false);
            home = answer.First("HomeSupported").Text() is "true" or "1";
        }
        var saved = await TryAsync(() => AskAsync(_ptz, Soap.Ptz, new XElement(Soap.Ptz + "GetPresets",
            new XElement(Soap.Ptz + "ProfileToken", _profile)), signIn: true, ct)).ConfigureAwait(false);
        var presets = saved.All("Preset").Where(p => p.Attribute("token")?.Value is { Length: > 0 and <= 64 })
            .Take(MostPresets)
            .Select(p => new PtzPreset(p.Attribute("token")!.Value, Shorten(p.Child("Name").Text() ?? "Position " + p.Attribute("token")!.Value)))
            .ToList();
        return new PtzInfo(_panTilt, _zoom, home, presets);
    }

    private static string Shorten(string name) => name.Length > 60 ? name[..60] + "…" : name;

    /// <summary>
    /// Starts moving (or goes on), at these speeds; the camera stops by itself after <paramref name="atMost"/>
    /// unless it's told again.
    /// </summary>
    public Task MoveAsync(CameraMove move, TimeSpan atMost, CancellationToken ct)
    {
        if (atMost < _shortest) atMost = _shortest;
        if (atMost > _longest) atMost = _longest;
        var velocity = new XElement(Soap.Ptz + "Velocity",
            _panTilt ? new XElement(Soap.Schema + "PanTilt", new XAttribute("x", Scale(move.Pan, _panRange)), new XAttribute("y", Scale(move.Tilt, _tiltRange))) : null,
            _zoom ? new XElement(Soap.Schema + "Zoom", new XAttribute("x", Scale(move.Zoom, _zoomRange))) : null);
        return AskAsync(_ptz!, Soap.Ptz, new XElement(Soap.Ptz + "ContinuousMove",
            new XElement(Soap.Ptz + "ProfileToken", _profile), velocity,
            new XElement(Soap.Ptz + "Timeout", XmlConvert.ToString(atMost))), signIn: true, ct);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        try
        {
            await AskAsync(_ptz!, Soap.Ptz, new XElement(Soap.Ptz + "Stop",
                new XElement(Soap.Ptz + "ProfileToken", _profile),
                new XElement(Soap.Ptz + "PanTilt", "true"),
                new XElement(Soap.Ptz + "Zoom", "true")), signIn: true, ct).ConfigureAwait(false);
        }
        catch (OnvifException ex) when (!ex.Unreachable)
        {
            await MoveAsync(default, TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); // some only know "move at speed 0"
        }
    }

    /// <summary>Goes to a saved position (null: the home position).</summary>
    public Task GoToAsync(string? preset, CancellationToken ct) => AskAsync(_ptz!, Soap.Ptz, preset == null
        ? new XElement(Soap.Ptz + "GotoHomePosition", new XElement(Soap.Ptz + "ProfileToken", _profile))
        : new XElement(Soap.Ptz + "GotoPreset", new XElement(Soap.Ptz + "ProfileToken", _profile),
            new XElement(Soap.Ptz + "PresetToken", preset)), signIn: true, ct);

    internal static string Scale(double speed, (double Min, double Max) range) =>
        Soap.Number(speed >= 0 ? speed * Math.Abs(range.Max) : speed * Math.Abs(range.Min));

    private static (double, double) Range(XElement? r)
    {
        double min = Soap.Number(r.Child("Min").Text()) ?? -1, max = Soap.Number(r.Child("Max").Text()) ?? 1;
        return max > min ? (min, max) : (-1, 1);
    }

    private static TimeSpan? Span(string? text)
    {
        try { return text == null ? null : XmlConvert.ToTimeSpan(text); }
        catch (FormatException) { return null; }
        catch (OverflowException) { return null; }
    }

    // ------------------------------------------------------------------ asking

    private static async Task<XDocument?> TryAsync(Func<Task<XDocument>> ask)
    {
        try { return await ask().ConfigureAwait(false); }
        catch (OnvifException ex) when (!ex.Unreachable) { return null; }
    }

    private async Task<XDocument> AskAsync(Uri at, XNamespace ns, XElement body, bool signIn, CancellationToken ct)
    {
        try
        {
            return await AskOnceAsync(at, ns, body, signIn, ct).ConfigureAwait(false);
        }
        catch (OnvifException ex) when (ex.SignIn && signIn && _user.Length > 0 && Environment.TickCount64 - _clockReadAt > 60_000)
        {
            // It took this sign-in before: more likely one of the clocks was set. Once more, by the camera's clock now.
            await ReadClockAsync(ct).ConfigureAwait(false);
            return await AskOnceAsync(at, ns, body, signIn, ct).ConfigureAwait(false);
        }
    }

    private async Task<XDocument> AskOnceAsync(Uri at, XNamespace ns, XElement body, bool signIn, CancellationToken ct)
    {
        var security = signIn ? Soap.Security(_user, _password, DateTime.UtcNow + _clockOffset) : null;
        using var request = new HttpRequestMessage(HttpMethod.Post, at) { Content = new ByteArrayContent(Soap.Envelope(body, security)) };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            $"application/soap+xml; charset=utf-8; action=\"{ns.NamespaceName}/{body.Name.LocalName}\"");
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var answer = Soap.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (Soap.Fault(answer) is { } fault)
            {
                if (fault.SignIn || response.StatusCode is HttpStatusCode.Unauthorized) throw NotSignedIn();
                throw new OnvifException($"The camera said no: {fault.Reason}");
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw NotSignedIn();
            if (!response.IsSuccessStatusCode) throw new OnvifException($"The camera answered with an error ({(int)response.StatusCode}).");
            return answer.First("Body") != null ? answer! : throw new OnvifException("What answered there isn't an ONVIF camera.");
        }
        catch (HttpRequestException)
        {
            throw new OnvifException("The camera didn't answer.", unreachable: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OnvifException("The camera didn't answer in time.", unreachable: true);
        }
    }

    private OnvifException NotSignedIn() => new(_user.Length == 0
        ? "The camera wants a username and password."
        : "The camera didn't accept that username and password. (Some cameras have separate ones for ONVIF, set in the camera's own settings.)", signIn: true);
}
