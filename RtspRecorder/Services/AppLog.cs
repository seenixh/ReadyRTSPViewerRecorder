using System.Text;

namespace RtspRecorder.Services;

/// <summary>Writes the activity log to %AppData%\RtspRecorder\logs (one file per day, kept for 30 days).</summary>
public static class AppLog
{
    private static readonly object Sync = new();

    public static string Folder { get; } = Path.Combine(AppSettings.SettingsFolder, "logs");

    public static void Write(string line)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Folder);
                var file = Path.Combine(Folder, $"RtspRecorder_{DateTime.Now:yyyy-MM-dd}.log");
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break recording.
        }
    }

    public static void DeleteOldLogs(TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            foreach (var file in Directory.EnumerateFiles(Folder, "RtspRecorder_*.log"))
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
