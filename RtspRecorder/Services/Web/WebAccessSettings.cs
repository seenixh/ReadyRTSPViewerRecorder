using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace RtspRecorder.Services.Web;

/// <summary>Watching and controlling the app from a web browser (the Settings tab's "Web access").</summary>
public sealed class WebAccessSettings
{
    public const int DefaultPort = 8080;
    public const int MinPasswordLength = 8;

    public bool Enabled { get; set; }
    public int Port { get; set; } = DefaultPort;

    /// <summary>Also accept connections from addresses outside the home network (off: private addresses only).</summary>
    public bool AllowOutsideNetwork { get; set; }

    /// <summary>"pbkdf2-sha256$iterations$salt$hash" (Base64). The password itself is never stored.</summary>
    public string? PasswordHash { get; set; }

    /// <summary>
    /// The key that signs the browsers' sign-in cookies, encrypted for this Windows account. A new one (made when the
    /// password changes) signs every browser out.
    /// </summary>
    public string? ProtectedSigningKey { get; set; }

    [JsonIgnore] public bool HasPassword => !string.IsNullOrEmpty(PasswordHash);

    public static bool IsValidPort(int port) => port is >= 1024 and <= 65535;

    /// <summary>Sets a new password, and a new signing key so browsers signed in with the old one are signed out.</summary>
    public void SetPassword(string password)
    {
        PasswordHash = WebPassword.Hash(password);
        NewSigningKey();
    }

    public void NewSigningKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        ProtectedSigningKey = Convert.ToBase64String(ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
    }

    /// <summary>The signing key (made if there isn't one yet).</summary>
    public byte[] SigningKey()
    {
        if (ProtectedSigningKey is { Length: > 0 } stored)
        {
            try
            {
                return ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser);
            }
            catch
            {
                // Unreadable (settings copied from another Windows account): make a new one.
            }
        }
        NewSigningKey();
        return SigningKey();
    }
}

/// <summary>Salted, slow password hashes (PBKDF2-SHA256), checked in constant time.</summary>
public static class WebPassword
{
    private const int Iterations = 200_000;
    private const string Scheme = "pbkdf2-sha256";

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations) || iterations < 1) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
