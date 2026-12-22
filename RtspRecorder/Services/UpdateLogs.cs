using System.Text;

namespace RtspRecorder.Services;

/// <summary>
/// The logs Setup writes while it updates the app ("update-1.16.0.txt"). Setup writes them itself, with the user's
/// folder in nearly every line, so it's given a place in the temporary files, and only a masked copy goes in the app's
/// logs folder (see <see cref="LogPrivacy"/>). Ones an older version had written straight there are masked too.
/// </summary>
public static class UpdateLogs
{
    public const string Pattern = "update-*.txt";

    /// <summary>The first line of a log that has been masked (so it isn't done again).</summary>
    public const string MaskedLine = "(Written by Setup; personal details are masked.)";

    /// <summary>"update-1.16.0.txt"</summary>
    public static string NameFor(string version) => $"update-{version}.txt";

    public static bool IsOne(string fileName) =>
        fileName.StartsWith("update-", StringComparison.OrdinalIgnoreCase) &&
        fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Moves the logs Setup left in <paramref name="from"/> into <paramref name="logs"/>, masked, and masks any there
    /// that aren't yet. Returns false when one is still being written: to be tried again in a moment.
    /// </summary>
    public static bool TidyUp(string from, string logs)
    {
        bool done = true;
        foreach (var file in In(from)) done &= Mask(file, Path.Combine(logs, Path.GetFileName(file)));
        foreach (var file in In(logs)) done &= Mask(file, file);
        return done;
    }

    /// <summary>Deletes the logs in a folder that match and haven't been written to for that long.</summary>
    public static void DeleteOld(string folder, string pattern, TimeSpan maxAge)
    {
        foreach (var file in In(folder, pattern))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > maxAge) File.Delete(file);
            }
            catch
            {
                // In use: next time.
            }
        }
    }

    private static List<string> In(string folder, string pattern = Pattern)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetFiles(folder, pattern).ToList() : [];
        }
        catch
        {
            return [];
        }
    }

    // The masked copy is written beside its place first, so a log is never left half written
    private static bool Mask(string file, string target)
    {
        var part = target + ".part";
        try
        {
            bool inPlace = string.Equals(file, target, StringComparison.OrdinalIgnoreCase);
            var written = File.GetLastWriteTimeUtc(file);
            var text = new StringBuilder();
            // (Not shared: this fails while Setup is still writing it)
            using (var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None), Encoding.UTF8))
            {
                var line = reader.ReadLine();
                if (inPlace && line == MaskedLine) return true;
                text.AppendLine(MaskedLine);
                for (; line != null; line = reader.ReadLine()) text.AppendLine(LogPrivacy.Scrub(line));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(part, text.ToString(), new UTF8Encoding(true));
            File.SetLastWriteTimeUtc(part, written); // it's sorted and deleted by its age
            File.Move(part, target, overwrite: true);
            if (!inPlace) File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(part); }
            catch { /* written over next time */ }
            return false;
        }
    }
}
