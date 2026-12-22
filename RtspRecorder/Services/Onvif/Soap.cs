using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace RtspRecorder.Services.Onvif;

/// <summary>
/// The messages ONVIF cameras speak: SOAP 1.2 envelopes, the signed-in header (WS-Security: the password itself is
/// never sent, only a digest of it), and reading answers safely (no DTDs, limited size). Pure functions.
/// </summary>
internal static class Soap
{
    public static readonly XNamespace Env = "http://www.w3.org/2003/05/soap-envelope";
    public static readonly XNamespace Addressing = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
    public static readonly XNamespace Discovery = "http://schemas.xmlsoap.org/ws/2005/04/discovery";
    public static readonly XNamespace NetworkWsdl = "http://www.onvif.org/ver10/network/wsdl";
    public static readonly XNamespace Device = "http://www.onvif.org/ver10/device/wsdl";
    public static readonly XNamespace Media = "http://www.onvif.org/ver10/media/wsdl";
    public static readonly XNamespace Media2 = "http://www.onvif.org/ver20/media/wsdl";
    public static readonly XNamespace Ptz = "http://www.onvif.org/ver20/ptz/wsdl";
    public static readonly XNamespace Schema = "http://www.onvif.org/ver10/schema";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private static readonly XNamespace Wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    private const string DigestType = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest";
    private const string Base64Type = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary";

    /// <summary>The most an answer may be (a camera's longest, its profiles, are some tens of KB).</summary>
    public const int MaxAnswer = 2 * 1024 * 1024;

    public static byte[] Envelope(XElement body, params XElement?[] headers)
    {
        var kept = headers.Where(h => h != null).ToArray();
        var envelope = new XElement(Env + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", Env),
            kept.Length > 0 ? new XElement(Env + "Header", kept) : null,
            new XElement(Env + "Body", body));
        return Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + envelope.ToString(SaveOptions.DisableFormatting));
    }

    /// <summary>The signed-in header, for the camera's clock (<paramref name="cameraUtc"/>): it refuses one that's off.</summary>
    public static XElement? Security(string? user, string? password, DateTime cameraUtc, byte[]? nonce = null)
    {
        if (string.IsNullOrEmpty(user)) return null;
        nonce ??= RandomNumberGenerator.GetBytes(16);
        var created = cameraUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        return new XElement(Wsse + "Security",
            new XAttribute(XNamespace.Xmlns + "wsse", Wsse),
            new XAttribute(XNamespace.Xmlns + "wsu", Wsu),
            new XAttribute(Env + "mustUnderstand", "1"),
            new XElement(Wsse + "UsernameToken",
                new XElement(Wsse + "Username", user),
                new XElement(Wsse + "Password", new XAttribute("Type", DigestType), Digest(nonce, created, password ?? "")),
                new XElement(Wsse + "Nonce", new XAttribute("EncodingType", Base64Type), Convert.ToBase64String(nonce)),
                new XElement(Wsu + "Created", created)));
    }

    /// <summary>Base64(SHA-1(nonce + created + password)), as the standard has it.</summary>
    public static string Digest(byte[] nonce, string created, string password) =>
        Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created), .. Encoding.UTF8.GetBytes(password)]));

    /// <summary>Reads an answer; null when it isn't XML (a web page, an empty answer).</summary>
    public static XDocument? Parse(ReadOnlyMemory<byte> data)
    {
        if (data.Length is 0 or > MaxAnswer) return null;
        try
        {
            using var stream = new MemoryStream(data.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxAnswer,
            });
            return XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or DecoderFallbackException)
        {
            return null;
        }
    }

    // Cameras differ in the namespaces they put on things, so elements are found by their local name.

    public static IEnumerable<XElement> All(this XContainer? from, string name) =>
        from?.Descendants().Where(e => e.Name.LocalName == name) ?? [];

    public static XElement? First(this XContainer? from, string name) => from.All(name).FirstOrDefault();

    public static XElement? Child(this XElement? from, string name) =>
        from?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    public static string? Text(this XElement? e) => e?.Value.Trim() is { Length: > 0 } text ? text : null;

    /// <summary>An answer that says no: why, and whether it's about signing in. Null for any other answer.</summary>
    public static (string Reason, bool SignIn)? Fault(XDocument? answer)
    {
        if (answer.First("Fault") is not { } fault) return null;
        var codes = string.Join(" ", fault.All("Value").Select(v => v.Value));
        var reason = (fault.First("Text") ?? fault.First("faultstring")).Text() ?? "no reason given";
        bool signIn = codes.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase) ||
                      codes.Contains("FailedAuthentication", StringComparison.OrdinalIgnoreCase) ||
                      reason.Contains("not authorized", StringComparison.OrdinalIgnoreCase) ||
                      reason.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);
        return (reason.Length > 200 ? reason[..200] + "…" : reason, signIn);
    }

    public static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>A problem with a camera, said in words that can be shown as they are.</summary>
internal sealed class OnvifException(string message, bool signIn = false, bool unreachable = false) : Exception(message)
{
    /// <summary>The camera didn't accept the username and password (or wants some).</summary>
    public bool SignIn { get; } = signIn;

    /// <summary>Nothing answered.</summary>
    public bool Unreachable { get; } = unreachable;
}
