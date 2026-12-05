using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RtspRecorder;

/// <summary>One recorded file shown in the Files list.</summary>
public sealed class RecordingFile : INotifyPropertyChanged
{
    private bool _isActive;
    private long _size;
    private string _detectionSummary = "";

    public RecordingFile(string path, DateTime started)
    {
        Path = path;
        Started = started;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; }

    public string FileName => System.IO.Path.GetFileName(Path);

    public DateTime Started { get; }

    /// <summary>When FFmpeg finished the file (only known for files recorded while the app was running).</summary>
    public DateTime? Ended { get; set; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Details));
        }
    }

    public long Size
    {
        get => _size;
        set
        {
            if (_size == value) return;
            _size = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Details));
        }
    }

    /// <summary>What was found in it, e.g. "2 people, 1 vehicle", "checking…", or "" (nothing, or not checked).</summary>
    public string DetectionSummary
    {
        get => _detectionSummary;
        set
        {
            if (_detectionSummary == value) return;
            _detectionSummary = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Details));
        }
    }

    public string Details => (IsActive
        ? $"{Started:g} · {Format.Bytes(Size)} · recording…"
        : $"{Started:g} · {Format.Bytes(Size)}") + (_detectionSummary.Length > 0 ? " · " + _detectionSummary : "");

    /// <summary>
    /// The start time in a recording's name (prefix_YYYY-MM-DD_HH-MM-SS.ext). More reliable than the file's own
    /// dates, which change when files are copied or moved.
    /// </summary>
    public static DateTime? TimeFromName(string fileName)
    {
        var match = NameTimeRegex.Match(fileName);
        return match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time)
            ? time
            : null;
    }

    private static readonly System.Text.RegularExpressions.Regex NameTimeRegex =
        new(@"_(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})\.[A-Za-z0-9]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public void RefreshSize()
    {
        try
        {
            var info = new FileInfo(Path);
            if (info.Exists) Size = info.Length;
        }
        catch
        {
            // File may be locked or gone; keep the last known size.
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }
}
