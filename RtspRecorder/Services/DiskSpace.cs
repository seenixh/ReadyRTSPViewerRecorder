using System.Runtime.InteropServices;

namespace RtspRecorder.Services;

/// <summary>Free space on the drive (or network share) that holds a folder.</summary>
public static class DiskSpace
{
    /// <summary>Free bytes this Windows account can use where <paramref name="folder"/> is, or null if unknown.</summary>
    public static long? FreeBytes(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var path = Path.GetFullPath(folder.Trim());
            // The folder may not exist yet (it's made when recording starts): ask about the nearest one that does.
            while (!Directory.Exists(path))
            {
                var parent = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(parent)) return null;
                path = parent;
            }
            if (!path.EndsWith('\\')) path += "\\";
            return GetDiskFreeSpaceEx(path, out var free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"C:" or "\\server\share", for messages.</summary>
    public static string DriveName(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder.Trim())) ?? "";
            return root.TrimEnd('\\');
        }
        catch
        {
            return "";
        }
    }

    public const long GB = 1024L * 1024 * 1024;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForUser, out ulong total, out ulong totalFree);
}
