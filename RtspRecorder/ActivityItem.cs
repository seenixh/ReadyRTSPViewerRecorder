using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using RtspRecorder.Services.Detection;

namespace RtspRecorder;

/// <summary>Quick save of a find: not yet, being saved, or saved.</summary>
public enum ClipState { None, Saving, Saved }

/// <summary>One find in the viewer's Activity list: what, when, how long, and a small picture of it (loaded when shown).</summary>
public sealed class ActivityItem : INotifyPropertyChanged
{
    private ImageSource? _picture;
    private string _pictureNote = "";
    private ClipState _clip;
    private bool _watched;

    public ActivityItem(TimelineMark mark)
    {
        Mark = mark;
        Key = Make(mark);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public TimelineMark Mark { get; private set; }

    /// <summary>The same find as it is now: it gets longer (and can count more people) while it's being recorded.</summary>
    public void Update(TimelineMark mark)
    {
        var old = Mark;
        Mark = mark;
        if (old.Count != mark.Count) OnPropertyChanged(nameof(What));
        if (old.Start != mark.Start) OnPropertyChanged(nameof(When));
        if (old.End - old.Start != mark.End - mark.Start) OnPropertyChanged(nameof(Length));
    }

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

    /// <summary>Quick save: whether the find is being (or was) saved as a clip; the buttons on the picture show it.</summary>
    public ClipState Clip => _clip;

    /// <summary>Being saved or saved: the buttons stay on the picture.</summary>
    public bool HasClip => _clip != ClipState.None;

    /// <summary>Played to its end in the viewer, or marked watched (the list dims it and ticks it).</summary>
    public bool Watched
    {
        get => _watched;
        set
        {
            if (_watched == value) return;
            _watched = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Where its clip was saved (Quick save).</summary>
    public string? ClipPath { get; private set; }

    public void SetClip(ClipState state, string? path)
    {
        ClipPath = path;
        if (_clip == state) return;
        _clip = state;
        OnPropertyChanged(nameof(Clip));
        OnPropertyChanged(nameof(HasClip));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>The Activity list's finds. Many at once are put in as one change: one by one, thousands take the list seconds.</summary>
public sealed class ActivityList : ObservableCollection<ActivityItem>
{
    public void ReplaceAll(IEnumerable<ActivityItem> items)
    {
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
