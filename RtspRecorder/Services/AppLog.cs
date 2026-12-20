using System.Text;
using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

public enum LogKind
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// The app's log, in %AppData%\RtspRecorder\logs (one file per day, kept for 30 days): what it does and what goes
/// wrong (errors and crashes with their details, warnings), each run starting with the version and Windows. Lines are
/// marked Info, Warning or Error. Personal details are masked before anything is written (see
/// <see cref="LogPrivacy"/>). Save logs… puts the recent days in one file to send (see <see cref="LogReport"/>).
/// </summary>
public static partial class AppLog
{
    private static readonly object Sync = new();

    public static string Folder { get; } = Path.Combine(AppSettings.SettingsFolder, "logs");

    /// <summary>"RtspRecorder_2026-12-18.log"</summary>
    public const string FilePattern = "RtspRecorder_*.log";

    /// <summary>Writes a line (masked), as Info, Warning or Error; without a level, it goes by what the line says.
    /// Returns the line as written, for the Log tab.</summary>
    public static string Write(string line, LogKind? level = null)
    {
        var masked = LogPrivacy.Scrub(line);
        try
        {
            var kind = level ?? LevelOf(line);
            lock (Sync)
            {
                Directory.CreateDirectory(Folder);
                var file = Path.Combine(Folder, $"RtspRecorder_{DateTime.Now:yyyy-MM-dd}.log");
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{kind}] {masked}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break recording.
        }
        return masked;
    }

    public static void Warn(string line) => Write(line, LogKind.Warning);

    public static void Error(string line) => Write(line, LogKind.Error);

    /// <summary>An error with its details (the exception's type, message and where it happened).</summary>
    public static void Error(string where, Exception ex) => Write($"{where}: {ex}", LogKind.Error);

    /// <summary>
    /// What a line without a level is: what went wrong (things that couldn't be done, FFmpeg's errors) is a warning,
    /// and the rest is information.
    /// </summary>
    public static LogKind LevelOf(string line)
    {
        if (line.StartsWith("Unhandled error", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Crash", StringComparison.OrdinalIgnoreCase)) return LogKind.Error;
        return Trouble().IsMatch(line) ? LogKind.Warning : LogKind.Info;
    }

    [GeneratedRegex(@"couldn't|can't|cannot|could not|\bfail(ed|s|ure)?\b|didn't work|didn't install|\berror\b|stopped unexpectedly|exited with code -?[1-9]|wrong password|not found|invalid|unsupported|refused|timed out|denied|lost",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Trouble();

    /// <summary>The log files, oldest first.</summary>
    public static List<string> Files()
    {
        try
        {
            return Directory.Exists(Folder)
                ? Directory.GetFiles(Folder, FilePattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                : [];
        }
        catch
        {
            return [];
        }
    }

    public static void DeleteOldLogs(TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            foreach (var file in Directory.EnumerateFiles(Folder, FilePattern))
            {
                if (DateTime.Now - File.GetLastWriteTime(file) > maxAge) File.Delete(file);
            }
        }
        catch
        {
            // Ignore.
        }
    }
}
