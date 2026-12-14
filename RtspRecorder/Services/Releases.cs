using System.Text.Json;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

/// <summary>A file attached to a release: its name, where it is, its size and GitHub's SHA-256 of it (when GitHub gives one).</summary>
internal sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Sha256 = null);

/// <summary>A published release, as read from the GitHub "latest release" API.</summary>
internal sealed record ReleaseInfo(
    Version Version,
    string Tag,
    string Title,
    string Notes,
    string PageUrl,
    ReleaseAsset? Installer,
    ReleaseAsset? Checksum)
{
    /// <summary>"1.10.0".</summary>
    public string VersionText => Releases.Text(Version);
}

/// <summary>Reads GitHub release data and compares versions. Pure functions, so they can be tested (--update-selftest).</summary>
internal static partial class Releases
{
    /// <summary>The installer's name: "ReadyRTSPViewerRecorder-1.10.0-Setup.exe" (earlier versions look for exactly this).</summary>
    public static string InstallerName(Version v) => $"ReadyRTSPViewerRecorder-{Text(v)}-Setup.exe";

    /// <summary>The start of every installer's name (and of its process's name while it runs).</summary>
    public const string InstallerPrefix = "ReadyRTSPViewerRecorder-";

    /// <summary>
    /// Parses the JSON from GET /repos/{owner}/{repo}/releases/latest. Returns null for drafts, pre-releases,
    /// or a tag that isn't a version number.
    /// </summary>
    public static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Bool(root, "draft") || Bool(root, "prerelease")) return null;

        var tag = Str(root, "tag_name");
        var version = ParseVersion(tag);
        if (version is null) return null;

        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in list.EnumerateArray())
            {
                var name = Str(a, "name");
                var url = Str(a, "browser_download_url");
                if (name.Length == 0 || url.Length == 0) continue;
                long size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                assets.Add(new ReleaseAsset(name, url, size, ParseDigest(Str(a, "digest"))));
            }
        }

        string wanted = InstallerName(version);
        var installer = assets.FirstOrDefault(a => a.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        var checksum = installer is null ? null : assets.FirstOrDefault(a =>
            a.Name.Equals(installer.Name + ".sha256", StringComparison.OrdinalIgnoreCase));

        var page = Str(root, "html_url");
        if (page.Length == 0) page = Updater.ReleasesUrl;
        return new ReleaseInfo(version, tag, Str(root, "name"), Str(root, "body"), page, installer, checksum);
    }

    /// <summary>"v1.2.3" or "1.2" → 1.2.3 / 1.2.0. Null if it isn't a version.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var text = tag.Trim().TrimStart('v', 'V');
        int dash = text.IndexOfAny(['-', '+']);
        if (dash >= 0) text = text[..dash];
        return Version.TryParse(text, out var v) ? Normalize(v) : null;
    }

    /// <summary>Major.Minor.Build with missing parts as 0 (ignores the 4th "revision" part).</summary>
    public static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

    /// <summary>1.10.0.0 → "1.10.0".</summary>
    public static string Text(Version v) => Normalize(v).ToString(3);

    /// <summary>GitHub's "digest" of an asset ("sha256:abc123…") → the hash, or null when there's none.</summary>
    public static string? ParseDigest(string? digest) =>
        digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 7 + 64
            ? ParseSha256(digest[7..])
            : null;

    /// <summary>Finds the SHA-256 hash in a checksum file ("abc123…  file.exe" or just the hash).</summary>
    public static string? ParseSha256(string? text)
    {
        var match = Sha256Pattern().Match(text ?? "");
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{64}\b")]
    private static partial Regex Sha256Pattern();

    /// <summary>Turns GitHub release notes (Markdown) into readable plain text for the Updates card.</summary>
    public static string NotesToPlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var sb = new System.Text.StringBuilder();
        var lines = markdown.Replace("\r", "").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd();
            if (TableSeparator().IsMatch(line)) continue;
            bool isTableRow = line.TrimStart().StartsWith('|');
            // Skip a table's header row (the line right before its |---| separator).
            if (isTableRow && i + 1 < lines.Length && TableSeparator().IsMatch(lines[i + 1])) continue;
            if (isTableRow)
                line = "• " + string.Join(" — ", line.Trim().Trim('|').Split('|').Select(c => c.Trim()).Where(c => c.Length > 0));
            line = Heading().Replace(line, "");
            line = Bullet().Replace(line, "$1• ");
            line = Link().Replace(line, "$1");
            line = line.Replace("**", "").Replace("__", "").Replace("`", "");
            if (line.TrimStart().StartsWith("> ")) line = line.TrimStart()[2..];
            sb.Append(line).Append('\n');
        }
        return BlankRuns().Replace(sb.ToString(), "\n\n").Trim();
    }

    [GeneratedRegex(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$")]
    private static partial Regex TableSeparator();

    [GeneratedRegex(@"^#{1,6}\s*")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(\s*)[-*]\s+")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"(\r?\n\s*){3,}")]
    private static partial Regex BlankRuns();

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>
/// What the app remembers about the updates it starts, so that the next start can tell whether one went in: the
/// installer starts the app again whether or not it did (unless it ran as the app exited), and the version the app
/// finds itself at says which. A version that didn't go in is said once, and isn't tried again by itself for a day.
/// </summary>
internal static class UpdateRecord
{
    /// <summary>How long a version that didn't go in waits before it's tried again by itself.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(20);

    public enum Outcome
    {
        /// <summary>No installer was started (or it was dealt with already).</summary>
        None,
        /// <summary>The installer is still at work; the next start looks again.</summary>
        StillInstalling,
        /// <summary>The version the installer was started for is in.</summary>
        Installed,
        /// <summary>It didn't go in: this version is still here.</summary>
        NotInstalled,
    }

    /// <summary>Notes the version an installer is being started for (its process ID follows, once it has started).</summary>
    public static void Starting(AppSettings s, Version wanted)
    {
        s.UpdateInstalling = Releases.Text(wanted);
        s.UpdateInstallerPid = 0;
    }

    /// <summary>
    /// At start: did the update an installer was started for go in? <paramref name="restarted"/> is true when the
    /// installer started this copy. <paramref name="toldBefore"/> says whether that version failed before (so it isn't
    /// said twice). Clears what's dealt with.
    /// </summary>
    public static Outcome AfterStart(AppSettings s, Version current, bool restarted, Func<int, bool> installerRunning,
                                     DateTime nowUtc, out Version? wanted, out bool toldBefore)
    {
        toldBefore = false;
        wanted = null;
        if (Releases.ParseVersion(s.UpdateFailedVersion) is { } failed && failed <= current)
        {
            s.UpdateFailedVersion = null; // it went in since
            s.UpdateFailedUtc = null;
        }

        if (Releases.ParseVersion(s.UpdateInstalling) is not { } v) return Outcome.None;
        wanted = v;
        // Started some other way while the installer is still at work: the next start looks again.
        if (!restarted && installerRunning(s.UpdateInstallerPid)) return Outcome.StillInstalling;
        s.UpdateInstalling = null;
        s.UpdateInstallerPid = 0;
        if (current >= v) return Outcome.Installed;

        toldBefore = s.UpdateFailedVersion == Releases.Text(v);
        Failed(s, v, nowUtc);
        return Outcome.NotInstalled;
    }

    /// <summary>Notes that <paramref name="v"/> didn't go in (so it waits a day before it's tried again by itself).</summary>
    public static void Failed(AppSettings s, Version v, DateTime nowUtc)
    {
        s.UpdateFailedVersion = Releases.Text(v);
        s.UpdateFailedUtc = nowUtc;
    }

    /// <summary>True for the version that didn't go in by itself less than a day ago: it isn't tried again by itself yet.</summary>
    public static bool RecentlyFailed(AppSettings s, Version v, DateTime nowUtc) =>
        s.UpdateFailedVersion == Releases.Text(v) && s.UpdateFailedUtc is { } t && nowUtc >= t && nowUtc - t < RetryAfter;

    /// <summary>True for the version you chose to skip: no reminders about it, and it's never installed by itself.</summary>
    public static bool Skipped(AppSettings s, Version v) => s.SkipVersion == Releases.Text(v);
}
