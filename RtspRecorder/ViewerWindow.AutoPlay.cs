using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RtspRecorder.Services;

namespace RtspRecorder;

/// <summary>
/// Auto play, from the right-click menu of a find on the timeline or its hover card: the finds play one after another,
/// each from just before it starts (as Watch does) to just after it ends, from the one picked through the later ones
/// (forward) or the earlier ones (reverse). Finds that overlap play straight on, without going back. It's a mode of its
/// own that × on its bar ends, or Live (the live picture): meanwhile the seek buttons (back / forward, frame by frame,
/// pause / play) are greyed out, saying so in bold on hover, and their keys do nothing (Space pauses and plays auto play); a find clicked on the timeline or in the Activity
/// list (or Ctrl+← / →) is where it goes on from. Out of finds on the timeline (or with the live picture showing), it
/// waits at the end of the last one, saying so, until closed or sent back. The stretch playing is lit on the timeline,
/// and a bar says how long it has left, which one of how many it is, when it was recorded and what it is. Its buttons:
/// Move (top or bottom, kept in the settings; at its left edge); the older find (back in the queue going forward, next
/// in it in reverse), pause, the newer find (next in the queue going forward, back in it in reverse), replay the find
/// playing, and Resume (back to where auto play was before: kept in the settings, so also after closing it or the app)
/// left of the countdown; Quick save and Adjust clip length (auto play waits, paused, while the Save a clip window is
/// open); Auto play controls only (the timeline and the other controls go, leaving the bar; kept), Close, and Hide
/// (full screen only: it then shows only with the controls). At the bottom it sits at the top of the control panel, or
/// across the bottom of the picture while the full-screen controls are hidden; at the top, across the top of the picture.
/// </summary>
public partial class ViewerWindow
{
    /// <summary>Each find plays on for a moment after it ends.</summary>
    private static readonly TimeSpan AutoPlayTail = TimeSpan.FromSeconds(1);

    private TimelineMark? _autoMark; // the find playing; null when auto play is off
    private bool _autoForward;
    private DateTime _autoSeekAt;
    private int _autoNumber;         // which one of the run is playing (1 = the first)
    private ActivityItem? _autoItem; // the find playing, for the bar's clip buttons
    private bool _autoBarHide;       // Hide (full screen): the bar shows only with the controls...
    private bool _autoBarSuppressed; // ...and not even with them until they next come up (it was just hidden)
    private string? _autoDone;       // it played the last find (or the live picture took over): it waits, saying so
    private (string Key, DateTime Start, bool Forward)? _resumeFrom;                    // where auto play was before this run
    private (string Key, DateTime Start, bool Forward, DateTime Until)? _resumeLooking; // Resume, waiting for the timeline

    private bool AutoPlaying => _autoMark != null;

    /// <summary>Auto play forward and Auto play reverse, for a find's menu (reverse from <paramref name="reverseFrom"/>
    /// if given: on a pill, the newest of its finds).</summary>
    private IEnumerable<MenuItem> AutoPlayItems(TimelineMark mark, TimelineMark? reverseFrom = null)
    {
        var forward = new MenuItem
        {
            Header = "Auto play forward",
            ToolTip = "Plays this find, then each one after it in turn, until the last one on the timeline. × on its bar ends it.",
        };
        forward.Click += (_, _) => StartAutoPlay(mark, forward: true);
        var from = reverseFrom ?? mark;
        var reverse = new MenuItem
        {
            Header = "Auto play reverse",
            ToolTip = (TimelineMarks.SameFind(from, mark) ? "Plays this find" : $"Plays the newest of the finds here ({from.Start:HH:mm:ss})") +
                      ", then each one before it in turn, going back to the first one on the timeline. × on its bar ends it.",
        };
        reverse.Click += (_, _) => StartAutoPlay(from, forward: false);
        return [forward, reverse];
    }

    private void StartAutoPlay(TimelineMark mark, bool forward, bool resuming = false)
    {
        var start = CurrentMarkFor(mark) ?? mark;
        // Where auto play was before this (this run, or the last one: kept in the settings), for Resume
        _resumeFrom = !resuming && LastAutoPlay() is { } last && last.Key != WatchedFinds.KeyOf(start) ? last : null;
        _resumeLooking = null;
        _autoForward = forward;
        _autoNumber = 0;
        _autoBarHide = _autoBarSuppressed = false;
        // The left button goes to the older find and the right one to the newer, so in reverse the left one is next
        string older = forward ? "Back in queue" : "Next in queue", newer = forward ? "Next in queue" : "Back in queue";
        AutoBackButton.ToolTip = older;
        AutoNextButton.ToolTip = newer;
        System.Windows.Automation.AutomationProperties.SetName(AutoBackButton, older);
        System.Windows.Automation.AutomationProperties.SetName(AutoNextButton, newer);
        PlayAutoMark(start, seek: true);
        if (!resuming) ShowStatus($"Auto play {(forward ? "forward" : "reverse")}: × on its bar ends it.");
    }

    private void PlayAutoMark(TimelineMark mark, bool seek)
    {
        _autoMark = mark;
        _autoDone = null;
        _autoNumber++;
        if (seek)
        {
            Marks.HideCard();
            SeekToMark(mark);
            _autoSeekAt = DateTime.Now;
        }
        int left = MarksLeft(mark);
        if (Updater.SeparateCopy)
            _host.Log($"Test: auto play {(_autoForward ? "forward" : "reverse")}, {(seek ? "jumped to" : "playing on into")} " +
                      $"{mark.Category} {mark.Start:HH:mm:ss}-{mark.End:HH:mm:ss}, {left} left.");
        RememberAutoPlay(mark);
        ShowPageOf(mark); // (Lines paged: the page it's on)
        _autoItem = new ActivityItem(mark);
        ShowClipState(_autoItem);
        AutoPlayButtons.Content = _autoItem;
        UpdateAutoPlayBar(landing: seek);
        PlaceAutoPlayBar();
        UpdateUi();
    }

    /// <summary>Close (× on its bar): auto play ends (as it does with Live).</summary>
    private void AutoClose_Click(object sender, RoutedEventArgs e) => StopAutoPlay();

    private void StopAutoPlay()
    {
        if (_autoMark == null) return;
        ClearAutoPlay();
        if (Updater.SeparateCopy) _host.Log($"Test: auto play stopped at {CurrentPosition():HH:mm:ss}.");
        ShowStatus("Auto play closed. Resume auto play (a find's right-click menu) goes back to where it was.");
        UpdateUi();
    }

    /// <summary>A find picked during auto play (clicked on the timeline or in the Activity list, or Ctrl+← / →): auto
    /// play goes on from it, the same way.</summary>
    private void AutoPlayGoTo(TimelineMark mark) => PlayAutoMark(CurrentMarkFor(mark) ?? mark, seek: true);

    /// <summary>Every tick: on to the next find once this one has played (or its recording ended).</summary>
    private void AutoPlayTick()
    {
        if (_tick % 4 == 0) TestAutoPlayTick();
        ResumeTick();
        if (_autoMark is not { } mark || _autoDone != null) return; // (done: it waits)
        bool landing = DateTime.Now - _autoSeekAt < TimeSpan.FromSeconds(1); // the jump is landing
        UpdateAutoPlayBar(landing);
        if (landing) return;
        if (_mode == Mode.Live)
        {
            // Played up to what's being recorded now (or Live was pressed): the live picture took over
            FinishAutoPlay("The live picture took over", "the live picture took over");
            return;
        }
        if (_replayPaused && !_replayEnded) return;                       // paused (Space): it waits
        var position = CurrentPosition();
        var current = CurrentMarkFor(mark) ?? mark;                       // (a find still going on grows)
        if (!_replayEnded && position < current.End + AutoPlayTail) return;

        if (NextAutoMark(current, position) is { } next) PlayAutoMark(next.Mark, next.Seek);
        else FinishAutoPlay();
    }

    /// <summary>No finds left (or the live picture took over): the picture pauses at the end of the last one and auto
    /// play waits there, saying so, until it's closed or sent back (back in the queue, replay, a find picked).</summary>
    private void FinishAutoPlay(string? bar = null, string? why = null)
    {
        _autoDone = bar ?? (_autoForward ? "That was the last find" : "That was the first find");
        why ??= _autoForward ? "that was the last find on the timeline" : "that was the first find on the timeline";
        if (Updater.SeparateCopy) _host.Log($"Test: auto play done at {CurrentPosition():HH:mm:ss} ({_autoDone}).");
        if (_mode != Mode.Live && !_replayPaused && !_replayEnded) TogglePause();
        ShowStatus($"Auto play is done: {why}. × on its bar ends it.");
        UpdateAutoPlayBar(landing: false);
        UpdateUi();
    }

    private void ClearAutoPlay()
    {
        _autoMark = null;
        _autoDone = null;
        _autoItem = null;
        AutoPlayButtons.Content = null;
        PlaceAutoPlayBar();
    }

    /// <summary>The bar: time left in the find (all of it while the jump to it lands), which one of how many, when, what.</summary>
    private void UpdateAutoPlayBar(bool landing)
    {
        if (_autoMark is not { } mark) return;
        var current = CurrentMarkFor(mark) ?? mark;
        string way = _autoForward ? "Forward" : "Reverse";
        if (_autoDone != null)
        {
            AutoCountdownText.Text = "Done";
            AutoNumberText.Text = $"{_autoDone} · {way}";
        }
        else
        {
            var length = current.End + AutoPlayTail - (current.Start - WatchLead);
            var left = landing ? length : current.End + AutoPlayTail - CurrentPosition();
            if (left > length) left = length;
            if (left < TimeSpan.Zero) left = TimeSpan.Zero;
            AutoCountdownText.Text = Countdown(left);
            AutoNumberText.Text = $"Currently playing {_autoNumber}/{_autoNumber + MarksLeft(current)} · {way}";
        }
        AutoWhenText.Text = $"{current.Start:ddd} {current.Start.ToString("d", CultureInfo.CurrentCulture)} " +
                            current.Start.ToString("T", CultureInfo.CurrentCulture);
        AutoWhatText.Text = TimelineMarks.What(current);
        AutoWhatDot.Fill = TimelineMarks.BrushFor(current.Category);
        bool paused = _autoDone != null || _replayPaused || _replayEnded;
        AutoPauseIcon.Text = paused ? "\uE768" : "\uE769";
        AutoPauseButton.ToolTip = _autoDone != null ? "Replay this clip (Space)" : paused ? "Play (Space)" : "Pause (Space)";
        AutoResumeButton.IsEnabled = _resumeFrom != null && _resumeLooking == null;
        AutoResumeButton.ToolTip = _resumeFrom is { } r
            ? $"Resume: back to where auto play was before ({r.Start:ddd d MMM HH:mm:ss}, {(r.Forward ? "forward" : "reverse")}), and on from there"
            : "Resume: nothing to go back to. It takes auto play back to where it was before this one (say, after closing it by mistake).";

        static string Countdown(TimeSpan t)
        {
            int s = (int)Math.Ceiling(t.TotalSeconds - 0.001);
            return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
        }
    }

    /// <summary>
    /// Where the bar goes, and how much of it shows. Two views:
    /// - The usual one: the bar sits at the top of the control panel (in full screen, that extends the panel's dark
    ///   background up). While the full-screen controls are hidden, only what's playing shows (the time left, which one
    ///   it is, when it was recorded and what was found) on a dark bar across the bottom of the picture; the controls
    ///   and the whole bar come back when the mouse moves.
    /// - Auto play controls only (its button, kept in the settings): the timeline and the other controls go, leaving the
    ///   whole bar at the bottom, also while the full-screen controls are hidden; until the button is clicked again or
    ///   auto play ends.
    /// Moved to the top (Move): across the top of the picture instead, on a dark bar, clear of the full-screen recordings
    /// list. Hide (full screen): not shown while the controls are hidden, nor until they next come up.
    /// </summary>
    private void PlaceAutoPlayBar()
    {
        bool top = _host.Settings.ViewerAutoPlayBarTop;
        bool controlsOnly = AutoPlaying && _host.Settings.ViewerAutoPlayControlsOnly;
        bool idle = _fullscreen && _controlsHidden;
        bool show = AutoPlaying && !(_fullscreen && _autoBarHide && (_controlsHidden || _autoBarSuppressed));
        var host = top ? OverlayAutoPlayTopHost : idle ? OverlayAutoPlayHost : AutoPlaySlot;
        if (!ReferenceEquals(AutoPlayBar.Parent, host))
        {
            if (AutoPlayBar.Parent is Border old) old.Child = null;
            host.Child = AutoPlayBar;
        }
        if (!ReferenceEquals(host, AutoPlaySlot)) host.Background = OverlayBarBrush();
        OverlayAutoPlayTopHost.Margin = new Thickness(0, 0,
            _fullscreen && OverlayFilesHost.Visibility == Visibility.Visible ? OverlayFilesHost.Width : 0, 0);
        foreach (var each in new[] { AutoPlaySlot, OverlayAutoPlayHost, OverlayAutoPlayTopHost })
            each.Visibility = show && ReferenceEquals(each, host) ? Visibility.Visible : Visibility.Collapsed;

        // Full screen with the controls hidden (the usual view): only what's playing, without the buttons
        bool infoOnly = idle && !controlsOnly;
        AutoStepButtons.Visibility = AutoPlayButtons.Visibility = AutoBarButtons.Visibility = AutoMoveButton.Visibility =
            infoOnly ? Visibility.Collapsed : Visibility.Visible;
        AutoBarMiddle.Margin = infoOnly ? new Thickness(0) : new Thickness(44, 0, 44, 0); // (clear of Move)
        AutoPlayBar.Padding = infoOnly ? new Thickness(18, 10, 18, 4) : new Thickness(18, 12, 18, 2);

        // Auto play controls only: no timeline or other controls (with only the bar left in the panel, room under it)
        TimelineArea.Visibility = ControlsRow.Visibility = controlsOnly ? Visibility.Collapsed : Visibility.Visible;
        AutoPlaySlot.Padding = new Thickness(0, 0, 0, controlsOnly ? 10 : 0);
        ControlPanel.Visibility = controlsOnly && top ? Visibility.Collapsed : Visibility.Visible; // (nothing left in it)
        AutoOnlyIcon.Text = controlsOnly ? "\uE70E" : "\uE70D";
        AutoOnlyButton.ToolTip = controlsOnly
            ? "Auto play controls only is on: click to bring back the timeline and the other controls"
            : "Auto play controls only: hides the timeline and the other controls, leaving this bar (until you click here again)";

        AutoMoveIcon.Text = top ? "\uE74B" : "\uE74A";
        AutoMoveButton.ToolTip = top
            ? "Move this bar to the bottom (it stays there until you move it again)"
            : "Move this bar to the top of the picture (it stays there until you move it again)";
        AutoHideButton.Visibility = _fullscreen ? Visibility.Visible : Visibility.Collapsed;
        AutoHideIcon.Text = _autoBarHide ? "\uE890" : "\uED1A";
        AutoHideButton.ToolTip = _autoBarHide
            ? "Show this bar all the time again (now it shows only with the controls)"
            : "Hide this bar for now: it shows again with the controls when you move the mouse";
    }

    // ------------------------------------------------------------------ the bar's buttons

    /// <summary>The left button: the older find (back in the queue going forward, next in it in reverse).</summary>
    private void AutoBack_Click(object sender, RoutedEventArgs e) => AutoStep(back: _autoForward);

    /// <summary>The right button: the newer find (next in the queue going forward, back in it in reverse).</summary>
    private void AutoNext_Click(object sender, RoutedEventArgs e) => AutoStep(back: !_autoForward);

    private void AutoPause_Click(object sender, RoutedEventArgs e) => AutoPause();

    /// <summary>Pause / play (the bar's button, Space); once done, the last find again.</summary>
    private void AutoPause()
    {
        if (_autoMark is not { } mark) return;
        if (_autoDone != null)
        {
            _autoNumber--;
            PlayAutoMark(CurrentMarkFor(mark) ?? mark, seek: true);
            return;
        }
        TogglePause();
        UpdateAutoPlayBar(landing: false);
    }

    /// <summary>Replay currently playing clip: this find again, from just before it starts (as the same one of the run).</summary>
    private void AutoReplay_Click(object sender, RoutedEventArgs e)
    {
        if (_autoMark is not { } mark) return;
        _autoNumber--;
        PlayAutoMark(CurrentMarkFor(mark) ?? mark, seek: true);
    }

    /// <summary>Next in queue: the next find, as when this one ends (none left: auto play is done). Back in queue: the one
    /// before, in auto play's order (before the first: this one again).</summary>
    private void AutoStep(bool back)
    {
        if (_autoMark is not { } mark) return;
        var current = CurrentMarkFor(mark) ?? mark;
        if (!back)
        {
            if (NextAutoMark(current, current.End + AutoPlayTail) is { } next) PlayAutoMark(next.Mark, seek: true);
            else FinishAutoPlay();
            return;
        }
        if (PreviousAutoMark(current) is { } previous)
        {
            _autoNumber = Math.Max(0, _autoNumber - 2); // (one less once PlayAutoMark counts it)
            PlayAutoMark(previous, seek: true);
            return;
        }
        _autoNumber--;
        PlayAutoMark(current, seek: true);
        ShowStatus(_autoForward ? "That's the start of the queue (the first find on the timeline): playing it again."
                                : "That's the start of the queue (the newest find): playing it again.");
    }

    private TimelineMark? PreviousAutoMark(TimelineMark current)
    {
        var marks = _marks;
        int index = IndexOfMark(current);
        if (_autoForward)
            return index > 0 ? marks[index - 1] : index < 0 ? marks.LastOrDefault(m => m.Start < current.Start) : null;
        return index >= 0
            ? (index + 1 < marks.Count ? marks[index + 1] : null)
            : marks.FirstOrDefault(m => m.Start > current.Start);
    }

    // ------------------------------------------------------------------ Resume

    /// <summary>Kept in the settings as where auto play is, for Resume.</summary>
    private void RememberAutoPlay(TimelineMark mark)
    {
        var settings = _host.Settings;
        string key = WatchedFinds.KeyOf(mark);
        if (settings.ViewerAutoPlayLastFind == key && settings.ViewerAutoPlayLastForward == _autoForward) return;
        settings.ViewerAutoPlayLastFind = key;
        settings.ViewerAutoPlayLastStart = mark.Start;
        settings.ViewerAutoPlayLastForward = _autoForward;
        settings.Save();
    }

    private (string Key, DateTime Start, bool Forward)? LastAutoPlay()
    {
        var settings = _host.Settings;
        return settings.ViewerAutoPlayLastFind is { Length: > 0 } key && settings.ViewerAutoPlayLastStart is { } start
            ? (key, start, settings.ViewerAutoPlayLastForward)
            : null;
    }

    /// <summary>Where Resume goes: during auto play, where it was before this run; otherwise where it last was.</summary>
    private (string Key, DateTime Start, bool Forward)? ResumePoint => AutoPlaying ? _resumeFrom : LastAutoPlay();

    private void AutoResume_Click(object sender, RoutedEventArgs e)
    {
        if (_resumeFrom is { } at) ResumeAutoPlay(at);
    }

    private void ResumeAutoPlay_Click(object sender, RoutedEventArgs e)
    {
        if (ResumePoint is { } at) ResumeAutoPlay(at);
        else ShowStatus("There's no auto play to go back to.");
    }

    /// <summary>Resume auto play, for a find's menu.</summary>
    private MenuItem ResumeAutoPlayItem()
    {
        var item = new MenuItem { Header = "Resume auto play" };
        ToolTipService.SetShowOnDisabled(item, true);
        ShowResume(item);
        item.Click += ResumeAutoPlay_Click;
        return item;
    }

    private void ShowResume(MenuItem item)
    {
        var at = ResumePoint;
        item.IsEnabled = at != null;
        item.ToolTip = at is { } r
            ? $"Auto play from where it was {(AutoPlaying ? "before this one" : "last")}: {r.Start:ddd d MMM HH:mm:ss}, {(r.Forward ? "forward" : "reverse")}."
            : AutoPlaying ? "Nothing to go back to: auto play wasn't anywhere else before this one." : "Auto play hasn't been used yet.";
    }

    /// <summary>Auto play from where it was, the way it was going. Not on the timeline: the timeline first covers back
    /// to it (a longer period), and auto play starts once its finds are there.</summary>
    private void ResumeAutoPlay((string Key, DateTime Start, bool Forward) at)
    {
        if (MarkForKey(at.Key) is { } mark)
        {
            StartAutoPlay(mark, at.Forward, resuming: true);
            ShowStatus($"Auto play resumed {(at.Forward ? "forward" : "reverse")} from {at.Start:ddd d MMM HH:mm:ss}. × on its bar ends it.");
            return;
        }
        var needed = DateTime.Now - at.Start + TimeSpan.FromMinutes(10);
        if (_range is not { } range || range < needed)
        {
            var preset = RangePresets.Select(p => p.Length).FirstOrDefault(length => length >= needed);
            SetRange(preset > TimeSpan.Zero ? preset : TimeSpan.FromHours(Math.Ceiling(needed.TotalHours)));
        }
        _resumeLooking = (at.Key, at.Start, at.Forward, DateTime.Now + TimeSpan.FromSeconds(30));
        if (AutoPlaying) UpdateAutoPlayBar(landing: false);
        ShowStatus($"Finding where auto play was ({at.Start:ddd d MMM HH:mm:ss})…");
    }

    /// <summary>Every tick while Resume waits for the timeline to show the find (it gives up after a while).</summary>
    private void ResumeTick()
    {
        if (_resumeLooking is not { } looking) return;
        if (MarkForKey(looking.Key) != null)
        {
            _resumeLooking = null;
            ResumeAutoPlay((looking.Key, looking.Start, looking.Forward));
        }
        else if (DateTime.Now > looking.Until)
        {
            _resumeLooking = null;
            if (AutoPlaying) UpdateAutoPlayBar(landing: false);
            ShowStatus($"Couldn't find where auto play was ({looking.Start:ddd d MMM HH:mm:ss}): its recording may be gone, or the filter hides it.");
        }
    }

    private TimelineMark? MarkForKey(string key) => _marks.FirstOrDefault(m => WatchedFinds.KeyOf(m) == key);

    // ------------------------------------------------------------------ the bar's views

    /// <summary>Auto play controls only, or the timeline and the other controls back (kept).</summary>
    private void AutoControlsOnly_Click(object sender, RoutedEventArgs e)
    {
        _host.Settings.ViewerAutoPlayControlsOnly = !_host.Settings.ViewerAutoPlayControlsOnly;
        _host.Settings.Save();
        PlaceAutoPlayBar();
    }

    private void AutoMove_Click(object sender, RoutedEventArgs e)
    {
        _host.Settings.ViewerAutoPlayBarTop = !_host.Settings.ViewerAutoPlayBarTop;
        _host.Settings.Save();
        PlaceAutoPlayBar();
    }

    private void AutoHide_Click(object sender, RoutedEventArgs e)
    {
        _autoBarHide = !_autoBarHide;
        _autoBarSuppressed = _autoBarHide;
        PlaceAutoPlayBar();
        if (_autoBarHide) ShowStatus("Auto play's bar is hidden: it shows again with the controls when you move the mouse.");
    }

    /// <summary>The next find to play, and whether to jump to it (an overlapping one has already begun: it plays on).</summary>
    private (TimelineMark Mark, bool Seek)? NextAutoMark(TimelineMark current, DateTime position)
    {
        var marks = _marks;
        int index = IndexOfMark(current);
        if (_autoForward)
        {
            var later = index >= 0 ? marks.Skip(index + 1) : marks.Where(m => m.Start > current.Start);
            foreach (var m in later)
            {
                if (m.End + AutoPlayTail <= position) continue; // played already, inside the one before
                return (m, m.Start - WatchLead > position);
            }
            return null;
        }
        var earlier = index >= 0 ? marks.Take(index).Reverse() : marks.Where(m => m.Start < current.Start).Reverse();
        return earlier.FirstOrDefault() is { } before ? (before, true) : null;
    }

    /// <summary>How many finds are left to play after this one (going forward, not those that play inside it).</summary>
    private int MarksLeft(TimelineMark mark)
    {
        int index = IndexOfMark(mark);
        if (!_autoForward) return index >= 0 ? index : _marks.Count(m => m.Start < mark.Start);
        var later = index >= 0 ? _marks.Skip(index + 1) : _marks.Where(m => m.Start > mark.Start);
        int left = 0;
        var reach = mark.End;
        foreach (var m in later)
        {
            if (m.End <= reach) continue;
            left++;
            reach = m.End;
        }
        return left;
    }

    private int IndexOfMark(TimelineMark mark)
    {
        var marks = _marks;
        for (int i = 0; i < marks.Count; i++)
        {
            if (TimelineMarks.SameFind(marks[i], mark)) return i;
        }
        return -1;
    }

    /// <summary>The find as it is on the timeline now (the timeline's marks are made afresh as it moves on).</summary>
    private TimelineMark? CurrentMarkFor(TimelineMark mark) => IndexOfMark(mark) is var i and >= 0 ? _marks[i] : null;

    /// <summary>The stretch auto play is playing, lit on the timeline (shares of it), or null.</summary>
    private (double From, double To)? AutoPlaySpan((DateTime Start, DateTime End) timeline)
    {
        if (_autoMark is not { } mark) return null;
        var current = CurrentMarkFor(mark) ?? mark;
        double total = Math.Max(1, (timeline.End - timeline.Start).TotalSeconds);
        double a = (current.Start - WatchLead - timeline.Start).TotalSeconds / total;
        double b = (current.End + AutoPlayTail - timeline.Start).TotalSeconds / total;
        return (Math.Clamp(a, 0, 1), Math.Clamp(b, 0, 1));
    }

    // Tests (a test copy only): RTSPRECORDER_TEST_AUTOPLAY=forward:N[:days] or reverse:N[:days] starts auto play from
    // the Nth find on the timeline (1 = the first), as its menu does, once there are finds; with days, the timeline
    // first covers that many days. Each step goes in the log ("Test: auto play …"). card:N[:days] opens the Nth find's
    // hover card instead, unwatched:0[:days] does what "Auto play from the first not watched" does, and resume:0[:days]
    // what "Resume auto play" does.
    private bool _testAutoPlayStarted;
    private int _testMarkCount, _testSameCount;

    private void TestAutoPlayTick()
    {
        if (_testAutoPlayStarted || Updater.TestEnv("RTSPRECORDER_TEST_AUTOPLAY") is not { } spec) return;
        var parts = spec.Split(':');
        if (parts.Length > 2 && _range == null && double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var days))
        {
            SetRange(TimeSpan.FromDays(days));
            return;
        }
        if (parts[0] == "range") // (only the period: no auto play)
        {
            _testAutoPlayStarted = _range != null;
            return;
        }
        if (parts[0] == "resume") // (with nothing on the timeline too: Resume makes it cover back to the find)
        {
            _testAutoPlayStarted = true;
            ResumeAutoPlay_Click(this, new RoutedEventArgs());
            return;
        }
        if (_marks.Count == 0 || !int.TryParse(parts.ElementAtOrDefault(1), out int n)) return;
        // (the folder is looked through and the finds load file by file: wait until no more come for a few seconds)
        _testSameCount = _marks.Count == _testMarkCount ? _testSameCount + 1 : 0;
        _testMarkCount = _marks.Count;
        if (_testSameCount < 3) return;
        _testAutoPlayStarted = true;
        var mark = _marks[Math.Clamp(n - 1, 0, _marks.Count - 1)];
        _host.Log($"Test: {_marks.Count} finds on the timeline: " +
                  string.Join(", ", _marks.Select(m => $"{m.Category} {m.Start:HH:mm:ss}-{m.End:HH:mm:ss}")));
        if (parts[0] == "unwatched")
        {
            AutoPlayNotWatched_Click(this, new RoutedEventArgs());
            return;
        }
        if (parts[0] == "card")
        {
            _host.Log("Test: marks drawn as: " + Marks.TestGroups());
            Marks.TestOpenCard(mark);
            if (Marks.TestRed is { } red) _host.Log($"Test: red line: {red.Category} {red.Start:HH:mm:ss}.");
            return;
        }
        StartAutoPlay(mark, forward: !parts[0].Equals("reverse", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Keys during auto play: Space pauses and plays it (as its bar's button does); the keys that move along the timeline
    /// do nothing, as their buttons are greyed out; Esc leaves full screen (or stops marking a clip) but doesn't end it;
    /// L and End go live, as the Live button does, which closes it.
    /// </summary>
    private bool AutoPlayKey(KeyEventArgs e)
    {
        if (!AutoPlaying) return false;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool none = mods == ModifierKeys.None;
        if (key == Key.Space && none)
        {
            AutoPause();
            return true;
        }
        if (key == Key.Escape && none)
        {
            if (_fullscreen || _clipStart != null) return false; // (as usual)
            ShowStatus("Auto play is on: × on its bar ends it.");
            return true;
        }
        if ((key is Key.Left or Key.Right && (none || mods == ModifierKeys.Shift))
            || (key is Key.Home or Key.OemComma or Key.OemPeriod && none))
        {
            ShowStatus("Auto play is on: its bar has the buttons (× ends it).");
            return true;
        }
        return false;
    }
}
