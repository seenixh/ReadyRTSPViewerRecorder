using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using RtspRecorder.Services.Detection;

namespace RtspRecorder;

/// <summary>One find in the viewer's Activity list: what, when, how long, and a small picture of it (loaded when shown).</summary>
public sealed class ActivityItem : INotifyPropertyChanged
{
    private ImageSource? _picture;
    private string _pictureNote = "";

    public ActivityItem(TimelineMark mark)
    {
        Mark = mark;
        Key = Make(mark);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public TimelineMark Mark { get; }

    /// <summary>Which find this is (the same find keeps its picture when the list is rebuilt).</summary>
    public string Key { get; }

    public static string Make(TimelineMark m) =>
        $"{m.File?.Path}|{m.Category}|{m.Event?.Start:0.0}|{m.Event?.BestAt:0.00}";

    public string What => TimelineMarks.What(Mark);

    public string When => (Mark.Start.Date == DateTime.Today ? "" : Mark.Start.ToString("ddd d MMM ")) + Mark.Start.ToString("HH:mm:ss");

    public string Length
    {
        get
        {
            var seconds = Math.Max(1, (int)Math.Round((Mark.End - Mark.Start).TotalSeconds));
            return seconds < 60 ? $"{seconds} s" : $"{seconds / 60} min {seconds % 60:00} s";
        }
    }

    public Brush Brush => TimelineMarks.BrushFor(Mark.Category);

    /// <summary>Asked for already (loading, loaded, or there was none).</summary>
    public bool PictureAsked { get; set; }

    public ImageSource? Picture
    {
        get => _picture;
        set
        {
            if (ReferenceEquals(_picture, value)) return;
            _picture = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Shown where the picture goes while there isn't one ("…", or why not).</summary>
    public string PictureNote
    {
        get => _pictureNote;
        set
        {
            if (_pictureNote == value) return;
            _pictureNote = value;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
