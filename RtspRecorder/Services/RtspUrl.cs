using System.Text;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

public static partial class RtspUrl
{
    /// <summary>
    /// Cleans up a typed or pasted address: trims it, collapses a doubled scheme ("rtsp://rtsp://host" becomes
    /// "rtsp://host", which happens when a URL is pasted after an existing "rtsp://"), and adds "rtsp://" when no
    /// scheme was given. Returns an empty string for an empty or scheme-only address.
    /// </summary>
    public static string Normalize(string? url)
    {
        var value = (url ?? "").Trim();
        value = DoubledSchemeRegex().Replace(value, "");
        if (value.Length == 0) return "";

        int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return "rtsp://" + value.TrimStart('/');
        return value.Length == schemeEnd + 3 ? "" : value;
    }

    /// <summary>
    /// Returns <paramref name="url"/> with the given credentials inserted. If <paramref name="username"/>
    /// is empty the URL is returned unchanged (so credentials typed directly into the URL still work).
    /// </summary>
    public static string WithCredentials(string url, string? username, string? password)
    {
        url = url.Trim();
        if (string.IsNullOrEmpty(username)) return url;

        int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return url;

        int authorityStart = schemeEnd + 3;
        int pathStart = url.IndexOfAny(['/', '?', '#'], authorityStart);
        if (pathStart < 0) pathStart = url.Length;

        // Drop any credentials already present in the URL.
        int at = url.LastIndexOf('@', pathStart - 1, pathStart - authorityStart);
        int hostStart = at >= 0 ? at + 1 : authorityStart;

        var userInfo = EscapeUserInfo(username);
        if (!string.IsNullOrEmpty(password)) userInfo += ":" + EscapeUserInfo(password);

        return url[..authorityStart] + userInfo + "@" + url[hostStart..];
    }

    /// <summary>The camera an address names ("192.168.1.20"), and the username and password in it ("" for none).</summary>
    public static (string Host, string User, string Password)? Parts(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        int start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        if (start < 3) return null;
        int end = url.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? url[start..] : url[start..end];
        int at = authority.LastIndexOf('@');
        var login = at < 0 ? "" : authority[..at];
        var host = authority[(at + 1)..];
        int colon = host.LastIndexOf(':');
        if (colon > host.LastIndexOf(']')) host = host[..colon];
        if (host.Length == 0) return null;
        int split = login.IndexOf(':');
        return (host, Uri.UnescapeDataString(split < 0 ? login : login[..split]), split < 0 ? "" : Uri.UnescapeDataString(login[(split + 1)..]));
    }

    /// <summary>Hides the password part of any URL found in <paramref name="text"/>.</summary>
    public static string Mask(string text) => CredentialRegex().Replace(text, "${prefix}***@");

    /// <summary>
    /// Percent-encodes only the characters that would break URL parsing. Leaving everything else as-is keeps
    /// plain passwords byte-for-byte identical for clients that don't URL-decode credentials.
    /// </summary>
    private static string EscapeUserInfo(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c is '%' or '@' or ':' or '/' or '?' or '#' or '[' or ']' or ' ' or '\\')
            {
                foreach (byte b in Encoding.UTF8.GetBytes(c.ToString()))
                    sb.Append('%').Append(b.ToString("X2"));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^(?:[a-zA-Z][a-zA-Z0-9+.\-]*://)+(?=[a-zA-Z][a-zA-Z0-9+.\-]*://)")]
    private static partial Regex DoubledSchemeRegex();

    [GeneratedRegex(@"(?<prefix>[a-zA-Z][a-zA-Z0-9+.\-]*://[^:/@\s'""]+:)[^@\s'""]+@")]
    private static partial Regex CredentialRegex();
}
