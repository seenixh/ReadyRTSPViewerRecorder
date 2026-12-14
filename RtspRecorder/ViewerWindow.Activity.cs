using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RtspRecorder.Services;

namespace RtspRecorder;

// The Activity list (what was found, with pictures), the pictures on the timeline's marks, saving clips, and opening
// at a moment (from an alert).
public partial class ViewerWindow
{
    private const int MostPicturesKept = 600;

    private readonly ObservableCollection<ActivityItem> _activity = [];
    private readonly Dictionary<string, ImageSource?> _pictures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<ImageSource?>> _picturesComing = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _picturesStop = new();
    private DateTime? _clipStart;
    private DateTime? _pendingWatch;

    private bool ActivityShown => _filesOpen && ActivityTab.IsChecked == true;

    private void SetUpActivity()
    {
        ActivityListBox.ItemsSource = _activity;
        Marks.MarkRightClicked += ShowMarkMenu;
        Marks.PictureFor = PictureOfAsync;
        Marks.ShowPictures = _host.Settings.ViewerHoverPictures;
        Closed += (_, _) => _picturesStop.Cancel();
    }

    // ------------------------------------------------------------------ the Activity list

    private void FilesView_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || FilesListBox == null) return;
        UpdateListShown();
        if (ActivityShown) UpdateActivityList();
    }

    /// <summary>Shows the recordings or the activity, with the note that goes with it.</summary>
    private void UpdateListShown()
    {
        bool activity = ActivityTab.IsChecked == true;
        FilesListBox.Visibility = activity ? Visibility.Collapsed : Visibility.Visible;
        ActivityListBox.Visibility = activity ? Visibility.Visible : Visibility.Collapsed;
        NoFilesText.Visibility = !activity && _host.FolderFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoActivityText.Visibility = activity && _activity.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FilesFolderText.Visibility = activity ? Visibility.Collapsed : Visibility.Visible;
        FilesHintText.Text = activity
            ? "Click one to watch it. Right-click to save it as a clip. The list shows what's on the timeline: to see more, show a longer period (the button above the timeline)."
            : "Double-click a recording to play it here. Right-click for more.";
    }

    /// <summary>Brings the Activity list up to date with the timeline's marks (newest first), keeping pictures already loaded.</summary>
    private void UpdateActivityList()
    {
        if (!ActivityShown) return;
        var marks = _marks.Where(m => m.File != null && m.Event != null).OrderByDescending(m => m.Start).ToList();
        bool same = marks.Count == _activity.Count;
        for (int i = 0; same && i < marks.Count; i++)
            same = ActivityItem.Make(marks[i]) == _activity[i].Key;
        if (!same)
        {
            var old = _activity.ToDictionary(a => a.Key, StringComparer.Ordinal);
            var selected = (ActivityListBox.SelectedItem as ActivityItem)?.Key;
            _activity.Clear();
            foreach (var m in marks)
            {
                var key = ActivityItem.Make(m);
                var item = old.TryGetValue(key, out var kept) && ReferenceEquals(kept.Mark.File, m.File) ? kept : new ActivityItem(m);
                _activity.Add(item);
                if (key == selected) ActivityListBox.SelectedItem = item;
            }
        }
        NoActivityText.Text = _filterHides && _activity.Count == 0
            ? DetectionSummaryText.Text + ". To see them, change the filter (the button above the timeline)."
            : DetectionSummaryText.Text.Length > 0 && _activity.Count == 0
            ? DetectionSummaryText.Text + "."
            : _range == null
                ? "Nothing found in this recording. To see more, show a longer period (the button above the timeline)."
                : "Nothing found on this timeline.";
        NoActivityText.Visibility = _activity.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A row came into view: get its picture (made once, then kept).</summary>
    private void ActivityItem_Loaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ActivityItem item) _ = LoadPictureAsync(item);
    }

    private async Task LoadPictureAsync(ActivityItem item)
    {
        if (item.PictureAsked) return;
        item.PictureAsked = true;
        if (item.Mark.File is not { } file || item.Mark.Event is null) return;
        if (!_pictures.ContainsKey(item.Key)) item.PictureNote = "…";
        ImageSource? picture;
        try
        {
            picture = await PictureOfAsync(item.Mark);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        // A recording still being written may not have that moment on disk yet: asked again later.
        if (picture == null && file.IsActive) item.PictureAsked = false;
        item.Picture = picture;
        item.PictureNote = picture == null ? "No picture" : "";
    }

    /// <summary>
    /// The picture of a mark's find, for the Activity list and the timeline's hover card: made (or fetched from the
    /// recording PC) once, then kept. Null if there's none, or not yet for the recording being made.
    /// </summary>
    private Task<ImageSource?> PictureOfAsync(TimelineMark mark)
    {
        var key = ActivityItem.Make(mark);
        if (_pictures.TryGetValue(key, out var known)) return Task.FromResult(known);
        if (_picturesComing.TryGetValue(key, out var coming)) return coming;
        var task = MakePictureAsync(key, mark);
        if (!task.IsCompleted) _picturesComing[key] = task;
        return task;
    }

    private async Task<ImageSource?> MakePictureAsync(string key, TimelineMark mark)
    {
        try
        {
            if (mark.File is not { } file || mark.Event is not { } found) return null;
            ImageSource? picture = null;
            try
            {
                var jpeg = await _host.PictureAsync(file, found, _picturesStop.Token);
                if (jpeg != null)
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 256;
                    image.StreamSource = new MemoryStream(jpeg);
                    image.EndInit();
                    image.Freeze();
                    picture = image;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _host.Log("Viewer: couldn't get a picture of what was found: " + ex.Message);
            }
            if (_pictures.Count >= MostPicturesKept) _pictures.Clear();
            // A recording still being written may not have that moment on disk yet: asked again next time.
            if (picture != null || !file.IsActive) _pictures[key] = picture;
            return picture;
        }
        finally
        {
            _picturesComing.Remove(key);
        }
    }

    /// <summary>The viewer's option: a picture in the card when hovering over a mark (in the mark and period menus).</summary>
    private MenuItem HoverPicturesItem()
    {
        var item = new MenuItem
        {
            Header = "Show a picture when hovering over a mark", IsCheckable = true,
            IsChecked = _host.Settings.ViewerHoverPictures,
        };
        item.Click += (_, _) =>
        {
            _host.Settings.ViewerHoverPictures = item.IsChecked;
            Marks.ShowPictures = item.IsChecked;
            _host.Settings.Save();
        };
        return item;
    }

    private ActivityItem? ActivityItemAt(object source) =>
        ItemsControl.ContainerFromElement(ActivityListBox, source as DependencyObject) is ListBoxItem { DataContext: ActivityItem item }
            ? item : null;

    private void ActivityListBox_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (ActivityItemAt(e.OriginalSource) is not { } item) return;
        ActivityListBox.SelectedItem = item;
        JumpTo(item.Mark);
    }

    private void ActivityListBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ActivityListBox.SelectedItem is not ActivityItem item) return;
        e.Handled = true;
        JumpTo(item.Mark);
    }

    private void WatchActivity_Click(object sender, RoutedEventArgs e)
    {
        if (ActivityListBox.SelectedItem is ActivityItem item) JumpTo(item.Mark);
    }

    private void ClipActivity_Click(object sender, RoutedEventArgs e)
    {
        if (ActivityListBox.SelectedItem is ActivityItem item) ClipOf(item.Mark);
    }

    /// <summary>A mark on the timeline was right-clicked.</summary>
    private void ShowMarkMenu(TimelineMark mark)
    {
        var menu = new ContextMenu();
        var watch = new MenuItem { Header = "Watch", FontWeight = FontWeights.SemiBold };
        watch.Click += (_, _) => JumpTo(mark);
        var clip = new MenuItem { Header = "Save as a clip…" };
        clip.Click += (_, _) => ClipOf(mark);
        menu.Items.Add(watch);
        menu.Items.Add(clip);
        menu.Items.Add(new Separator());
        menu.Items.Add(HoverPicturesItem());
        menu.Opened += Menu_Opened;
        menu.Closed += Menu_Closed;
        menu.PlacementTarget = Marks;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ clips

    private void ClipButton_Click(object sender, RoutedEventArgs e) => ToggleClip();

    /// <summary>First press: the clip starts here. Second press: it ends here, and the Save clip window opens.</summary>
    private void ToggleClip()
    {
        if (_clipStart is not { } start)
        {
            if (Timeline() == null)
            {
                ShowStatus("There's nothing recorded to make a clip of yet.");
                return;
            }
            _clipStart = CurrentPosition();
            ClipLabel.Text = "End clip";
            UpdateClipLabel(ControlsRow.ActualWidth);
            ClipButton.ToolTip = "Press here (or C) where the clip should end. Esc cancels it.";
            ShowStatus($"The clip starts at {_clipStart:HH:mm:ss}. Move to where it should end and press End clip (or C). Esc cancels it.");
            UpdateClipSpan(Timeline());
            return;
        }

        var end = CurrentPosition();
        CancelClip(quiet: true);
        var from = start < end ? start : end;
        var to = start < end ? end : start;
        if (to - from < TimeSpan.FromSeconds(1)) to = from + TimeSpan.FromSeconds(30);
        ShowClipDialog(from, to);
    }

    private void CancelClip(bool quiet = false)
    {
        if (_clipStart == null) return;
        _clipStart = null;
        ClipLabel.Text = "Clip";
        UpdateClipLabel(ControlsRow.ActualWidth);
        ClipButton.ToolTip = "Save part of the recordings as a clip: press here (or C) where it should start, then again where it should end";
        Marks.Span = null;
        if (!quiet) ShowStatus("No clip.");
    }

    /// <summary>In a narrow window only the icon shows, except "End clip" (it's how you finish one).</summary>
    private void UpdateClipLabel(double width)
    {
        bool label = width >= 1180 || _clipStart != null;
        ClipLabel.Visibility = label ? Visibility.Visible : Visibility.Collapsed;
        ClipIcon.Margin = new Thickness(0, 0, label ? 8 : 0, 0);
    }

    /// <summary>A find saved as a clip, with a little before and after.</summary>
    private void ClipOf(TimelineMark mark) =>
        ShowClipDialog(mark.Start - TimeSpan.FromSeconds(5), mark.End + TimeSpan.FromSeconds(5));

    private void ShowClipDialog(DateTime from, DateTime to)
    {
        if (to - from > ClipMaker.Longest) to = from + ClipMaker.Longest;
        var where = _host.IsRemote
            ? "Videos › Ready RTSP Viewer on this PC"
            : "the Clips folder inside the recordings folder";
        var dialog = new SaveClipDialog(from, to, where, _host.SaveClipAsync) { Owner = this };
        _openPopups++;
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            _openPopups--;
        }
    }

    /// <summary>While a clip is being marked, its stretch shows on the timeline.</summary>
    private void UpdateClipSpan((DateTime Start, DateTime End)? timeline)
    {
        if (_clipStart is not { } start || timeline is not { } t)
        {
            Marks.Span = null;
            return;
        }
        double total = Math.Max(1, (t.End - t.Start).TotalSeconds);
        double a = (start - t.Start).TotalSeconds / total;
        double b = (CurrentPosition() - t.Start).TotalSeconds / total;
        Marks.Span = (Math.Clamp(a, 0, 1), Math.Clamp(b, 0, 1));
    }

    // ------------------------------------------------------------------ opening at a moment

    /// <summary>Plays from just before <paramref name="moment"/> (an alert was clicked).</summary>
    internal void Watch(DateTime moment)
    {
        if (!IsLoaded)
        {
            _pendingWatch = moment;
            return;
        }
        var target = moment - TimeSpan.FromSeconds(2);
        if (RangeShown) SeekInRange(target, stayBehindLive: true);
        else SeekInRecording(target, stayBehindLive: true);
        ShowStatus($"Watching from {target:HH:mm:ss}.");
    }

    private void WatchPending()
    {
        if (_pendingWatch is not { } moment) return;
        _pendingWatch = null;
        Watch(moment);
    }
}
