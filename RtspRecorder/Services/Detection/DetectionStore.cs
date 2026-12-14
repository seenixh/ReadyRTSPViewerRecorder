using System.Text.Json;
using System.Text.Json.Serialization;

namespace RtspRecorder.Services.Detection;

/// <summary>What was found in one recording (saved next to it, in the recordings folder's "Detections" folder).</summary>
public sealed class DetectionFile
{
    /// <summary>
    /// Bumped when the detector changes enough that older results should be checked again
    /// (2: vehicles only count while they're moving, not while parked).
    /// </summary>
    // 2: vehicles marked only while moving. 3: vehicles followed behind the pillar and parked cars, people who walk
    // behind something stay one mark.
    public const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    /// <summary>Checked by an older version of the detector (its results may differ from what it finds now).</summary>
    [JsonIgnore] public bool Outdated => Version < CurrentVersion;
    /// <summary>The whole recording was checked (not just part of it, e.g. detection was turned on halfway).</summary>
    public bool Complete { get; set; }
    public DateTime Checked { get; set; } = DateTime.Now;
    public List<DetectedEvent> Events { get; set; } = [];
}

/// <summary>
/// Reads and writes <see cref="DetectionFile"/>s: "&lt;recordings folder&gt;\Detections\&lt;recording file name&gt;.json".
/// </summary>
public static class DetectionStore
{
    public const string FolderName = "Detections";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Pictures of what was found (the Activity lists' small pictures), one folder per recording.</summary>
    public const string PicturesFolderName = "Pictures";

    public static string PathFor(string videoPath) =>
        Path.Combine(Path.GetDirectoryName(videoPath) ?? "", FolderName, Path.GetFileName(videoPath) + ".json");

    /// <summary>"&lt;recordings folder&gt;\Detections\Pictures\&lt;recording file name&gt;".</summary>
    public static string PicturesFolderFor(string videoPath) =>
        Path.Combine(Path.GetDirectoryName(videoPath) ?? "", FolderName, PicturesFolderName, Path.GetFileName(videoPath));

    public static DetectionFile? Load(string videoPath)
    {
        try
        {
            var path = PathFor(videoPath);
            return File.Exists(path) ? JsonSerializer.Deserialize<DetectionFile>(File.ReadAllText(path), Json) : null;
        }
        catch
        {
            return null; // unreadable: treat as not checked
        }
    }

    public static void Save(string videoPath, DetectionFile data)
    {
        try
        {
            var path = PathFor(videoPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, Json));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Not being able to save what was found must never get in the way of recording.
        }
    }

    public static void Delete(string videoPath)
    {
        try
        {
            var path = PathFor(videoPath);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // In use or gone; tidied up next time.
        }
        DeletePictures(videoPath);
    }

    /// <summary>Deletes the pictures of what was found in a recording.</summary>
    public static void DeletePictures(string videoPath)
    {
        try
        {
            var pictures = PicturesFolderFor(videoPath);
            if (Directory.Exists(pictures)) Directory.Delete(pictures, recursive: true);
        }
        catch
        {
            // In use or gone; tidied up next time.
        }
    }

    /// <summary>Removes saved results whose recording no longer exists (deleted or moved). Returns how many.</summary>
    public static int DeleteOrphans(string recordingsFolder)
    {
        int removed = 0;
        try
        {
            var folder = Path.Combine(recordingsFolder, FolderName);
            if (!Directory.Exists(folder)) return 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
            {
                var video = Path.Combine(recordingsFolder, Path.GetFileNameWithoutExtension(file));
                if (File.Exists(video)) continue;
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch
                {
                    // Try again next time.
                }
            }
            var pictures = Path.Combine(folder, PicturesFolderName);
            if (Directory.Exists(pictures))
            {
                foreach (var dir in Directory.EnumerateDirectories(pictures))
                {
                    if (File.Exists(Path.Combine(recordingsFolder, Path.GetFileName(dir)))) continue;
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                    catch
                    {
                        // Try again next time.
                    }
                }
            }
        }
        catch
        {
            // Folder not readable.
        }
        return removed;
    }

    /// <summary>"2 people, 1 vehicle" (only the kinds wanted), or "" when nothing was found.</summary>
    public static string Summary(IEnumerable<DetectedEvent> events, Func<DetectionCategory, bool> wanted)
    {
        var parts = new List<string>();
        foreach (var (category, one, many) in new[] { (DetectionCategory.Person, "person", "people"), (DetectionCategory.Vehicle, "vehicle", "vehicles"), (DetectionCategory.Animal, "animal", "animals") })
        {
            if (!wanted(category)) continue;
            int count = events.Where(e => e.Category == category).Sum(e => Math.Max(1, e.Count));
            if (count > 0) parts.Add($"{count} {(count == 1 ? one : many)}");
        }
        return string.Join(", ", parts);
    }
}
