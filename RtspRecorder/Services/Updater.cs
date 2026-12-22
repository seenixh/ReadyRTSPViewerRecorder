using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace RtspRecorder.Services;

/// <summary>
/// The pieces of keeping the app up to date from its GitHub releases: which release is newest, downloading its
/// installer and checking it (its size and SHA-256 must match what GitHub published, and it must be a newer Ready RTSP
/// Viewer/Recorder installer). When and how one goes in is <see cref="UpdateManager"/>'s business; installing is done
/// by the installer itself (installer\RtspRecorder.iss: /UPDATE).
/// </summary>
internal static class Updater
{
    public const string ProjectUrl = "https://github.com/seenixh/ReadyRTSPViewerRecorder";
    public const string ReleasesUrl = ProjectUrl + "/releases";
    public const string IssuesUrl = ProjectUrl + "/issues";
    private const string LatestReleaseApi = "https://api.github.com/repos/seenixh/ReadyRTSPViewerRecorder/releases/latest";

    /// <summary>What an installer has to say it is to be run (the full app's and the viewer's are the same installer).</summary>
    public const string ProductName = "Ready RTSP Viewer/Recorder";

    /// <summary>Only for tests: where to read the release information instead of GitHub.</summary>
    public const string FeedVariable = "RTSPRECORDER_UPDATE_URL";
    /// <summary>Set to 1 to turn updating off for this copy.</summary>
    public const string DisableVariable = "RTSPRECORDER_NO_UPDATE";

    private const long MaxInstallerSize = 1L << 30;

    // ------------------------------------------------------------------ test copies

    /// <summary>
    /// A copy with its own settings folder (RTSPRECORDER_SETTINGS_DIR) is also how updates are tried out: it keeps its
    /// downloads in that folder, and reads RTSPRECORDER_TEST_QUICK=1 (checks and quiet moments in seconds instead of
    /// hours and minutes) and RTSPRECORDER_TEST_ACTION: exit (exits once an update is downloaded), install (installs a
    /// new version as Download and install does) or render:&lt;file.png&gt; (draws the Updates card to a picture after
    /// the first check).
    /// </summary>
    public static bool SeparateCopy => Environment.GetEnvironmentVariable("RTSPRECORDER_SETTINGS_DIR") is { Length: > 0 };

    internal static string? TestEnv(string name) =>
        SeparateCopy && Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    public static bool Quick => TestEnv("RTSPRECORDER_TEST_QUICK") == "1";
    public static string? TestAction => TestEnv("RTSPRECORDER_TEST_ACTION");

    // ------------------------------------------------------------------ this copy

    public static Version CurrentVersion { get; } = Releases.Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0));

    /// <summary>"1.10.0" (without the build's commit).</summary>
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
        /// <summary>Installed by Setup for this Windows account: updates install without asking for anything.</summary>
        Silent,
        /// <summary>Installed by Setup for all users (Program Files): installing needs an administrator.</summary>
        NeedsAdmin,
        /// <summary>Not installed by Setup (a copied folder, a build): only tells you about new versions.</summary>
        NotInstalled,
        /// <summary>Turned off with RTSPRECORDER_NO_UPDATE=1, or the viewer run from the full app (that app updates it).</summary>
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

    /// <summary>
    /// Other copies of this same program running now (one per camera, each with its own settings folder, or the viewer
    /// run from the full app): an update waits for them, as the installer can't replace files they're using.
    /// </summary>
    public static bool OtherCopiesRunning()
    {
        var me = Environment.ProcessPath;
        if (me == null) return false;
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(me)))
        {
            using (p)
            {
                try
                {
                    if (p.Id != Environment.ProcessId && !p.HasExited &&
                        string.Equals(p.MainModule?.FileName, me, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch
                {
                    // Another account's process, or it just ended: not this program's copy to wait for.
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Another Setup (or the uninstaller) of the app is open, such as one started by hand: an update waits for it, as two
    /// putting files in at once could leave a mix of two versions.
    /// </summary>
    public static bool OtherSetupRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(App.SetupMutexName, out var mutex))
            {
                mutex.Dispose();
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            return true; // it's there, run by an administrator
        }
        catch
        {
            // Not known: looked for by name.
        }
        // Setup up to version 1.15.0 doesn't say it's running
        bool found = false;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    found |= p.ProcessName.StartsWith(Releases.InstallerPrefix, StringComparison.OrdinalIgnoreCase) &&
                             p.ProcessName.Contains("Setup", StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    // It just ended.
                }
            }
        }
        return found;
    }

    // ------------------------------------------------------------------ the newest release

    /// <summary>The newest release on GitHub. Throws an <see cref="UpdateException"/> with a readable message when there's none to be had.</summary>
    public static async Task<ReleaseInfo> LatestAsync(CancellationToken ct)
    {
        var feed = Environment.GetEnvironmentVariable(FeedVariable) is { Length: > 0 } test ? test : LatestReleaseApi;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, feed);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if ((int)response.StatusCode == 404) throw new UpdateException("No releases have been published yet.");
        if ((int)response.StatusCode is 403 or 429) throw new UpdateException("GitHub asked to wait a while before checking again.");
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            return Releases.Parse(json) ?? throw new UpdateException("The newest release isn't one that can be installed.");
        }
        catch (JsonException)
        {
            throw new UpdateException("GitHub's answer couldn't be read.");
        }
    }

    // ------------------------------------------------------------------ downloading

    /// <summary>
    /// Where downloaded installers wait to be installed: a folder in Windows' temporary files, or the settings folder's
    /// Updates for a copy with its own settings folder.
    /// </summary>
    public static string DownloadFolder { get; } = SeparateCopy
        ? Path.Combine(AppSettings.SettingsFolder, "Updates")
        : Path.Combine(Path.GetTempPath(), "ReadyRTSPViewerRecorder-update");

    /// <summary>The SHA-256 the release's installer must have: GitHub's own, or else the .sha256 file published with it.</summary>
    public static async Task<string> ExpectedSha256Async(ReleaseInfo release, CancellationToken ct)
    {
        if (release.Installer?.Sha256 is { } sha) return sha;
        if (release.Checksum != null && Releases.ParseSha256(await Http.GetStringAsync(release.Checksum.DownloadUrl, ct).ConfigureAwait(false)) is { } listed)
            return listed;
        throw new UpdateException("GitHub gave no checksum for this version, so it isn't installed from here. Use the release page.");
    }

    /// <summary>
    /// Downloads the release's installer (or uses one already downloaded and checked) and checks it. Returns where it is.
    /// Several copies may download at once, so each writes to a file of its own first.
    /// </summary>
    public static async Task<string> DownloadAsync(ReleaseInfo release, string sha256, IProgress<double>? progress, CancellationToken ct)
    {
        var asset = release.Installer ?? throw new UpdateException("This release has no installer to update with. Use the release page.");
        if (asset.Size <= 0 || asset.Size > MaxInstallerSize) throw new UpdateException("GitHub lists this installer with a size that can't be right.");
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback))
            throw new UpdateException("The installer isn't on a secure address, so it isn't downloaded.");

        Directory.CreateDirectory(DownloadFolder);
        var path = Path.Combine(DownloadFolder, asset.Name);
        if (File.Exists(path))
        {
            try
            {
                await Task.Run(() => Verify(path, asset.Size, sha256), ct).ConfigureAwait(false);
                progress?.Report(1);
                return path;
            }
            catch (UpdateException)
            {
                // Not the right file (or one being written): downloaded again.
            }
        }

        var partial = $"{path}.{Environment.ProcessId}.part";
        try
        {
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } length && length != asset.Size)
                    throw new UpdateException("The download isn't the size GitHub lists. Try again.");
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                var buffer = new byte[1 << 16];
                long total = 0;
                double shown = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > asset.Size) throw new UpdateException("The download is bigger than GitHub lists. Try again.");
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    if ((double)total / asset.Size - shown >= 0.01)
                    {
                        shown = (double)total / asset.Size;
                        progress?.Report(shown);
                    }
                }
            }
            await Task.Run(() => Verify(partial, asset.Size, sha256), ct).ConfigureAwait(false);
            try
            {
                File.Move(partial, path, overwrite: true);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another copy finished the same download first (and may be running it): that one is used.
                Verify(path, asset.Size, sha256);
            }
            progress?.Report(1);
            return path;
        }
        finally
        {
            TryDelete(partial);
        }
    }

    /// <summary>Only a complete, untampered, newer Ready RTSP Viewer/Recorder installer gets run.</summary>
    public static void Verify(string file, long size, string sha256)
    {
        if (size > 0 && new FileInfo(file).Length != size) throw new UpdateException("The download is incomplete. Try again.");
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
        {
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("The download doesn't match GitHub's checksum, so it wasn't used.");
        }
        var info = FileVersionInfo.GetVersionInfo(file);
        // (An installer's version strings are padded with spaces.)
        if (!string.Equals(info.ProductName?.Trim(), ProductName, StringComparison.Ordinal))
            throw new UpdateException($"The downloaded file isn't a {ProductName} installer.");
        var v = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        if (v <= CurrentVersion)
            throw new UpdateException($"The downloaded installer is version {Releases.Text(v)}, which isn't newer than this one ({CurrentVersion.ToString(3)}).");
    }

    /// <summary>
    /// Installers of versions that are in now (or older), and downloads that were cut off (an hour old: another copy
    /// may still be writing a newer one).
    /// </summary>
    public static void CleanUp()
    {
        try
        {
            if (!Directory.Exists(DownloadFolder)) return;
            foreach (var file in Directory.EnumerateFiles(DownloadFolder))
            {
                var name = Path.GetFileName(file);
                if (UpdateLogs.IsOne(name)) continue; // masked and moved to the logs folder first
                bool stale = name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    ? DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(1)
                    : VersionOf(name) is not { } v || v <= CurrentVersion;
                if (stale) TryDelete(file);
            }
            if (!Directory.EnumerateFileSystemEntries(DownloadFolder).Any()) Directory.Delete(DownloadFolder);
        }
        catch
        {
            // Tried again next time.
        }
    }

    /// <summary>"ReadyRTSPViewerRecorder-1.10.0-Setup.exe" → 1.10.0.</summary>
    private static Version? VersionOf(string name)
    {
        if (!name.StartsWith(Releases.InstallerPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = name[Releases.InstallerPrefix.Length..];
        int end = rest.IndexOf("-Setup", StringComparison.OrdinalIgnoreCase);
        return end > 0 ? Releases.ParseVersion(rest[..end]) : null;
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch { /* still in use: removed next time */ }
    }

    // ------------------------------------------------------------------ the installer at work

    /// <summary>True while the installer an update started (by its process ID) is still at work.</summary>
    public static bool InstallerRunning(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.StartsWith(Releases.InstallerPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The app was opened while an update it started is still installing (one that runs as the app exits): waits for
    /// that to finish (a few seconds, at most 3 minutes), so it doesn't run from files being replaced.
    /// </summary>
    public static void WaitForInstaller()
    {
        try
        {
            var settings = AppSettings.Load();
            if (settings.UpdateInstalling == null || !InstallerRunning(settings.UpdateInstallerPid)) return;
            using var setup = Process.GetProcessById(settings.UpdateInstallerPid);
            setup.WaitForExit(TimeSpan.FromMinutes(3));
        }
        catch
        {
            // It's finished.
        }
    }
}

/// <summary>A problem with an update, said in words that can be shown as they are.</summary>
internal sealed class UpdateException(string message) : Exception(message);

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
    /// <summary>Started with Download and install (the window comes back in front, on the Updates card), not on its own.</summary>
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
