using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;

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
    // Quick save: finds (by key) being saved as clips, and those saved (where to)
    private readonly HashSet<string> _quickSaving = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _quickSaved = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _clipsStop = new();
    private ActivityItem? _cardItem; // the find in the timeline's hover card (for its buttons)
    // While a clip is being marked: how to choose where it ends, above the Clip button
    private Popup? _clipTip;
    private TextBlock? _clipTipTitle;
    private bool _clipTipShown, _clipTipClosed; // (shown: counted in _openPopups; closed: Got it, for this clip)
    private DateTime? _clipStart;
    // ...and the timeline's handle is red (see SetDialLook)
    private DialLook _dialLook;
    private DropShadowEffect? _dialGlow;
    private DateTime? _pendingWatch;

    private bool ActivityShown => _filesOpen && ActivityTab.IsChecked == true;

    private void SetUpActivity()
    {
        ActivityListBox.ItemsSource = _activity;
        Marks.MarkRightClicked += ShowMarkMenu;
        Marks.PictureFor = PictureOfAsync;
        Marks.ButtonsFor = CardButtons;
        Marks.ShowPictures = _host.Settings.ViewerHoverPictures;
        TimelineSlider.PreviewMouseLeftButtonDown += TimelineSlider_PreviewMouseDown;
        Deactivated += (_, _) => ClipTipWindowDeactivated(); // (it floats above other windows: back when this one is)
        Activated += (_, _) => ShowClipTip();
        LocationChanged += (_, _) => MoveClipTip();
        SizeChanged += (_, _) => MoveClipTip();
        ClipButton.IsVisibleChanged += (_, _) =>
        {
            if (ClipButton.IsVisible) ShowClipTip();
            else HideClipTip();
        };
        Closed += (_, _) =>
        {
            HideClipTip();
            _picturesStop.Cancel();
            _clipsStop.Cancel(); // (a clip being saved is stopped, and nothing is left behind)
        };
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
            ? "Click one to watch it. Hover over one for its buttons: Quick save saves it as a clip, Adjust clip length adds time first. The list shows what's on the timeline: to see more, show a longer period (the button above the timeline)."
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
                ShowClipState(item);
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
        if (InButton(e.OriginalSource) || ActivityItemAt(e.OriginalSource) is not { } item) return; // (a button on the picture)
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

    private void QuickSaveActivity_Click(object sender, RoutedEventArgs e)
    {
        if (ActivityListBox.SelectedItem is ActivityItem item) QuickSave(item.Mark);
    }

    /// <summary>Quick save on a find's picture; once saved, it shows the clip in its folder.</summary>
    private void QuickSave_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ActivityItem item) return;
        if (item.Clip == ClipState.Saved && item.ClipPath is { } path) ShowInFolder(path);
        else QuickSave(item.Mark);
    }

    /// <summary>Adjust clip length on a find's picture: the Save a clip window.</summary>
    private void AdjustClip_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ActivityItem item) return;
        Marks.HideCard();
        ClipOf(item.Mark);
    }

    /// <summary>Quick save and Adjust clip length, under the text of the timeline's hover card.</summary>
    private FrameworkElement CardButtons(TimelineMark mark)
    {
        var item = new ActivityItem(mark);
        ShowClipState(item);
        _cardItem = item;
        return new ContentPresenter { Content = item, ContentTemplate = (DataTemplate)FindResource("ClipButtonsWithWords") };
    }

    /// <summary>Quick save's tooltip says exactly what it saves (or has saved).</summary>
    private void QuickSave_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ActivityItem item } button) return;
        if (item.Clip == ClipState.Saving)
        {
            button.ToolTip = "Saving the clip…";
            return;
        }
        if (item.Clip == ClipState.Saved && item.ClipPath is { } path)
        {
            button.ToolTip = $"Saved: {System.IO.Path.GetFileName(path)}. Click to show it in its folder.";
            return;
        }
        var (from, to, before, after) = SaveClipDialog.StartingClip(_host.Settings, item.Mark.Start, item.Mark.End, find: true);
        string extra = before == 0 && after == 0 ? "no extra time"
            : before == after ? $"{Amount(before)} before and after"
            : $"{Amount(before)} before and {Amount(after)} after";
        if (_host.Settings.ClipRememberExtra) extra += " (the extra time you chose to keep)";
        button.ToolTip = $"Quick save: saves this find as a clip right away, {from:HH:mm:ss}–{to:HH:mm:ss}, with {extra}.";

        static string Amount(int seconds) => SaveClipDialog.Amount(TimeSpan.FromSeconds(seconds));
    }

    /// <summary>
    /// Saves a find as a clip straight away, as the Save a clip window would start it (with the extra time kept, or
    /// 5 seconds before and after). The find's picture shows it's being saved, then that it is.
    /// </summary>
    private async void QuickSave(TimelineMark mark)
    {
        var key = ActivityItem.Make(mark);
        if (_quickSaving.Contains(key))
        {
            ShowStatus("That clip is being saved.");
            return;
        }
        if (_quickSaved.TryGetValue(key, out var done))
        {
            ShowStatus($"Saved already: {System.IO.Path.GetFileName(done)}. Adjust clip length saves another with other times.");
            return;
        }

        var (from, to, _, _) = SaveClipDialog.StartingClip(_host.Settings, mark.Start, mark.End, find: true);
        _quickSaving.Add(key);
        UpdateClipState(key);
        (string? Path, string? Error) result;
        try
        {
            // A find that has only just happened: the seconds after it are recorded first (a few seconds at most).
            var wait = to + LiveEdge - DateTime.Now;
            if (wait > TimeSpan.Zero && wait < TimeSpan.FromSeconds(30) && mark.File is { IsActive: true })
            {
                ShowStatus($"Saving a clip, {from:HH:mm:ss}–{to:HH:mm:ss}, once its last seconds are recorded…");
                await Task.Delay(wait, _clipsStop.Token);
            }
            ShowStatus($"Saving a clip, {from:HH:mm:ss}–{to:HH:mm:ss}…");
            result = await _host.SaveClipAsync(from, to, _clipsStop.Token);
        }
        catch (OperationCanceledException)
        {
            return; // (the viewer was closed)
        }
        catch (Exception ex)
        {
            result = (null, ex.Message);
        }
        _quickSaving.Remove(key);
        if (_clipsStop.IsCancellationRequested) return; // (the viewer was closed)

        if (result.Path is { } path)
        {
            _quickSaved[key] = path;
            ShowStatus("Clip saved: " + System.IO.Path.GetFileName(path));
        }
        else
        {
            ShowStatus("Couldn't save the clip. " + (result.Error ?? ""));
        }
        UpdateClipState(key);
    }

    /// <summary>The find's row shows whether its clip is being saved, or was.</summary>
    private void ShowClipState(ActivityItem item)
    {
        if (_quickSaving.Contains(item.Key)) item.SetClip(ClipState.Saving, null);
        else if (_quickSaved.TryGetValue(item.Key, out var path)) item.SetClip(ClipState.Saved, path);
        else item.SetClip(ClipState.None, null);
    }

    private void UpdateClipState(string key)
    {
        foreach (var item in _activity)
            if (item.Key == key) ShowClipState(item);
        if (_cardItem?.Key == key) ShowClipState(_cardItem);
    }

    private void ShowInFolder(string path)
    {
        if (!File.Exists(path))
        {
            ShowStatus("The clip isn't there any more: " + System.IO.Path.GetFileName(path));
            return;
        }
        Shell(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path } });
    }

    /// <summary>The mouse went down on a button (inside a row of the list), not on the row itself.</summary>
    private static bool InButton(object source)
    {
        for (var d = source as DependencyObject; d != null;
             d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is ButtonBase) return true;
            if (d is ListBoxItem) return false;
        }
        return false;
    }

    /// <summary>A mark on the timeline was right-clicked.</summary>
    private void ShowMarkMenu(TimelineMark mark)
    {
        var menu = new ContextMenu();
        var watch = new MenuItem { Header = "Watch", FontWeight = FontWeights.SemiBold };
        watch.Click += (_, _) => JumpTo(mark);
        var quick = new MenuItem { Header = "Quick save" };
        quick.Click += (_, _) => QuickSave(mark);
        var clip = new MenuItem { Header = "Adjust clip length…" };
        clip.Click += (_, _) => ClipOf(mark);
        menu.Items.Add(watch);
        menu.Items.Add(quick);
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

    /// <summary>First press: the clip starts here. Second press: it ends here, and the Save a clip window opens.</summary>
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
            ClipButton.Style = (Style)FindResource("EndClipButton");
            ClipLabel.Text = "End clip";
            UpdateClipLabel(ControlsRow.ActualWidth);
            ClipButton.ToolTip = "Press here (or C) where the clip should end. Esc cancels it.";
            ShowStatus($"The clip starts at {_clipStart:HH:mm:ss}. Move to where it should end and press End clip (or C). Esc cancels it.");
            UpdateClipSpan(Timeline());
            SetDialLook(DialLook.Blinking);
            _clipTipClosed = false;
            // Pressed while another program has the keyboard (the full-screen controls are on the picture overlay,
            // which isn't meant to take activation): come forward, so the note shows and Esc and C come here.
            if (!InUse) WindowActivation.BringToFront(this);
            ShowClipTip();
            return;
        }

        var end = CurrentPosition();
        CancelClip(quiet: true);
        var from = start < end ? start : end;
        var to = start < end ? end : start;
        if (to - from < TimeSpan.FromSeconds(1)) to = from + TimeSpan.FromSeconds(30);
        ShowClipDialog(from, to, find: null);
    }

    private void CancelClip(bool quiet = false)
    {
        if (_clipStart == null) return;
        _clipStart = null;
        HideClipTip();
        SetDialLook(DialLook.Normal);
        ClipButton.Style = (Style)FindResource("BarButton");
        ClipLabel.Text = "Clip";
        UpdateClipLabel(ControlsRow.ActualWidth);
        ClipButton.ToolTip = "Save part of the recordings as a clip: press here (or C) where it should start, then again where it should end";
        Marks.Span = null;
        if (!quiet) ShowStatus("No clip.");
    }

    /// <summary>
    /// While a clip is being marked: a note above the Clip button saying how to choose where it ends (unless it was
    /// turned off, or closed for this clip). It doesn't take the keyboard, and the full-screen controls stay up meanwhile.
    /// </summary>
    private void ShowClipTip()
    {
        if (_clipStart is not { } start || _clipTipClosed || _host.Settings.ViewerClipTipOff || !InUse || !ClipButton.IsVisible)
            return;
        _clipTip ??= MakeClipTip();
        _clipTipTitle!.Text = $"The clip starts at {start:HH:mm:ss}";
        if (!_clipTipShown)
        {
            _clipTipShown = true;
            _openPopups++;
        }
        _clipTip.IsOpen = true;
        MoveClipTip();
        // (again once End clip has its new size: it's wider than Clip)
        Dispatcher.BeginInvoke(MoveClipTip, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// This window is the one in use: it's active, or its picture overlay is. In full screen the controls are on the
    /// overlay, and clicking them makes it the active window (the note didn't show when Clip was clicked there).
    /// </summary>
    private bool InUse => IsActive || _overlayWindow is { IsActive: true };

    /// <summary>
    /// This window or its overlay lost activation: the note goes, unless it only moved from one to the other (looked
    /// at once both have had their say).
    /// </summary>
    private void ClipTipWindowDeactivated() =>
        Dispatcher.BeginInvoke(() => { if (!InUse) HideClipTip(); }, System.Windows.Threading.DispatcherPriority.Input);

    private void HideClipTip()
    {
        if (_clipTip != null) _clipTip.IsOpen = false;
        if (!_clipTipShown) return;
        _clipTipShown = false;
        _openPopups = Math.Max(0, _openPopups - 1);
        if (_fullscreen) ShowControlsForAWhile();
    }

    /// <summary>
    /// Above the timeline (so it doesn't hide what's being dragged along), in line with the Clip button; again after the
    /// window moves.
    /// </summary>
    private void MoveClipTip()
    {
        if (_clipTip is not { IsOpen: true } tip || tip.Child is not FrameworkElement box) return;
        double width = box.ActualWidth > 0 ? box.ActualWidth : box.Width;
        double centre;
        try
        {
            centre = ClipButton.TranslatePoint(new Point(ClipButton.ActualWidth / 2, 0), Marks).X;
        }
        catch (InvalidOperationException)
        {
            centre = Marks.ActualWidth / 2; // (not laid out together just now)
        }
        tip.HorizontalOffset = centre - width / 2 + 0.01;
        tip.HorizontalOffset -= 0.01; // (a change, so the popup works out its place again)
    }

    private Popup MakeClipTip()
    {
        _clipTipTitle = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var how = new TextBlock
        {
            Text = "Drag the round handle on the timeline to where the clip should end (or let it play to there), " +
                   "then click End clip.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
        };
        var note = new TextBlock
        {
            Text = "The clip shows on the timeline as you go. Esc cancels it.", TextWrapping = TextWrapping.Wrap,
            FontSize = 12, Margin = new Thickness(0, 4, 0, 0),
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var ok = new Button { Content = "Got it", Focusable = false, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) };
        ok.SetResourceReference(StyleProperty, "AccentButtonStyle");
        ok.Click += (_, _) =>
        {
            _clipTipClosed = true;
            HideClipTip();
        };
        var never = new Button { Content = "Don't show this again", Focusable = false };
        never.Click += (_, _) =>
        {
            _host.Settings.ViewerClipTipOff = true;
            _host.Settings.Save();
            HideClipTip();
            ShowStatus("The note won't show again. The Clip button's tooltip says how it works.");
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0),
            Children = { never, ok },
        };
        var box = new Border
        {
            Width = 320, Padding = new Thickness(14, 12, 14, 12),
            Child = new StackPanel { Children = { _clipTipTitle, how, note, buttons } },
        };
        box.SetResourceReference(Border.BackgroundProperty, "ToolTipBackground");
        box.SetResourceReference(Border.BorderBrushProperty, "ToolTipBorderBrush");
        box.SetResourceReference(Border.BorderThicknessProperty, "ToolTipBorderThemeThickness");
        box.SetResourceReference(Border.CornerRadiusProperty, "OverlayCornerRadius");
        box.SetResourceReference(TextElement.ForegroundProperty, "ToolTipForeground");
        box.SetResourceReference(TextElement.FontFamilyProperty, "ContentControlThemeFontFamily");
        box.SetResourceReference(TextElement.FontSizeProperty, "ControlContentThemeFontSize");
        AutomationProperties.SetName(box, "How to mark a clip");
        return new Popup
        {
            Child = box, PlacementTarget = Marks, Placement = PlacementMode.Top, VerticalOffset = -10,
            AllowsTransparency = true, StaysOpen = true, PopupAnimation = PopupAnimation.Fade,
        };
    }

    private enum DialLook { Normal, Blinking, Held }

    /// <summary>
    /// While a clip is being marked, the timeline's round handle is red: glowing on and off until it's grabbed (so
    /// it's clear what to drag), then steady. Normal again once the clip is ended or cancelled.
    /// </summary>
    private void SetDialLook(DialLook look)
    {
        _dialLook = look;
        TimelineSlider.ApplyTemplate();
        if (TimelineSlider.Template?.FindName("PART_Track", TimelineSlider) is not Track { Thumb: { } thumb }) return;
        if (look == DialLook.Normal)
        {
            _dialGlow?.BeginAnimation(DropShadowEffect.OpacityProperty, null);
            thumb.ClearValue(Control.BackgroundProperty);
            thumb.ClearValue(Control.BorderBrushProperty);
            thumb.ClearValue(EffectProperty);
            return;
        }
        var red = (SolidColorBrush)FindResource("RecRedBrush");
        thumb.Background = red; // (the dot in the middle)
        thumb.BorderBrush = red; // (the ring's edge)
        _dialGlow ??= new DropShadowEffect { Color = red.Color, ShadowDepth = 0, BlurRadius = 18 };
        thumb.Effect = _dialGlow;
        if (look == DialLook.Blinking)
        {
            var pulse = new DoubleAnimation(0.1, 1, TimeSpan.FromSeconds(0.6))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(pulse, 30); // (light on the video overlay)
            _dialGlow.BeginAnimation(DropShadowEffect.OpacityProperty, pulse);
        }
        else
        {
            _dialGlow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
            _dialGlow.Opacity = 0.6;
        }
    }

    /// <summary>The timeline was pressed (its handle grabbed, or clicked along) while a clip is being marked.</summary>
    private void TimelineSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_clipStart != null && _dialLook == DialLook.Blinking) SetDialLook(DialLook.Held);
    }

    /// <summary>In a narrow window only the icon shows, except "End clip" (it's how you finish one).</summary>
    private void UpdateClipLabel(double width)
    {
        bool label = width >= 1180 || _clipStart != null;
        ClipLabel.Visibility = label ? Visibility.Visible : Visibility.Collapsed;
        ClipIcon.Margin = new Thickness(0, 0, label ? 8 : 0, 0);
    }

    /// <summary>A find saved as a clip (the window adds a little before and after).</summary>
    private void ClipOf(TimelineMark mark) => ShowClipDialog(mark.Start, mark.End, mark);

    /// <summary>
    /// The Save a clip window, for <paramref name="from"/>..<paramref name="to"/> (what was found, or what was marked)
    /// with the recording around it. The viewer is silent meanwhile, so only the clip is heard.
    /// </summary>
    private void ShowClipDialog(DateTime from, DateTime to, TimelineMark? find)
    {
        var dialog = new SaveClipDialog(_host, from, to, find, ClipFiles, ClipFinds,
            (int)Math.Round(VolumeSlider.Value), MuteToggle.IsChecked == true) { Owner = this };
        if (!dialog.HasRecording)
        {
            ShowStatus("Nothing was recorded then.");
            return;
        }
        _openPopups++;
        _clipWindowOpen = true;
        ApplyAudio();
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            _openPopups--;
            _clipWindowOpen = false;
            ApplyAudio();
        }
        if (dialog.SavedPath is { } path) ShowStatus("Clip saved: " + System.IO.Path.GetFileName(path));
    }

    /// <summary>The recordings between two times, for the Save a clip window, with how far each can be played.</summary>
    private List<ClipFile> ClipFiles(DateTime from, DateTime to)
    {
        var list = new List<ClipFile>();
        var written = DateTime.Now - LiveEdge; // (the newest seconds of the file being recorded aren't on disk yet)
        foreach (var f in FilesFrom(from))
        {
            if (f.Start >= to) continue;
            var end = f.File.IsActive && f.End > written ? written : f.End;
            if (end > f.Start) list.Add(new ClipFile(f.File, f.Start, end));
        }
        return list;
    }

    /// <summary>What was found in those recordings (as the viewer's filter shows it), for the Save a clip window.</summary>
    private List<(DetectionCategory Category, DateTime Start, DateTime End)> ClipFinds(IReadOnlyList<ClipFile> files)
    {
        var list = new List<(DetectionCategory, DateTime, DateTime)>();
        foreach (var f in files)
        {
            if (_host.Detections.EventsFor(f.File.Path) is not { } events) continue;
            foreach (var e in events)
            {
                if (_host.Shows(e.Category) && ViewerShows(e.Category))
                    list.Add((e.Category, f.Start + TimeSpan.FromSeconds(e.Start), f.Start + TimeSpan.FromSeconds(e.End)));
            }
        }
        return list;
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
