using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

/// <summary>
/// Keeps personal details out of the log. Every line is masked as it's written (and as it's shown on the Log tab), and
/// the whole log again when it's saved to send, so lines an older version wrote are masked too. Masked: the user's
/// folder (C:\Users\name) and the user's name, this PC's name, email addresses, IP addresses (but 127.0.0.1, this PC
/// itself), coordinates, the names and logins in addresses (a camera's rtsp://name:password@host, a PC's
/// http://host:8080; the app's own services, such as github.com and open-meteo.com, are left), and words the app
/// knows are private (the camera's name, the weather's place). The same masking as Ready Zoom's and Ready Radio's,
/// plus the addresses.
/// </summary>
public static class LogPrivacy
{
    public const string UserMark = "<user>", PcMark = "<pc>", EmailMark = "<email>", IpMark = "<ip>",
        LocationMark = "<location>", ProfileMark = "%USERPROFILE%", HostMark = "<host>", LoginMark = "<login>",
        CameraMark = "<camera>", PlaceMark = "<place>";

    public static readonly string[] Marks =
        [UserMark, PcMark, EmailMark, IpMark, LocationMark, HostMark, LoginMark, CameraMark, PlaceMark, ProfileMark];

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // C:\Users\name, or /Users/name (FFmpeg's C\:/Users/name/…): another account's folder, or one the profile path missed
    private static readonly Regex UsersFolder = new(
        @"(?<lead>[\\/]users[\\/]+)(?!(?:public|default|all users|default user)(?:[\\/]|$))[^\\/\r\n:*?""<>|']+",
        Options | RegexOptions.Compiled);

    // (not the "CreateFileW@kernel32.dll" of Setup's own logs)
    private static readonly Regex Email = new(
        @"[A-Z0-9._%+-]+@[A-Z0-9-]+(?:\.[A-Z0-9-]+)*\.(?!dll\b)[A-Z]{2,}", Options | RegexOptions.Compiled);

    // An address: rtsp://user:password@camera:554/stream, http://pc-name:8080/ (the scheme, an optional login, the host)
    private static readonly Regex Address = new(
        @"(?<scheme>\b(?:rtsps?|rtmps?|rtp|srt|udp|tcp|https?|wss?|mms|mqtts?)://)(?<login>[^/\s@'""]+@)?(?<host>\[[^\]\s]+\]|[^/\s:'""?#)\]]+)",
        Options | RegexOptions.Compiled);

    // Four numbers 0-255, but not a version number (1.8.0.0, Version=10.0.0.0) and not this PC itself (127.x.x.x).
    // One at the end of a sentence counts ("signed in from 192.168.1.13."), and so does one after ::ffff: (as .NET
    // writes an IPv4 address it got over IPv6).
    private static readonly Regex Ipv4 = new(
        @"(?<![\w.=-])(?<!version\s*)(?!127\.)(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?!\w|\.\d)",
        Options | RegexOptions.Compiled);

    // An IPv6 address in brackets, as in an address: http://[2001:db8::1]:8000/
    private static readonly Regex Ipv6 = new(@"\[(?!::1\])[0-9A-F]*:[0-9A-F:]*:[0-9A-F:.%\w]*\]", Options | RegexOptions.Compiled);

    // An IPv6 address without brackets, as Windows and .NET write them: fe80::1c2b:3a4d%12, 2001:db8::8a2e:370:7334
    // (eight groups, or fewer around ::); not ::1 (this PC), and not a time (12:05:09) or C++'s name::name.
    private static readonly Regex Ipv6Bare = new(
        @"(?<![\w:.])(?!::1(?![\w:]))(?:(?:[0-9A-F]{1,4}:){7}[0-9A-F]{1,4}|(?:[0-9A-F]{1,4}:){0,6}[0-9A-F]{0,4}::(?:[0-9A-F]{1,4}:){0,6}[0-9A-F]{1,4})(?:%\w+)?(?![\w:]|\.\d)",
        Options | RegexOptions.Compiled);

    // A latitude and longitude: "40.71, -74.01", or lat=40.71 and lon=-74.01 in an address
    private static readonly Regex Coordinates = new(
        @"(?<![\w.])-?\d{1,3}\.\d+\s*,\s*-?\d{1,3}\.\d+(?![\w.])", Options | RegexOptions.Compiled);
    private static readonly Regex CoordinateParameter = new(
        @"\b(?<name>lat|latitude|lon|lng|long|longitude)=-?\d+(?:\.\d+)?", Options | RegexOptions.Compiled);

    // The app's own services: their names say nothing about you
    private static readonly string[] PublicHosts =
    [
        "github.com", "githubusercontent.com", "open-meteo.com", "geonames.org", "ntfy.sh", "gyan.dev", "ffmpeg.org",
        "videolan.org", "microsoft.com", "windows.com", "tailscale.com",
    ];

    // Words too common to mask as a name: a user called "camera" mustn't turn "camera_2026-…" into "<user>_2026-…"
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "users", "admin", "administrator", "owner", "guest", "ready", "rtsp", "viewer", "recorder", "record",
        "recording", "recordings", "camera", "cam", "video", "videos", "stream", "live", "default", "public", "pc", "home",
        "web", "local", "localhost", "ffmpeg", "weather", "clip", "clips", "mqtt", "broker", "sensor", "temperature",
    };

    private static readonly string Profile = Folder(Environment.SpecialFolder.UserProfile);
    private static readonly Regex? UserName = WholeWord(Environment.UserName, 3);
    private static readonly Regex? MachineName = WholeWord(Environment.MachineName, 3);

    // Private words the app knows of (the camera's name, the weather's place), by what they are
    private static readonly object PrivateLock = new();
    private static readonly Dictionary<string, (string Mark, Regex Pattern)> PrivateWords = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A word (a camera's or PC's name, a place) that's masked wherever it comes up, as <paramref name="mark"/>, from now
    /// on while the app runs. Short and common words are left (they'd mask too much).
    /// </summary>
    public static void AddPrivateWord(string? word, string mark)
    {
        word = word?.Trim().Trim('[', ']');
        if (string.IsNullOrEmpty(word) || IsLocal(word) || Ipv4.IsMatch(word) || WholeWord(word, 3) is not { } pattern) return;
        lock (PrivateLock) PrivateWords[word] = (mark, pattern);
    }

    /// <summary>The host of an address (a camera's, a PC's) is masked wherever it comes up, not only in addresses.</summary>
    public static void AddPrivateHost(string? address, string mark = HostMark)
    {
        if (string.IsNullOrWhiteSpace(address)) return;
        if (!address.Contains("://", StringComparison.Ordinal)) address = "http://" + address;
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && !IsPublicHost(uri.Host)) AddPrivateWord(uri.Host, mark);
    }

    /// <summary>The text with the personal details in it masked.</summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            if (Profile.Length > 3)
            {
                text = Replace(text, Profile, ProfileMark);
                text = Replace(text, Profile.Replace('\\', '/'), ProfileMark);
                text = Replace(text, Profile.Replace('\\', '/').Replace(":", "\\:"), ProfileMark); // FFmpeg's C\:/Users/name
                text = Replace(text, Uri.EscapeDataString(Profile.Replace('\\', '/')).Replace("%2F", "/"), ProfileMark);
            }
            text = UsersFolder.Replace(text, m => m.Groups["lead"].Value + UserMark);
            text = Address.Replace(text, MaskAddress);
            text = Email.Replace(text, EmailMark);
            text = CoordinateParameter.Replace(text, m => m.Groups["name"].Value + "=" + LocationMark);
            text = Coordinates.Replace(text, LocationMark);
            text = Ipv6.Replace(text, "[" + IpMark + "]");
            text = Ipv4.Replace(text, IpMark);
            text = Ipv6Bare.Replace(text, IpMark);
            lock (PrivateLock)
            {
                foreach (var (mark, pattern) in PrivateWords.Values) text = pattern.Replace(text, mark);
            }
            if (UserName != null) text = UserName.Replace(text, UserMark);
            if (MachineName != null) text = MachineName.Replace(text, PcMark);
            return text;
        }
        catch
        {
            // Masking must never lose a line: with no way to mask it, say so rather than write it as it is
            return "(a line that couldn't be checked for personal details was left out)";
        }
    }

    private static string MaskAddress(Match m)
    {
        var host = m.Groups["host"].Value;
        string login = m.Groups["login"].Success ? LoginMark + "@" : "";
        // IP addresses are masked as such afterwards; this PC itself and the app's own services stay
        bool keep = IsLocal(host) || Ipv4.IsMatch(host) || host.StartsWith('[') || IsPublicHost(host) || host.StartsWith('<');
        return m.Groups["scheme"].Value + login + (keep ? host : HostMark);
    }

    private static bool IsLocal(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.StartsWith("127.", StringComparison.Ordinal)
        || host is "[::1]" or "::1";

    private static bool IsPublicHost(string host)
    {
        foreach (var known in PublicHosts)
        {
            if (host.Equals(known, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + known, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static Regex? WholeWord(string? word, int shortest)
    {
        word = word?.Trim();
        if (string.IsNullOrEmpty(word) || word.Length < shortest || CommonWords.Contains(word)) return null;
        return new Regex(@"(?<![\w])" + Regex.Escape(word) + @"(?![\w])", Options);
    }

    private static string Replace(string text, string find, string with) =>
        find.Length == 0 ? text : text.Replace(find, with, StringComparison.OrdinalIgnoreCase);

    private static string Folder(Environment.SpecialFolder folder)
    {
        try { return Environment.GetFolderPath(folder).TrimEnd('\\', '/'); }
        catch { return ""; }
    }
}
