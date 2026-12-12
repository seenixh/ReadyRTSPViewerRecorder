using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RtspRecorder.Services;

/// <summary>
/// Keeps the app up to date from its GitHub releases: finds a newer release, downloads its installer and checks it
/// against the SHA-256 checksum GitHub lists for it. Installing is done by the installer itself (see
/// installer\RtspRecorder.iss: /UPDATEAPP), started by the main window when it's a good moment.
/// </summary>
internal static partial class Updater
{
    public const string ProjectUrl = "https://github.com/seenixh/ReadyRTSPViewerRecorder";
    private const string LatestReleaseApi = "https://api.github.com/repos/seenixh/ReadyRTSPViewerRecorder/releases/latest";

    /// <summary>Only for tests: where to read the release information instead of GitHub.</summary>
    public const string FeedVariable = "RTSPRECORDER_UPDATE_URL";
    /// <summary>Set to 1 to turn updating off for this copy.</summary>
    public const string DisableVariable = "RTSPRECORDER_NO_UPDATE";

    private const long MaxInstallerSize = 1L << 30;

    public static Version CurrentVersion { get; } = Normalize(Assembly.GetExecutingAssembly().GetName().Version);

    /// <summary>"1.8.0" (without the build's commit).</summary>
    public static string CurrentVersionText { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? CurrentVersion.ToString(3);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ReadyRTSPViewerRecorder/{CurrentVersion.ToString(3)}");
        return client;
    }

    public enum Mode
    {
        /// <summary>Installed by Setup for this Windows account: updates install silently.</summary>
        Silent,
        /// <summary>Installed by Setup for all users (Program Files): installing needs an administrator.</summary>
        NeedsAdmin,
        /// <summary>Not installed by Setup (a copied folder, a build): only tells you about new versions.</summary>
        NotInstalled,
        /// <summary>Turned off with RTSPRECORDER_NO_UPDATE=1.</summary>
        Off,
    }

    public static Mode GetMode()
    {
        if (Environment.GetEnvironmentVariable(DisableVariable) == "1") return Mode.Off;
        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!File.Exists(Path.Combine(folder, "unins000.exe"))) return Mode.NotInstalled;
        // Setup records each install under Uninstall in the registry: for this Windows account (HKCU) or all users.
        if (InstalledIn(RegistryHive.CurrentUser, RegistryView.Default, folder)) return Mode.Silent;
        if (InstalledIn(RegistryHive.LocalMachine, RegistryView.Registry64, folder) ||
            InstalledIn(RegistryHive.LocalMachine, RegistryView.Registry32, folder)) return Mode.NeedsAdmin;
        return Mode.NotInstalled;
    }

    private static bool InstalledIn(RegistryHive hive, RegistryView view, string folder)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall == null) return false;
            foreach (var name in uninstall.GetSubKeyNames())
            {
                if (!name.EndsWith("_is1", StringComparison.OrdinalIgnoreCase)) continue;
                using var key = uninstall.OpenSubKey(name);
                if (key?.GetValue("Inno Setup: App Path") is string path &&
                    string.Equals(Path.TrimEndingDirectorySeparator(path), folder, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            // Not readable: treated as not installed there.
        }
        return false;
    }

    public sealed record Release(Version Version, string Tag, string PageUrl, string AssetName, Uri Download, long Size, string Sha256);

    /// <summary>The latest release if it's newer than this version, otherwise null. Throws if GitHub can't be reached.</summary>
    public static async Task<Release?> FindNewerAsync(CancellationToken ct)
    {
        var feed = Environment.GetEnvironmentVariable(FeedVariable) is { Length: > 0 } test ? test : LatestReleaseApi;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, feed);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if ((int)response.StatusCode == 404) return null; // no release published
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false), cancellationToken: timeout.Token).ConfigureAwait(false);
        var root = json.RootElement;

        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var parsed)) return null;
        var version = Normalize(parsed);
        if (version <= CurrentVersion) return null;

        var page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ProjectUrl + "/releases" : ProjectUrl + "/releases";
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (!InstallerName().IsMatch(name)) continue;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var download) ||
                (download.Scheme != Uri.UriSchemeHttps && !download.IsLoopback)) continue;
            // Without GitHub's checksum the download can't be checked, so it isn't used.
            if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || digest.Length != 7 + 64) continue;
            if (size <= 0 || size > MaxInstallerSize) continue;
            return new Release(version, tag, page, name, download, size, digest[7..].ToLowerInvariant());
        }
        return null;
    }

    /// <summary>Where downloaded installers are kept until they're installed.</summary>
    public static string DownloadFolder { get; } = Path.Combine(Path.GetTempPath(), "ReadyRTSPViewerRecorder-update");

    /// <summary>Downloads the release's installer (or reuses one already downloaded) and checks its checksum.</summary>
    public static async Task<string> DownloadAsync(Release release, CancellationToken ct)
    {
        await FolderLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DeleteDownloadsLocked(release.AssetName);
            return await DownloadLockedAsync(release, ct).ConfigureAwait(false);
        }
        finally
        {
            FolderLock.Release();
        }
    }

    // Downloading and clearing the folder never run at the same time.
    private static readonly SemaphoreSlim FolderLock = new(1, 1);

    private static async Task<string> DownloadLockedAsync(Release release, CancellationToken ct)
    {
        Directory.CreateDirectory(DownloadFolder);
        var path = Path.Combine(DownloadFolder, release.AssetName);
        if (File.Exists(path) && new FileInfo(path).Length == release.Size &&
            await Sha256Async(path, ct).ConfigureAwait(false) == release.Sha256)
            return path;

        var partial = path + ".part";
        try
        {
            await DownloadToAsync(release, partial, ct).ConfigureAwait(false);
        }
        catch
        {
            try { File.Delete(partial); }
            catch { /* removed next time */ }
            throw;
        }
        File.Move(partial, path, overwrite: true);
        return path;
    }

    private static async Task DownloadToAsync(Release release, string partial, CancellationToken ct)
    {
        using (var response = await Http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != release.Size)
                throw new InvalidDataException("The download isn't the size GitHub lists");
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 16];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > release.Size) throw new InvalidDataException("The download is bigger than GitHub lists");
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            if (total != release.Size) throw new InvalidDataException("The download was cut short");
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != release.Sha256)
                throw new InvalidDataException("The download doesn't match GitHub's checksum, so it wasn't used");
        }
    }

    /// <summary>Removes downloaded installers except <paramref name="keep"/> (ones still in use are left for next time).</summary>
    public static void DeleteDownloads(string? keep = null)
    {
        FolderLock.Wait();
        try { DeleteDownloadsLocked(keep); }
        finally { FolderLock.Release(); }
    }

    private static void DeleteDownloadsLocked(string? keep)
    {
        try
        {
            if (!Directory.Exists(DownloadFolder)) return;
            foreach (var file in Directory.EnumerateFiles(DownloadFolder))
            {
                if (keep != null && string.Equals(Path.GetFileName(file), keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(file); }
                catch { /* still running or in use */ }
            }
            if (!Directory.EnumerateFileSystemEntries(DownloadFolder).Any()) Directory.Delete(DownloadFolder);
        }
        catch
        {
            // Tried again later.
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static Version Normalize(Version? v) =>
        v == null ? new Version(0, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));

    [GeneratedRegex(@"^ReadyRTSPViewerRecorder-\d+(\.\d+){1,3}-Setup\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerName();
}

/// <summary>
/// What the app was doing when it closed to update, so it can carry on after restarting (saved in the settings
/// folder; only used within 15 minutes).
/// </summary>
internal sealed class UpdateResume
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public bool Recording { get; set; }
    public bool Preview { get; set; }
    /// <summary>"normal", "minimized" or "tray".</summary>
    public string Window { get; set; } = "normal";
    /// <summary>"none", "window" or "fullscreen".</summary>
    public string Viewer { get; set; } = "none";
    /// <summary>Started with Update now (the window comes back in front), not on its own.</summary>
    public bool Manual { get; set; }
    public DateTime SavedUtc { get; set; }

    private static string FilePath => Path.Combine(AppSettings.SettingsFolder, "after-update.json");

    public void Save()
    {
        SavedUtc = DateTime.UtcNow;
        Directory.CreateDirectory(AppSettings.SettingsFolder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }

    public static void Discard()
    {
        try { File.Delete(FilePath); }
        catch { /* nothing to remove */ }
    }

    /// <summary>Reads and removes the saved state, if it's recent.</summary>
    public static UpdateResume? Take()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var resume = JsonSerializer.Deserialize<UpdateResume>(File.ReadAllText(FilePath));
            Discard();
            return resume != null && DateTime.UtcNow - resume.SavedUtc < TimeSpan.FromMinutes(15) ? resume : null;
        }
        catch
        {
            Discard();
            return null;
        }
    }
}
