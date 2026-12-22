using System.Text;

namespace RtspRecorder.Services;

/// <summary>
/// A small text file that survives a power cut: it's written whole to the disk before it takes the old one's place, and
/// a second copy is kept beside it ("settings.backup.json"), used if the file turns out damaged. The copy is only
/// touched once the file itself is safely on the disk, so one of the two is always good.
/// </summary>
public static class SafeFile
{
    private static readonly object Sync = new();

    public static string BackupOf(string path) => Beside(path, ".backup");

    /// <summary>Where a damaged file with no good copy is kept, for a look at what can be saved by hand.</summary>
    public static string DamagedOf(string path) => Beside(path, ".damaged");

    private static string Beside(string path, string mark) =>
        Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path) + mark + Path.GetExtension(path));

    public static void Write(string path, string text)
    {
        lock (Sync)
        {
            WriteOne(path, text, flush: true);
            WriteOne(BackupOf(path), text, flush: false);
        }
    }

    private static void WriteOne(string path, string text, bool flush)
    {
        var tmp = path + ".tmp";
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(new UTF8Encoding(false).GetBytes(text));
            file.Flush(flushToDisk: flush); // (not only to Windows' memory, which a power cut empties)
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Reads the file with <paramref name="parse"/> (which throws, or gives null, if the text is no good). If it's
    /// damaged, reads the copy and puts it back in the file's place. Without the file there's nothing to read: deleting
    /// it still starts afresh. <c>Problem</c> says what was wrong with the file, if anything.
    /// </summary>
    public static (T? Value, string? Problem) Read<T>(string path, Func<string, T?> parse) where T : class
    {
        lock (Sync)
        {
            if (!File.Exists(path)) return (null, null);
            var backup = BackupOf(path);
            var (value, problem) = ReadOne(path, parse);
            if (value != null)
            {
                if (!File.Exists(backup)) Try(() => File.Copy(path, backup)); // (saved by a version without copies)
                return (value, null);
            }

            if (File.Exists(backup)) (value, _) = ReadOne(backup, parse);
            if (value != null) Try(() => WriteOne(path, File.ReadAllText(backup), flush: true));
            else Try(() => File.Copy(path, DamagedOf(path), overwrite: true));
            return (value, problem);
        }
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only a copy; the next save makes both */ }
    }

    private static (T? Value, string? Problem) ReadOne<T>(string path, Func<string, T?> parse) where T : class
    {
        try
        {
            return parse(File.ReadAllText(path)) is { } value ? (value, null) : (null, "it's empty");
        }
        catch (Exception ex)
        {
            return (null, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
