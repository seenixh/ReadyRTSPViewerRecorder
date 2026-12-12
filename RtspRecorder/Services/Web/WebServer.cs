using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RtspRecorder.Services.Detection;

namespace RtspRecorder.Services.Web;

/// <summary>
/// The web page for watching and controlling the app from a browser (phone, tablet, another computer). Plain
/// HTTP on the home network, behind a password; addresses outside the home network are refused unless allowed.
/// </summary>
internal sealed class WebServer : IAsyncDisposable
{
    /// <summary>Only for tests: listen on this PC only (no firewall question, nothing reachable from the network).</summary>
    public const string LoopbackOnlyVariable = "RTSPRECORDER_WEB_LOOPBACK";

    private const string RequestedWithHeader = "X-Requested-With";
    private const string RequestedWithValue = "rrvr";

    internal static JsonSerializerOptions Json => WebJson.Options;

    private readonly IWebApp _app;
    private readonly WebAuth _auth;
    private readonly string? _passwordHash;
    private readonly bool _allowOutside;
    private readonly LiveStream _live;
    private readonly JpegLiveStream _jpegLive;
    private readonly Dictionary<string, (byte[] Bytes, string Type)> _files;
    private readonly SemaphoreSlim _playbacks = new(8);
    private WebApplication? _web;

    // The recordings folder, looked at again every few seconds.
    private readonly object _scanLock = new();
    private (string Folder, DateTime At, List<(string Path, DateTime Start, DateTime End, long Size)> Files)? _scan;

    private WebServer(IWebApp app, WebAccessSettings settings)
    {
        _app = app;
        _auth = new WebAuth(settings.SigningKey());
        _passwordHash = settings.PasswordHash;
        _allowOutside = settings.AllowOutsideNetwork;
        Port = settings.Port;
        _live = new LiveStream(app.LiveSourceAsync, app.Log);
        _jpegLive = new JpegLiveStream(app.LiveSourceAsync);
        _files = LoadPageFiles();
    }

    private int _streaming;          // live pictures, playbacks and downloads being sent now
    private long _lastStreamTicks;   // when the last one ended

    /// <summary>Someone is watching or downloading through the web page now (or was in the last 2 minutes).</summary>
    public bool InUse =>
        Volatile.Read(ref _streaming) > 0 ||
        DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastStreamTicks) < TimeSpan.FromMinutes(2).Ticks;

    public int Port { get; }
    public bool LoopbackOnly { get; private set; }

    /// <summary>Starts listening. Throws if the port can't be used (e.g. another program has it).</summary>
    public static async Task<WebServer> StartAsync(IWebApp app, WebAccessSettings settings)
    {
        var server = new WebServer(app, settings);
        try
        {
            await server.StartWebAsync().ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartWebAsync()
    {
        LoopbackOnly = Environment.GetEnvironmentVariable(LoopbackOnlyVariable) == "1";
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "RtspRecorder",
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
            kestrel.Limits.MinResponseDataRate = null; // a paused video stops reading for a while
            if (LoopbackOnly) kestrel.ListenLocalhost(Port);
            else kestrel.ListenAnyIP(Port);
        });

        var web = builder.Build();
        web.Use(GuardAsync);
        MapRoutes(web);
        await web.StartAsync().ConfigureAwait(false);
        _web = web;
    }

    public async ValueTask DisposeAsync()
    {
        _live.Dispose();
        _jpegLive.Dispose();
        if (_web != null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _web.StopAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // Stopping anyway.
            }
            await _web.DisposeAsync().ConfigureAwait(false);
            _web = null;
        }
    }

    /// <summary>The addresses a phone or computer on the home network can open the page at.</summary>
    public static List<string> PageAddresses(int port)
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = address.Address;
                    if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    if (ip.GetAddressBytes()[0] == 169) continue; // no DHCP answer
                    list.Add($"http://{ip}:{port}");
                }
            }
        }
        catch
        {
            // No network information: the page still works on this PC.
        }
        return list.Distinct().ToList();
    }

    // ------------------------------------------------------------------ every request

    private async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (!WebAuth.IsAllowed(remote, _allowOutside))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("This address isn't on the home network. Allow connections from outside it on the PC to use it.").ConfigureAwait(false);
            return;
        }

        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Content-Security-Policy"] =
            "default-src 'self'; img-src 'self' blob: data:; media-src 'self' blob:; style-src 'self'; script-src 'self'; " +
            "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

        var path = context.Request.Path.Value ?? "/";
        if (path.StartsWith("/api/", StringComparison.Ordinal))
        {
            headers.CacheControl = "no-store";
            bool open = path is "/api/session" or "/api/login";
            // Video players (the viewer app) can't send the cookie: the media addresses also take a media key.
            bool mediaKey = IsMediaPath(path) && HttpMethods.IsGet(context.Request.Method) &&
                            _auth.IsValidMediaKey(context.Request.Query["k"]);
            if (!open && !mediaKey && !_auth.IsValid(context.Request.Cookies[WebAuth.CookieName]))
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Please sign in.").ConfigureAwait(false);
                return;
            }
            // Changes need a header other sites' pages can't send (with the SameSite cookie, this stops
            // another site from submitting a form to this one).
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
                context.Request.Headers[RequestedWithHeader] != RequestedWithValue)
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Refused.").ConfigureAwait(false);
                return;
            }
        }
        if (!IsMediaPath(path))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        Interlocked.Increment(ref _streaming);
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _streaming);
            Interlocked.Exchange(ref _lastStreamTicks, DateTime.UtcNow.Ticks);
        }
    }

    private static bool IsMediaPath(string path) =>
        path is "/api/live.mp4" or "/api/live.mjpg" or "/api/play.mp4" or "/api/download";

    private void MapRoutes(WebApplication web)
    {
        web.MapGet("/api/session", (RequestDelegate)(context => WriteJsonAsync(context, new
        {
            signedIn = _auth.IsValid(context.Request.Cookies[WebAuth.CookieName]),
            hasPassword = !string.IsNullOrEmpty(_passwordHash),
            app = "Ready RTSP Viewer/Recorder",
        })));
        web.MapPost("/api/login", (RequestDelegate)LoginAsync);
        web.MapPost("/api/logout", (RequestDelegate)(context =>
        {
            _auth.SignOut(context.Request.Cookies[WebAuth.CookieName]);
            context.Response.Cookies.Delete(WebAuth.CookieName, new CookieOptions { Path = "/" });
            return WriteJsonAsync(context, new { ok = true });
        }));

        web.MapGet("/api/media-key", (RequestDelegate)(context => WriteJsonAsync(context, new
        {
            key = _auth.NewMediaKey(),
            seconds = (int)WebAuth.MediaKeyFor.TotalSeconds,
        })));
        web.MapGet("/api/status", (RequestDelegate)(async context =>
            await WriteJsonAsync(context, await _app.StatusAsync().ConfigureAwait(false)).ConfigureAwait(false)));
        web.MapGet("/api/recordings", (RequestDelegate)RecordingsAsync);

        web.MapPost("/api/recording/start", (RequestDelegate)(async context =>
        {
            var error = await _app.StartRecordingAsync(Who(context)).ConfigureAwait(false);
            if (error != null) await WriteErrorAsync(context, StatusCodes.Status409Conflict, error).ConfigureAwait(false);
            else await WriteJsonAsync(context, new { ok = true }).ConfigureAwait(false);
        }));
        web.MapPost("/api/recording/stop", (RequestDelegate)(async context =>
        {
            await _app.StopRecordingAsync(Who(context)).ConfigureAwait(false);
            await WriteJsonAsync(context, new { ok = true }).ConfigureAwait(false);
        }));
        web.MapPost("/api/settings", (RequestDelegate)(async context =>
        {
            var update = await ReadJsonAsync<WebSettingsUpdate>(context).ConfigureAwait(false);
            if (update == null)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Nothing to change.").ConfigureAwait(false);
                return;
            }
            var error = await _app.ApplySettingsAsync(update, Who(context)).ConfigureAwait(false);
            if (error != null) await WriteErrorAsync(context, StatusCodes.Status409Conflict, error).ConfigureAwait(false);
            else await WriteJsonAsync(context, new { ok = true }).ConfigureAwait(false);
        }));
        web.MapPost("/api/detection/check", (RequestDelegate)(async context =>
        {
            var request = await ReadJsonAsync<WebCheckRequest>(context).ConfigureAwait(false);
            var names = request?.Files?.Where(IsSafeFileName).Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).ToList() ?? [];
            var message = await _app.CheckRecordingsAsync(names, Who(context)).ConfigureAwait(false);
            await WriteJsonAsync(context, new { ok = true, message }).ConfigureAwait(false);
        }));
        web.MapPost("/api/detection/stop", (RequestDelegate)(async context =>
        {
            await _app.StopChecksAsync().ConfigureAwait(false);
            await WriteJsonAsync(context, new { ok = true }).ConfigureAwait(false);
        }));

        web.MapGet("/api/live.mp4", (RequestDelegate)(context => _live.ServeAsync(context)));
        web.MapGet("/api/live.mjpg", (RequestDelegate)(context => _jpegLive.ServeAsync(context)));
        web.MapGet("/api/play.mp4", (RequestDelegate)PlayAsync);
        web.MapGet("/api/download", (RequestDelegate)DownloadAsync);

        web.MapGet("/{**path}", (RequestDelegate)ServePageFileAsync);
    }

    // ------------------------------------------------------------------ signing in

    private async Task LoginAsync(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "?";
        var wait = _auth.WaitBeforeTrying(address);
        if (wait > TimeSpan.Zero)
        {
            int seconds = (int)Math.Ceiling(wait.TotalSeconds);
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            await WriteErrorAsync(context, StatusCodes.Status429TooManyRequests,
                $"Too many wrong passwords. Try again in {(seconds >= 90 ? $"{Math.Ceiling(seconds / 60.0)} minutes" : $"{seconds} seconds")}.").ConfigureAwait(false);
            return;
        }

        var login = await ReadJsonAsync<WebLogin>(context).ConfigureAwait(false);
        var password = login?.Password ?? "";
        if (password.Length == 0 || password.Length > 1000 || !WebPassword.Verify(password, _passwordHash))
        {
            _auth.Failed(address);
            _app.Log($"Web: wrong password from {address}.");
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "That password isn't right.").ConfigureAwait(false);
            return;
        }

        _auth.Succeeded(address);
        bool remember = login!.Remember;
        var token = _auth.NewToken(remember ? WebAuth.RememberFor : WebAuth.SessionFor);
        context.Response.Cookies.Append(WebAuth.CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = "/",
            IsEssential = true,
            Expires = remember ? DateTimeOffset.UtcNow.Add(WebAuth.RememberFor) : null,
        });
        _app.Log(context.Request.Headers.UserAgent.ToString().StartsWith(WebJson.ViewerAppAgent, StringComparison.Ordinal)
            ? $"Web: the viewer app signed in from {address}."
            : $"Web: signed in from {address}.");
        await WriteJsonAsync(context, new { ok = true }).ConfigureAwait(false);
    }

    private static string Who(HttpContext context) =>
        (context.Request.Headers.UserAgent.ToString().StartsWith(WebJson.ViewerAppAgent, StringComparison.Ordinal) ? "the viewer app at " : "the web page at ") +
        (context.Connection.RemoteIpAddress?.ToString() ?? "?");


    // ------------------------------------------------------------------ recordings and their marks

    /// <summary>
    /// The recordings in a period (from / to, as page times), or with session=1 the current (or last) recording,
    /// with what was found in each.
    /// </summary>
    private async Task RecordingsAsync(HttpContext context)
    {
        var recordings = await _app.RecordingsContextAsync().ConfigureAwait(false);
        var query = context.Request.Query;
        var now = DateTime.Now;

        var list = new List<(string Path, DateTime Start, DateTime End, long Size, bool Active)>();
        DateTime from, to;
        if (query["session"] == "1")
        {
            foreach (var f in recordings.Session)
            {
                var start = RecordingFile.TimeFromName(Path.GetFileName(f.Path)) ?? f.Started;
                var end = f.Active ? now : f.Ended ?? LastWrite(f.Path) ?? start;
                list.Add((f.Path, start, Max(end, start.AddSeconds(1)), SizeOf(f.Path), f.Active));
            }
            from = list.Count > 0 ? list.Min(f => f.Start) : now;
            to = recordings.Recording ? now : list.Count > 0 ? list.Max(f => f.End) : now;
        }
        else
        {
            if (!long.TryParse(query["from"], out var fromMs) || !long.TryParse(query["to"], out var toMs) || toMs <= fromMs)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Which period?").ConfigureAwait(false);
                return;
            }
            from = WebTime.FromMs(fromMs);
            to = WebTime.FromMs(toMs);

            var session = recordings.Session.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, start, scannedEnd, size) in ScanFolder(recordings.Folder))
            {
                bool active = session.TryGetValue(path, out var s) && s.Active;
                var end = active ? now : s?.Ended ?? scannedEnd;
                end = Max(end, start.AddSeconds(1));
                if (end > from && start < to) list.Add((path, start, end, size, active));
            }
        }

        var files = new List<WebFile>();
        foreach (var f in list.OrderBy(f => f.Start))
        {
            var events = (_app.EventsFor(f.Path) ?? [])
                .Where(e => _app.Shows(e.Category))
                .Select(e => new WebEvent(Category(e.Category), Math.Round(e.Start, 2), Math.Round(e.End, 2), Math.Max(1, e.Count)))
                .ToList();
            var summary = DetectionStore.Summary(_app.EventsFor(f.Path) ?? [], _app.Shows);
            files.Add(new WebFile(Path.GetFileName(f.Path), WebTime.Ms(f.Start), WebTime.Ms(f.End), f.Size, f.Active,
                _app.CheckStateOf(f.Path), summary, events));
        }
        await WriteJsonAsync(context, new WebRecordings(WebTime.Ms(from), WebTime.Ms(to), WebTime.Ms(now), files)).ConfigureAwait(false);
    }

    private List<(string Path, DateTime Start, DateTime End, long Size)> ScanFolder(string folder)
    {
        lock (_scanLock)
        {
            if (_scan is { } cached && string.Equals(cached.Folder, folder, StringComparison.OrdinalIgnoreCase) &&
                DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(5))
                return cached.Files;

            var files = new List<(string, DateTime, DateTime, long)>();
            try
            {
                if (Directory.Exists(folder))
                {
                    foreach (var info in new DirectoryInfo(folder).EnumerateFiles())
                    {
                        if (!MainWindow.IsVideoFile(info.Name)) continue;
                        var start = RecordingFile.TimeFromName(info.Name) ?? info.CreationTime;
                        files.Add((info.FullName, start, info.LastWriteTime, info.Length));
                    }
                }
            }
            catch (Exception ex)
            {
                _app.Log($"Web: couldn't list {folder}: {ex.Message}");
            }
            _scan = (folder, DateTime.UtcNow, files);
            return files;
        }
    }

    private static string Category(DetectionCategory c) => c switch
    {
        DetectionCategory.Person => "person",
        DetectionCategory.Vehicle => "vehicle",
        _ => "animal",
    };

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime? LastWrite(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTime(path) : null; }
        catch { return null; }
    }

    private static long SizeOf(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    // ------------------------------------------------------------------ playing and downloading recordings

    /// <summary>A recording's full path from its file name, only for video files in the recordings folder.</summary>
    private async Task<string?> RecordingPathAsync(HttpContext context)
    {
        var name = context.Request.Query["file"].ToString();
        if (!IsSafeFileName(name))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Which recording?").ConfigureAwait(false);
            return null;
        }
        var folder = (await _app.RecordingsContextAsync().ConfigureAwait(false)).Folder;
        var path = Path.Combine(folder, name);
        if (!File.Exists(path))
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, "That recording isn't there any more.").ConfigureAwait(false);
            return null;
        }
        return path;
    }

    private static bool IsSafeFileName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length < 260 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        name is not ("." or "..") && MainWindow.IsVideoFile(name);

    private async Task PlayAsync(HttpContext context)
    {
        if (await RecordingPathAsync(context).ConfigureAwait(false) is not { } path) return;
        if (await _app.FfmpegAsync().ConfigureAwait(false) is not { } ffmpeg)
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "FFmpeg isn't installed on the PC.").ConfigureAwait(false);
            return;
        }
        double.TryParse(context.Request.Query["t"], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds);
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;

        // A few at once at most (each is an FFmpeg); the page stops the previous one when it jumps.
        if (!await _playbacks.WaitAsync(TimeSpan.FromSeconds(5), context.RequestAborted).ConfigureAwait(false))
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Too many recordings are playing at once.").ConfigureAwait(false);
            return;
        }
        try
        {
            await RecordingStream.ServeAsync(context, ffmpeg, path, seconds).ConfigureAwait(false);
        }
        finally
        {
            _playbacks.Release();
        }
    }

    private async Task DownloadAsync(HttpContext context)
    {
        if (await RecordingPathAsync(context).ConfigureAwait(false) is not { } path) return;
        var type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mkv" => "video/x-matroska",
            ".ts" => "video/mp2t",
            _ => "video/mp4",
        };
        // inline=1: the page's video player reading the file (browsers without Media Source Extensions).
        bool inline = context.Request.Query["inline"] == "1";
        if (!inline && !context.Request.Headers.Range.Any())
            _app.Log($"Web: {Path.GetFileName(path)} downloaded by {Who(context)}.");
        // FileShare.ReadWrite: the file being recorded can be downloaded too (what's there so far).
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        await Results.File(stream, type, inline ? null : Path.GetFileName(path), enableRangeProcessing: true).ExecuteAsync(context).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the page itself

    private static Dictionary<string, (byte[], string)> LoadPageFiles()
    {
        var files = new Dictionary<string, (byte[], string)>(StringComparer.OrdinalIgnoreCase);
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith("web/", StringComparison.Ordinal)) continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var type = Path.GetExtension(name).ToLowerInvariant() switch
            {
                ".html" => "text/html; charset=utf-8",
                ".js" => "text/javascript; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".svg" => "image/svg+xml",
                ".ico" => "image/x-icon",
                ".png" => "image/png",
                ".webmanifest" => "application/manifest+json",
                _ => "application/octet-stream",
            };
            files["/" + name["web/".Length..]] = (copy.ToArray(), type);
        }
        return files;
    }

    private async Task ServePageFileAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        if (path == "/") path = "/index.html";
        if (!_files.TryGetValue(path, out var file))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.ContentType = file.Type;
        // The page changes with the app's version; checked again each time so an update shows straight away.
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.ContentLength = file.Bytes.Length;
        await context.Response.Body.WriteAsync(file.Bytes, context.RequestAborted).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ JSON

    internal static async Task WriteJsonAsync(HttpContext context, object value, int status = StatusCodes.Status200OK)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body, value, value.GetType(), Json, context.RequestAborted).ConfigureAwait(false);
    }

    internal static Task WriteErrorAsync(HttpContext context, int status, string message) =>
        context.Response.HasStarted ? Task.CompletedTask : WriteJsonAsync(context, new { error = message }, status);

    private static async Task<T?> ReadJsonAsync<T>(HttpContext context) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, Json, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
