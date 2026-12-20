using System.Windows;
using System.Windows.Controls;
using RtspRecorder.Services;

namespace RtspRecorder;

/// <summary>
/// Watched finds: a find counts as watched once the picture has played on through to its end (not jumped past it), or
/// when it's marked so from its right-click menu. Watched finds are dimmed on the timeline and ticked in the Activity
/// list, the hover card says so, and auto play can start from the first find on the timeline not watched yet.
/// </summary>
public partial class ViewerWindow
{
    private DateTime? _watchLast; // where the picture was at the last tick

    private void SetUpWatched()
    {
        Marks.IsWatched = WatchedFinds.Has;
        WatchedFinds.Changed += OnWatchedChanged;
    }

    private void OnWatchedChanged()
    {
        Marks.InvalidateVisual();
        foreach (var item in _activity) item.Watched = WatchedFinds.Has(item.Mark);
    }

    /// <summary>Each tick: the finds whose end the picture just played through (playing on, not jumping) are watched.</summary>
    private void WatchTick()
    {
        if (_mode == Mode.Live || _marks.Count == 0)
        {
            _watchLast = null;
            return;
        }
        var position = CurrentPosition();
        if (_watchLast is { } last && position > last && position - last < TimeSpan.FromSeconds(3))
        {
            List<TimelineMark>? done = null;
            foreach (var mark in _marks)
            {
                if (mark.File == null || mark.Event == null) continue;
                // (into its last second, so a find that ends with its recording counts too)
                var end = mark.End - TimeSpan.FromSeconds(Math.Min(1, (mark.End - mark.Start).TotalSeconds / 2));
                if (last < end && position >= end) (done ??= []).Add(mark);
            }
            if (done != null)
            {
                if (Updater.SeparateCopy)
                    _host.Log("Test: watched " + string.Join(", ", done.Select(m => $"{m.Category} {m.Start:HH:mm:ss}")) + ".");
                WatchedFinds.Set(done, watched: true);
            }
        }
        _watchLast = position;
    }

    /// <summary>The oldest find on the timeline not watched yet.</summary>
    private TimelineMark? FirstNotWatched() =>
        _marks.Where(m => m.File != null && m.Event != null && !WatchedFinds.Has(m)).MinBy(m => m.Start);

    /// <summary>Auto play forward from the oldest find on the timeline not watched yet.</summary>
    private MenuItem AutoPlayNotWatchedItem()
    {
        var item = new MenuItem { Header = "Auto play from the first not watched" };
        ToolTipService.SetShowOnDisabled(item, true);
        ShowNotWatched(item);
        item.Click += AutoPlayNotWatched_Click;
        return item;
    }

    private void ShowNotWatched(MenuItem item)
    {
        var first = FirstNotWatched();
        item.IsEnabled = first != null;
        item.ToolTip = first != null
            ? $"Plays forward from the oldest find on the timeline you haven't watched ({first.Start:ddd d MMM HH:mm:ss}). × on its bar ends it."
            : "You've watched every find on the timeline.";
    }

    private void AutoPlayNotWatched_Click(object sender, RoutedEventArgs e)
    {
        if (FirstNotWatched() is { } first) StartAutoPlay(first, forward: true);
        else ShowStatus("You've watched every find on the timeline.");
    }

    /// <summary>Mark as watched (or not), and the same for all the finds on the timeline.</summary>
    private IEnumerable<MenuItem> WatchedItems(TimelineMark mark)
    {
        bool watched = WatchedFinds.Has(mark);
        var one = new MenuItem { Header = watched ? "Mark as not watched" : "Mark as watched" };
        one.Click += (_, _) => WatchedFinds.Set([mark], !watched);
        var all = new MenuItem { Header = "All the finds on the timeline" };
        var allWatched = new MenuItem { Header = "Mark as watched" };
        allWatched.Click += (_, _) => SetAllWatched(true);
        var allNot = new MenuItem { Header = "Mark as not watched" };
        allNot.Click += (_, _) => SetAllWatched(false);
        all.Items.Add(allWatched);
        all.Items.Add(allNot);
        return [one, all];
    }

    private void SetAllWatched(bool watched)
    {
        var marks = _marks.Where(m => m.File != null && m.Event != null).ToList();
        WatchedFinds.Set(marks, watched);
        ShowStatus($"{marks.Count} {(marks.Count == 1 ? "find" : "finds")} on the timeline marked {(watched ? "watched" : "not watched")}.");
    }

    // The Activity list's right-click menu

    private void ActivityMenu_Opened(object sender, RoutedEventArgs e)
    {
        Menu_Opened(sender, e);
        ShowNotWatched(ActivityAutoNotWatchedItem);
        ShowResume(ActivityResumeItem);
        bool watched = ActivityListBox.SelectedItem is ActivityItem item && WatchedFinds.Has(item.Mark);
        ActivityWatchedItem.Header = watched ? "Mark as not watched" : "Mark as watched";
    }

    private void ActivityWatched_Click(object sender, RoutedEventArgs e)
    {
        if (ActivityListBox.SelectedItem is ActivityItem item) WatchedFinds.Set([item.Mark], !WatchedFinds.Has(item.Mark));
    }
}
