namespace RtspRecorder.Services;

/// <summary>
/// Checks of the update logic that needs nothing but itself (reading GitHub's release data and what the app remembers
/// about the updates it starts): RtspRecorder.exe --update-selftest result.txt. Exit code 0 when all pass.
/// </summary>
internal static class UpdateSelfTest
{
    public static int Run(string outPath)
    {
        var lines = new List<string>();
        int failed = 0;
        void Check(string name, object? actual, object? expected)
        {
            bool ok = Equals(actual, expected);
            if (!ok) failed++;
            lines.Add($"{(ok ? "ok  " : "FAIL")} {name}: {actual ?? "null"}{(ok ? "" : $" (expected {expected ?? "null"})")}");
        }

        const string json = """
            {"tag_name":"v1.10.0","name":"Ready RTSP Viewer/Recorder 1.10.0","body":"## What's new\n- **Updates** that [install](https://x) themselves\n\n| File | What |\n|---|---|\n| Setup | Installer |",
             "html_url":"https://github.com/seenixh/ReadyRTSPViewerRecorder/releases/tag/v1.10.0","draft":false,"prerelease":false,
             "assets":[{"name":"ReadyRTSPViewerRecorder-1.10.0-Setup.exe","browser_download_url":"https://x/s.exe","size":20},
                       {"name":"ReadyRTSPViewerRecorder-1.10.0-Setup.exe.sha256","browser_download_url":"https://x/s.sha256","size":10},
                       {"name":"ReadyRTSPViewerRecorder-1.9.0-Setup.exe","browser_download_url":"https://x/old.exe","size":30}]}
            """;
        var rel = Releases.Parse(json);
        Check("release version", rel?.VersionText, "1.10.0");
        Check("release installer is this version's", rel?.Installer?.Name, "ReadyRTSPViewerRecorder-1.10.0-Setup.exe");
        Check("release checksum file", rel?.Checksum?.Name, "ReadyRTSPViewerRecorder-1.10.0-Setup.exe.sha256");
        Check("release no digest", rel?.Installer?.Sha256, null);
        string digest = new('c', 64);
        var withDigest = Releases.Parse(json.Replace("\"size\":20}", $"\"size\":20,\"digest\":\"sha256:{digest.ToUpperInvariant()}\"}}"));
        Check("release digest", withDigest?.Installer?.Sha256, digest);
        Check("release md5 digest ignored", Releases.ParseDigest("md5:abc"), null);
        Check("release draft skipped", Releases.Parse(json.Replace("\"draft\":false", "\"draft\":true")), null);
        Check("release prerelease skipped", Releases.Parse(json.Replace("\"prerelease\":false", "\"prerelease\":true")), null);
        Check("release no installer", Releases.Parse(json.Replace("ReadyRTSPViewerRecorder-1.10.0-Setup.exe", "Other.exe"))?.Installer, null);
        Check("version tag with suffix", Releases.ParseVersion("v1.10.0-beta")?.ToString(), "1.10.0");
        Check("version 1.10 after 1.9", Releases.ParseVersion("v1.10.0") > Releases.ParseVersion("1.9.0"), true);
        Check("installer name", Releases.InstallerName(new Version(1, 10, 0)), "ReadyRTSPViewerRecorder-1.10.0-Setup.exe");
        Check("version four parts", Releases.Text(new Version(1, 10, 0, 0)), "1.10.0");
        Check("checksum file", Releases.ParseSha256($"{digest.ToUpperInvariant()}  ReadyRTSPViewerRecorder-1.10.0-Setup.exe"), digest);
        string notes = Releases.NotesToPlainText(rel?.Notes);
        Check("notes plain", notes.Split('\n')[0], "What's new");
        Check("notes bullet and link", notes.Split('\n')[1], "• Updates that install themselves");
        Check("notes table", notes.Contains("• Setup — Installer"), true);
        Check("notes quote and nested bullet", Releases.NotesToPlainText("> Not signed yet\n  - inner"), "Not signed yet\n  • inner");

        var now = new DateTime(2026, 12, 13, 17, 0, 0, DateTimeKind.Utc);
        Version v15 = new(1, 9, 0), v16 = new(1, 10, 0);
        var s = new AppSettings();
        Check("defaults on", s.CheckForUpdates && s.AutoUpdate, true);
        Check("record none", UpdateRecord.AfterStart(s, v15, false, _ => false, now, out _, out _), UpdateRecord.Outcome.None);
        UpdateRecord.Starting(s, v16);
        s.UpdateInstallerPid = 42;
        Check("record still installing", UpdateRecord.AfterStart(s, v15, false, pid => pid == 42, now, out _, out _), UpdateRecord.Outcome.StillInstalling);
        Check("record installed", UpdateRecord.AfterStart(s, v16, true, pid => pid == 42, now, out var wanted, out _), UpdateRecord.Outcome.Installed);
        Check("record installed version", wanted?.ToString(), "1.10.0");
        Check("record cleared", s.UpdateInstalling, null);
        UpdateRecord.Starting(s, v16);
        Check("record failed", UpdateRecord.AfterStart(s, v15, true, _ => false, now, out _, out bool told), UpdateRecord.Outcome.NotInstalled);
        Check("record failed not told before", told, false);
        Check("record waits a day", UpdateRecord.RecentlyFailed(s, v16, now.AddHours(19)), true);
        Check("record tries again", UpdateRecord.RecentlyFailed(s, v16, now.AddHours(21)), false);
        Check("record newer not held", UpdateRecord.RecentlyFailed(s, new Version(1, 10, 1), now), false);
        Check("record clock set back", UpdateRecord.RecentlyFailed(s, v16, now.AddDays(-3)), false);
        UpdateRecord.Starting(s, v16);
        UpdateRecord.AfterStart(s, v15, true, _ => false, now.AddDays(1), out _, out told);
        Check("record failed again told before", told, true);
        UpdateRecord.AfterStart(s, v16, false, _ => false, now, out _, out _);
        Check("record failure forgotten once in", s.UpdateFailedVersion, null);
        s.SkipVersion = "1.10.0";
        Check("record skipped", UpdateRecord.Skipped(s, v16), true);
        Check("record skip per version", UpdateRecord.Skipped(s, new Version(1, 10, 1)), false);

        lines.Insert(0, $"{lines.Count - failed} passed, {failed} failed");
        File.WriteAllLines(outPath, lines);
        return failed == 0 ? 0 : 1;
    }
}
