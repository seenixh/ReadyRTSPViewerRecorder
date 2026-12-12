using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace RtspRecorder.Services.Web;

/// <summary>
/// Sign-in for the web page: signed cookies (no server-side session store, so they survive restarts of the app),
/// a back-off after wrong passwords, and which addresses may connect at all.
/// </summary>
internal sealed class WebAuth
{
    public const string CookieName = "rrvr_session";
    public static readonly TimeSpan RememberFor = TimeSpan.FromDays(30);
    public static readonly TimeSpan SessionFor = TimeSpan.FromHours(12);

    private const int FreeAttempts = 5;
    private static readonly TimeSpan FirstLockout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestLockout = TimeSpan.FromMinutes(15);

    private readonly byte[] _key;
    private readonly byte[] _mediaKey;  // media keys can't be used as cookies, or the other way round
    private readonly Dictionary<string, (int Failures, DateTime LockedUntil)> _attempts = [];
    private readonly HashSet<string> _signedOut = [];

    public static readonly TimeSpan MediaKeyFor = TimeSpan.FromHours(12);

    public WebAuth(byte[] signingKey)
    {
        _key = signingKey;
        _mediaKey = HMACSHA256.HashData(signingKey, "rrvr media key"u8);
    }

    // ------------------------------------------------------------------ cookies

    public string NewToken(TimeSpan lifetime) => Sign(_key, lifetime);

    public bool IsValid(string? token) => Verify(_key, token) && !IsSignedOut(token!);

    /// <summary>
    /// A key for the media addresses (live picture, playback, download) that a video player can carry in the
    /// address, as players can't send the sign-in cookie. Signed-in callers get one from /api/media-key.
    /// </summary>
    public string NewMediaKey() => Sign(_mediaKey, MediaKeyFor);

    public bool IsValidMediaKey(string? token) => Verify(_mediaKey, token);

    private static string Sign(byte[] key, TimeSpan lifetime)
    {
        var payload = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(payload, DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds());
        RandomNumberGenerator.Fill(payload.AsSpan(8));
        return Base64Url(payload) + "." + Base64Url(HMACSHA256.HashData(key, payload));
    }

    private bool IsSignedOut(string token)
    {
        lock (_signedOut) return _signedOut.Contains(token);
    }

    private static bool Verify(byte[] key, string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200) return false;
        int dot = token.IndexOf('.');
        if (dot <= 0) return false;
        if (!TryBase64Url(token[..dot], out var payload) || payload.Length != 24) return false;
        if (!TryBase64Url(token[(dot + 1)..], out var signature)) return false;
        if (!CryptographicOperations.FixedTimeEquals(signature, HMACSHA256.HashData(key, payload))) return false;
        return DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(payload)) >= DateTimeOffset.UtcNow;
    }

    /// <summary>Signing out: the cookie is deleted in the browser, and refused here until the app restarts.</summary>
    public void SignOut(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        lock (_signedOut) _signedOut.Add(token);
    }

    // ------------------------------------------------------------------ wrong passwords

    /// <summary>How long this address must wait before trying again (zero: it may try now).</summary>
    public TimeSpan WaitBeforeTrying(string address)
    {
        lock (_attempts)
        {
            return _attempts.TryGetValue(address, out var a) && a.LockedUntil > DateTime.UtcNow
                ? a.LockedUntil - DateTime.UtcNow
                : TimeSpan.Zero;
        }
    }

    public void Succeeded(string address)
    {
        lock (_attempts) _attempts.Remove(address);
    }

    /// <summary>Counts a wrong password; after a few, the address has to wait, longer each time.</summary>
    public void Failed(string address)
    {
        lock (_attempts)
        {
            if (_attempts.Count > 1000) _attempts.Clear(); // don't let a flood of addresses grow this forever
            _attempts.TryGetValue(address, out var a);
            int failures = a.Failures + 1;
            var locked = DateTime.MinValue;
            if (failures >= FreeAttempts)
            {
                var wait = TimeSpan.FromTicks(Math.Min(LongestLockout.Ticks, FirstLockout.Ticks << Math.Min(10, failures - FreeAttempts)));
                locked = DateTime.UtcNow + wait;
            }
            _attempts[address] = (failures, locked);
        }
    }

    // ------------------------------------------------------------------ who may connect

    /// <summary>
    /// This PC, the home network (private and link-local addresses) and VPNs such as Tailscale (100.64.0.0/10).
    /// Everything else only when <paramref name="allowOutside"/> is on.
    /// </summary>
    public static bool IsAllowed(IPAddress? address, bool allowOutside)
    {
        if (address == null) return false;
        if (allowOutside) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC                 // fc00::/7 unique local
                || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80); // fe80::/10 link-local
        }
        return false;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64Url(string text, out byte[] bytes)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s += (s.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        try
        {
            bytes = Convert.FromBase64String(s);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}
