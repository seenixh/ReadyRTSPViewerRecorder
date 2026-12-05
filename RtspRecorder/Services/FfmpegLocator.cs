namespace RtspRecorder.Services;

/// <summary>Finds ffmpeg.exe: a user-chosen path first, then next to the app, PATH, and common install locations.</summary>
public static class FfmpegLocator
{
    public static string? Find(string? preferredPath)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath) && File.Exists(preferredPath))
            return Path.GetFullPath(preferredPath);

        foreach (var candidate in Candidates())
        {
            try
            {
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries and inaccessible folders.
            }
        }

        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "ffmpeg.exe");
        yield return Path.Combine(baseDir, "ffmpeg", "ffmpeg.exe");
        yield return Path.Combine(baseDir, "ffmpeg", "bin", "ffmpeg.exe");

        // The process PATH may be stale (e.g. FFmpeg was installed after this app or its parent started),
        // so also read the persisted user and machine PATH values.
        var pathValues = new[]
        {
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
        };
        foreach (var dir in pathValues
                     .Where(p => !string.IsNullOrEmpty(p))
                     .SelectMany(p => p!.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                     .Select(d => Environment.ExpandEnvironmentVariables(d.Trim().Trim('"')))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string candidate;
            try { candidate = Path.Combine(dir, "ffmpeg.exe"); }
            catch { continue; }
            yield return candidate;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        yield return Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        foreach (var found in FindInWingetPackages(wingetPackages)) yield return found;

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Path.Combine(programFiles, "ffmpeg", "bin", "ffmpeg.exe");
        yield return @"C:\ffmpeg\bin\ffmpeg.exe";
        yield return @"C:\ProgramData\chocolatey\bin\ffmpeg.exe";
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims", "ffmpeg.exe");
    }

    private static IEnumerable<string> FindInWingetPackages(string packagesDir)
    {
        if (!Directory.Exists(packagesDir)) yield break;

        string[] packageDirs;
        try { packageDirs = Directory.GetDirectories(packagesDir, "*FFmpeg*"); }
        catch { yield break; }

        foreach (var package in packageDirs)
        {
            string[] builds;
            try { builds = Directory.GetDirectories(package); }
            catch { continue; }

            foreach (var build in builds.OrderByDescending(b => b, StringComparer.OrdinalIgnoreCase))
            {
                yield return Path.Combine(build, "bin", "ffmpeg.exe");
                yield return Path.Combine(build, "ffmpeg.exe");
            }
        }
    }
}
