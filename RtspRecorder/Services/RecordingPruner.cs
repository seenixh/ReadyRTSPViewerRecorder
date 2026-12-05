using System.Text.RegularExpressions;

namespace RtspRecorder.Services;

/// <summary>
/// Finds and deletes old recordings. Only video files whose names follow this app's pattern
/// (anything_YYYY-MM-DD_HH-MM-SS.mp4/.mkv/.ts) directly in the recordings folder are ever touched, along with
/// what was found in them (in the app's own "Detections" folder); other files and sub-folders are left alone.
/// A file's age is taken from when it was last written (when it finished).
/// </summary>
public static partial class RecordingPruner
{
    public sealed record Candidate(string Path, long Size, DateTime LastWritten);

    public sealed record Result(int Deleted, long BytesFreed, int Failed, IReadOnlyList<string> DeletedPaths);

    public static IReadOnlyList<Candidate> FindExpired(string folder, int days, IEnumerable<string> keep)
    {
        if (days < 1 || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return [];

        var cutoff = DateTime.Now - TimeSpan.FromDays(days);
        var keepSet = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
        var result = new List<Candidate>();

        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            if (!RecordingNameRegex().IsMatch(file.Name)) continue;
            if (keepSet.Contains(file.FullName)) continue;
            if (file.LastWriteTime >= cutoff) continue;
            result.Add(new Candidate(file.FullName, file.Length, file.LastWriteTime));
        }
        return result;
    }

    public static Result Delete(IEnumerable<Candidate> candidates)
    {
        int deleted = 0, failed = 0;
        long bytes = 0;
        var paths = new List<string>();

        foreach (var candidate in candidates)
        {
            try
            {
                File.Delete(candidate.Path);
                deleted++;
                bytes += candidate.Size;
                paths.Add(candidate.Path);
                // What was found in it goes with it.
                Detection.DetectionStore.Delete(candidate.Path);
            }
            catch
            {
                failed++; // in use (e.g. open in a player) or no permission: try again next time
            }
        }
        return new Result(deleted, bytes, failed, paths);
    }

    [GeneratedRegex(@"^.+_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}\.(mp4|mkv|ts)$", RegexOptions.IgnoreCase)]
    private static partial Regex RecordingNameRegex();
}
