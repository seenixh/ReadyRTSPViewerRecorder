using System.IO;

namespace RtspRecorder.Services;

/// <summary>
/// The finds that were watched: played to their end in the viewer, or marked so from a menu. The viewer dims them on
/// the timeline and ticks them in the Activity list, and auto play can start from the first one not watched. Kept in
/// watched-finds.txt in the settings folder, one find a line (when it started, what, and the recording's file name:
/// nothing personal); finds over a year old are dropped.
/// </summary>
internal static class WatchedFinds
{
    private const int MaxKept = 20_000;
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(366);
    private static HashSet<string>? _keys;

    /// <summary>Which finds are watched changed (the viewer redraws).</summary>
    public static event Action? Changed;

    private static string FilePath => Path.Combine(AppSettings.SettingsFolder, "watched-finds.txt");

    /// <summary>When the find started (to the tenth of a second), what, and the recording's file name.</summary>
    public static string KeyOf(TimelineMark mark) =>
        $"{mark.Start.ToString("yyyy-MM-dd'T'HH:mm:ss.f", System.Globalization.CultureInfo.InvariantCulture)}|{mark.Category}|{Path.GetFileName(mark.File?.Path)}";

    public static bool Has(TimelineMark mark) => Keys.Contains(KeyOf(mark));

    /// <summary>Marks finds watched or not; saves and tells the viewer when that changed anything.</summary>
    public static void Set(IEnumerable<TimelineMark> marks, bool watched)
    {
        bool changed = false;
        foreach (var mark in marks)
        {
            if (mark.File == null) continue;
            changed |= watched ? Keys.Add(KeyOf(mark)) : Keys.Remove(KeyOf(mark));
        }
        if (!changed) return;
        Save();
        Changed?.Invoke();
    }

    private static HashSet<string> Keys => _keys ??= Load();

    private static HashSet<string> Load()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(FilePath)) return keys;
            string oldest = (DateTime.Now - KeepFor).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            foreach (var line in File.ReadLines(FilePath))
            {
                if (line.Length > 10 && string.CompareOrdinal(line, 0, oldest, 0, 10) >= 0) keys.Add(line);
            }
        }
        catch (Exception)
        {
            // Unreadable: no finds are marked watched (it's only a help).
        }
        return keys;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.SettingsFolder);
            var tmp = FilePath + ".tmp";
            // Newest first (the lines start with the time), and no more than MaxKept
            File.WriteAllLines(tmp, Keys.OrderByDescending(k => k, StringComparer.Ordinal).Take(MaxKept));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception)
        {
            // Not saved: they stay marked until the viewer closes.
        }
    }
}
