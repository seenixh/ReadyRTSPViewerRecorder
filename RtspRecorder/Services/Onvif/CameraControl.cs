using System.Net;
using System.Net.Sockets;

namespace RtspRecorder.Services.Onvif;

/// <summary>
/// Moving the camera the app is watching: finds out (in the background, when someone may want to) whether it's an ONVIF
/// camera that can be moved, and then moves it. The camera is looked for only at the stream's own address, and by
/// itself only on a home network.
/// </summary>
internal sealed class CameraControl : IDisposable
{
    // Where cameras have their ONVIF service, when they don't say (80 for most)
    private static readonly int[] UsualPorts = [80, 8000, 8080, 8899, 2020, 8081, 5000];
    private static readonly TimeSpan LookAgainAfter = TimeSpan.FromMinutes(10), FirstRetry = TimeSpan.FromMinutes(1), LastRetry = TimeSpan.FromMinutes(30);

    private sealed record Target(string Host, string User, string Password);

    private readonly Action<string> _log;
    private readonly IPEndPoint? _testTarget;
    private readonly object _lock = new();
    private readonly CameraMover _mover;

    private Target? _target;
    private Uri? _known;
    private OnvifCamera? _camera;
    private CancellationTokenSource _look = new();
    private bool _looking;
    private long _lookAgainAt, _lookedAt;
    private TimeSpan _retry = FirstRetry;
    private string? _said;
    private string? _troubleSaid;
    private long _troubleAt;

    /// <param name="log">May be called from any thread.</param>
    /// <param name="testTarget">See <see cref="OnvifDiscovery.TestVariable"/>.</param>
    public CameraControl(Action<string> log, string? testTarget = null)
    {
        _log = log;
        _testTarget = testTarget != null && IPEndPoint.TryParse(testTarget, out var t) && IPAddress.IsLoopback(t.Address) ? t : null;
        _mover = new CameraMover(
            (move, ct) => Camera().MoveAsync(move, CameraMover.CameraStopsAfter, ct),
            ct => Camera().StopAsync(ct));
    }

    /// <summary>What the camera can do; null when it can't be moved (or that isn't known yet).</summary>
    public PtzInfo? Can { get; private set; }

    /// <summary>Whether it's being moved now.</summary>
    public bool Moving => _mover.Moving;

    /// <summary>The camera's ONVIF service answered (it's looked for there first the next time), and whether it can be moved (any thread).</summary>
    public event Action<Uri, bool>? ServiceFound;

    private OnvifCamera Camera() => _camera ?? throw new OnvifException("The camera can't be reached right now.", unreachable: true);

    /// <summary>
    /// The camera being watched (null: none), and its ONVIF service if it's known. Cheap to call again and again: it
    /// looks when the camera changed, or it's time to. <paramref name="now"/> (Connect was clicked): look again now.
    /// </summary>
    public void Use(string? host, string user, string password, string? service, bool now = false)
    {
        var target = string.IsNullOrEmpty(host) ? null : new Target(host.Trim('[', ']'), user, password);
        OnvifCamera? before = null;
        bool moving = false;
        lock (_lock)
        {
            long time = Environment.TickCount64;
            if (target == _target)
            {
                if (target == null || _looking || _mover.Moving) return;
                if (time < _lookAgainAt && !(now && time - _lookedAt > 60_000)) return;
            }
            else
            {
                _look.Cancel();
                moving = _mover.Moving;
                (before, _camera, Can, _target) = (_camera, null, null, target);
                (_retry, _said) = (FirstRetry, null);
            }
            if (target != null)
            {
                _known = Uri.TryCreate(service, UriKind.Absolute, out var u) && Same(u.Host, target.Host) ? u : null;
                _looking = true;
                _lookedAt = time;
                _look = new CancellationTokenSource();
                var ct = _look.Token;
                _ = Task.Run(() => LookAsync(target, ct), CancellationToken.None);
            }
        }
        if (before != null) _ = RetireAsync(before, moving);
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim('[', ']'), b.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);

    // Another camera is watched now: the one before doesn't go on turning if it was being moved
    private async Task RetireAsync(OnvifCamera camera, bool moving)
    {
        if (moving) await _mover.StopAsync().ConfigureAwait(false);
        using (camera)
        {
            if (!moving) return;
            try { await camera.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OnvifException or OperationCanceledException or InvalidOperationException) { }
        }
    }

    private async Task LookAsync(Target target, CancellationToken ct)
    {
        OnvifCamera? camera = null;
        PtzInfo? can = null;
        string outcome;
        bool unreachable = false;
        var again = LookAgainAfter;
        try
        {
            if (await FindServiceAsync(target, ct).ConfigureAwait(false) is not { } service)
            {
                outcome = "no ONVIF answer from the camera, so there are no buttons to move it. (If it can pan and tilt, turn on ONVIF in the camera's own settings.)";
                unreachable = true;
                again = Later();
            }
            else
            {
                camera = await OnvifCamera.OpenAsync(service, target.User, target.Password, ct).ConfigureAwait(false);
                can = await camera.PtzAsync(ct).ConfigureAwait(false);
                outcome = can == null ? "this camera has no pan, tilt or zoom." : $"ready ({What(can)}).";
                _retry = FirstRetry;
                ServiceFound?.Invoke(service, can != null);
            }
        }
        catch (OnvifException ex)
        {
            outcome = ex.Message;
            unreachable = ex.Unreachable;
            // A wrong password isn't tried again until it's changed (or Connect is clicked): some cameras lock you out
            again = ex.SignIn ? TimeSpan.FromDays(1000) : Later();
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            camera?.Dispose();
            return; // another camera is looked at now
        }
        catch (Exception ex)
        {
            outcome = ex.Message;
            again = Later();
        }
        if (can == null)
        {
            camera?.Dispose();
            camera = null;
        }

        OnvifCamera? before;
        bool say;
        lock (_lock)
        {
            if (ct.IsCancellationRequested || _target != target)
            {
                camera?.Dispose();
                return;
            }
            // (one that worked before and doesn't answer this once keeps its buttons: it's likely back in a moment)
            if (unreachable && _camera != null) before = null;
            else (before, _camera, Can) = (_camera, camera, can);
            _looking = false;
            _lookAgainAt = Environment.TickCount64 + (long)again.TotalMilliseconds;
            say = _said != outcome;
            _said = outcome;
        }
        if (before != null) _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => before.Dispose(), TaskScheduler.Default); // (may be in use)
        if (say) _log("Moving the camera: " + outcome);
    }

    private TimeSpan Later()
    {
        var wait = _retry;
        _retry = TimeSpan.FromTicks(Math.Min(_retry.Ticks * 3, LastRetry.Ticks));
        return wait;
    }

    private static string What(PtzInfo can)
    {
        var parts = new List<string>();
        if (can.PanTilt) parts.Add("pan and tilt");
        if (can.Zoom) parts.Add("zoom");
        if (can.Presets.Count > 0) parts.Add(can.Presets.Count == 1 ? "1 saved position" : $"{can.Presets.Count} saved positions");
        return string.Join(", ", parts);
    }

    private async Task<Uri?> FindServiceAsync(Target target, CancellationToken ct)
    {
        if (_known is { } known && await OnvifCamera.IsThereAsync(known, ct).ConfigureAwait(false)) return known;

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(target.Host, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return null;
        }
        // Someone's camera on the internet isn't tried out port by port
        if (addresses.Length == 0 || !addresses.All(IsHome)) return null;
        bool thisPc = addresses.All(IPAddress.IsLoopback);
        if (addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) is { } ip &&
            await OnvifDiscovery.AskOneAsync(ip, TimeSpan.FromSeconds(2), ct, thisPc && _testTarget != null ? _testTarget.Port : OnvifDiscovery.Port).ConfigureAwait(false) is { } found)
            return OnvifDiscovery.At(found.Service, target.Host);
        if (thisPc) return null; // (a program passing a camera on: what else runs on this PC isn't a camera)

        return await ServiceAtAsync(target.Host, null, ct).ConfigureAwait(false);
    }

    /// <summary>The ONVIF service at an address, at the port given or one of the usual ones; null when there's none.</summary>
    internal static async Task<Uri?> ServiceAtAsync(string host, int? port, CancellationToken ct)
    {
        var tries = (port is { } only ? [only] : UsualPorts).Select(async p =>
        {
            var service = new UriBuilder("http", host, p, "/onvif/device_service").Uri;
            return await OnvifCamera.IsThereAsync(service, ct).ConfigureAwait(false) ? service : null;
        }).ToList();
        return (await Task.WhenAll(tries).ConfigureAwait(false)).FirstOrDefault(s => s != null);
    }

    /// <summary>An address at home (or in a private network such as Tailscale's), not one on the internet.</summary>
    internal static bool IsHome(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and < 128);
    }

    // ------------------------------------------------------------------ moving it

    /// <summary>A button is held (say so at least once a second; <paramref name="hold"/> names this press). Null, or what went wrong.</summary>
    public async Task<string?> MoveAsync(CameraMove move, string hold)
    {
        if (Can is not { } can) return "This camera can't be moved right now.";
        move = new CameraMove(can.PanTilt ? move.Pan : 0, can.PanTilt ? move.Tilt : 0, can.Zoom ? move.Zoom : 0);
        return Trouble(await _mover.MoveAsync(move, hold).ConfigureAwait(false));
    }

    public async Task<string?> StopAsync(string hold) => Trouble(await _mover.StopAsync(hold).ConfigureAwait(false));

    /// <summary>Goes to a position saved in the camera (null: its home position).</summary>
    public async Task<string?> GoToAsync(string? preset)
    {
        if (Can is not { } can) return "This camera can't be moved right now.";
        if (preset == null ? !can.Home : can.Presets.All(p => p.Token != preset)) return "The camera doesn't have that position any more.";
        await _mover.StopAsync().ConfigureAwait(false);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Camera().GoToAsync(preset, limit.Token).ConfigureAwait(false);
            return null;
        }
        catch (OnvifException ex)
        {
            return Trouble(ex.Message);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            return Trouble("The camera didn't answer in time.");
        }
    }

    // Into the log, but not again and again while a button is held
    private string? Trouble(string? problem)
    {
        if (problem == null) return null;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            if (problem == _troubleSaid && now - _troubleAt < 60_000) return problem;
            (_troubleSaid, _troubleAt) = (problem, now);
        }
        _log("Moving the camera didn't work: " + problem);
        return problem;
    }

    /// <summary>The app closes: a camera that's moving is stopped first.</summary>
    public async Task EndAsync()
    {
        lock (_lock) _look.Cancel();
        await _mover.EndAsync().ConfigureAwait(false);
        _camera?.Dispose();
    }

    public void Dispose() => _ = EndAsync();
}
