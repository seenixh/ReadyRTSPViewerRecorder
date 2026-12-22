using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RtspRecorder.Services;

namespace RtspRecorder;

// The Settings page (all the options, in cards, like Ready Radio's): the list of its cards beside them when there's room,
// "Find a setting", the grab bar that widens the panel it's in, and the window of its own it can be moved into.
public partial class MainWindow
{
    /// <summary>The list beside the cards, and the room the cards need beside it: narrower, the list makes way.</summary>
    private const double SettingsIndexWidth = 220, SettingsCardsRoom = 420;

    /// <summary>How far into the page a card's title has to be scrolled to count as the one showing.</summary>
    private const double SettingsShowingFrom = 24;

    /// <summary>The video keeps at least this much room when the panel is widened (with its buttons below it).</summary>
    private const double VideoMinWidth = 520;

    private readonly List<SettingsEntry> _settingsSections = new();
    private SettingsEntry? _settingsGoal;
    private double _settingsGoalOffset;
    private bool _settingsSyncing;
    private bool _settingsWide, _settingsFitted;
    private bool _settingsResultsOpen;  // narrow: the settings found are shown in place of the cards
    private (AdornerLayer Layer, Adorner Adorner)? _settingsFlash;
    private Style? _cardTitleStyle, _partTitleStyle, _hintStyle, _updatesHintStyle, _iconStyle;
    private SettingsWindow? _settingsWindow;

    /// <summary>A line in the list: a card, a part of one, or a setting the search found.</summary>
    public sealed class SettingsEntry
    {
        public SettingsEntry(string title, FrameworkElement target, FrameworkElement? flash = null)
        {
            Title = title;
            Target = target;
            FlashTarget = flash ?? target;
        }

        public string Title { get; }
        public string? Hint { get; init; }
        public string? Tip { get; init; }

        /// <summary>A part of a card, listed under it.</summary>
        public bool IsPart { get; init; }

        /// <summary>A setting the search found: going to it lights it up for a moment.</summary>
        public bool IsResult { get; init; }

        /// <summary>What the page scrolls to, and what lights up.</summary>
        public FrameworkElement Target { get; }
        public FrameworkElement FlashTarget { get; }
    }

    private void SetUpSettingsPage()
    {
        _cardTitleStyle = (Style)Resources["CardTitle"];
        _partTitleStyle = (Style)Resources["PartTitle"];
        _hintStyle = (Style)Resources["Hint"];
        _updatesHintStyle = UpdatesCardView.Resources["Hint"] as Style; // the Updates card has its own
        _iconStyle = (Style)Resources["Icon"];
        ApplySidePanelWidth();
    }

    /// <summary>The window a message or dialog from the Settings page belongs to: the one it's in.</summary>
    private Window DialogOwner => _settingsWindow is { IsVisible: true, IsActive: true } window ? window : this;

    // ------------------------------------------------------------------ the grab bar

    private void ApplySidePanelWidth() => SidePanelColumn.Width = new GridLength(_settings.SidePanelWidth);

    /// <summary>
    /// The panel can be widened until the video has <see cref="VideoMinWidth"/> left. (From the window's size, not the
    /// main area's: a panel wider than the window would make that wider too.) A narrower window narrows the panel for
    /// now; the width chosen comes back when there's room again.
    /// </summary>
    private void WindowContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SidePanelColumn.MaxWidth = Math.Max(SidePanelColumn.MinWidth, WindowContent.ActualWidth - PanelSplitter.Width - VideoMinWidth);
        FitConnectionBar(e.NewSize.Width);
    }

    private void PanelSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _settings.SidePanelWidth = Math.Round(SidePanelColumn.ActualWidth);
        _settings.Save();
    }

    private void PanelSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _settings.SidePanelWidth = AppSettings.DefaultSidePanelWidth;
        ApplySidePanelWidth();
        _settings.Save();
        e.Handled = true;
    }

    // ------------------------------------------------------------------ the page's own window

    private void PopOutSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow == null) PopOutSettings(activate: true);
        else PutSettingsBack(closeWindow: true);
    }

    private void ShowSettingsWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow != null) WindowActivation.BringToFront(_settingsWindow);
    }

    private void PutSettingsBack_Click(object sender, RoutedEventArgs e) => PutSettingsBack(closeWindow: true);

    /// <summary>The viewer's Settings button: the page in its own window, in front (moved there if it's in the panel).</summary>
    private void OpenSettingsWindow()
    {
        AppLog.Write(_settingsWindow == null ? "Settings opened in their own window from the viewer." : "Settings window brought forward from the viewer.");
        if (_settingsWindow != null) WindowActivation.BringToFront(_settingsWindow);
        else PopOutSettings(activate: true);
    }

    /// <summary>Moves the Settings page into a window of its own (remembered, so it opens there again).</summary>
    private void PopOutSettings(bool activate)
    {
        if (_settingsWindow != null)
        {
            if (activate) WindowActivation.BringToFront(_settingsWindow);
            return;
        }
        CloseSettingsResults();
        var window = new SettingsWindow(this) { ShowActivated = activate };
        PlaceSettingsWindow(window);
        SettingsTabHost.Children.Remove(SettingsPage);
        window.Hold(SettingsPage);
        SettingsAwayPanel.Visibility = Visibility.Visible;
        PopOutIcon.Text = "";
        PopOutButton.ToolTip = "Put the settings back in the main window";
        AutomationProperties.SetName(PopOutButton, "Put the settings back in the main window");
        _settingsWindow = window;
        window.Show();
        if (activate) WindowActivation.BringToFront(window);
        if (!_settings.SettingsInOwnWindow)
        {
            _settings.SettingsInOwnWindow = true;
            _settings.Save();
        }
    }

    /// <summary>Moves the Settings page back into the panel; <paramref name="closeWindow"/> unless it's closing already.</summary>
    private void PutSettingsBack(bool closeWindow, bool forget = true)
    {
        if (_settingsWindow is not { } window) return;
        SaveSettingsWindowPlace(window);
        _settingsWindow = null;
        CloseSettingsResults();
        window.Release();
        SettingsTabHost.Children.Insert(0, SettingsPage);
        SettingsAwayPanel.Visibility = Visibility.Collapsed;
        PopOutIcon.Text = "";
        PopOutButton.ToolTip = "Open the settings in a window of their own";
        AutomationProperties.SetName(PopOutButton, "Open the settings in their own window");
        if (forget) _settings.SettingsInOwnWindow = false;
        _settings.Save();
        if (closeWindow)
        {
            window.ClosedByApp = true;
            window.Close();
        }
    }

    /// <summary>The window's own close button: the page goes back into the panel.</summary>
    internal void SettingsWindowClosing() => PutSettingsBack(closeWindow: false);

    /// <summary>The app is closing: the window goes too, and opens again next time.</summary>
    private void CloseSettingsWindowForExit()
    {
        if (_settingsWindow is not { } window) return;
        SaveSettingsWindowPlace(window);
        _settings.Save();
        window.ClosedByApp = true;
        window.Close();
    }

    /// <summary>After the main window shows: the Settings page goes back into its own window if it was in one.</summary>
    private void RestoreSettingsWindow()
    {
        if (_settings.SettingsInOwnWindow && _settingsWindow == null && !_hiddenToTray && IsVisible)
            PopOutSettings(activate: false);
    }

    private void PlaceSettingsWindow(Window window)
    {
        var work = SystemParameters.WorkArea;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        if (_settings.SettingsWindowPlace is { } place && place.Width >= window.MinWidth && place.Height >= window.MinHeight
            && OnScreen(new Rect(place.Left, place.Top, place.Width, place.Height)))
        {
            window.Left = place.Left;
            window.Top = place.Top;
            window.Width = place.Width;
            window.Height = place.Height;
            if (place.Maximized) window.WindowState = WindowState.Maximized;
            return;
        }
        // The first time: beside the main window's middle, as big as fits
        window.Width = Math.Min(window.Width, work.Width - 40);
        window.Height = Math.Min(window.Height, work.Height - 40);
        var main = WindowState == WindowState.Normal && IsVisible ? new Rect(Left, Top, ActualWidth, ActualHeight) : work;
        window.Left = Math.Clamp(main.Left + (main.Width - window.Width) / 2, work.Left, Math.Max(work.Left, work.Right - window.Width));
        window.Top = Math.Clamp(main.Top + (main.Height - window.Height) / 2, work.Top, Math.Max(work.Top, work.Bottom - window.Height));
    }

    /// <summary>Enough of it is on one of the screens to grab its title bar.</summary>
    private static bool OnScreen(Rect place)
    {
        var screens = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var titleBar = new Rect(place.Left, place.Top, place.Width, 32);
        titleBar.Intersect(screens);
        return !titleBar.IsEmpty && titleBar.Width >= 120;
    }

    private void SaveSettingsWindowPlace(Window window)
    {
        if (!window.IsLoaded) return;
        var bounds = window.WindowState == WindowState.Normal
            ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight)
            : window.RestoreBounds;
        if (bounds.IsEmpty || !double.IsFinite(bounds.Left)) return;
        _settings.SettingsWindowPlace = new WindowPlace
        {
            Left = Math.Round(bounds.Left), Top = Math.Round(bounds.Top),
            Width = Math.Round(bounds.Width), Height = Math.Round(bounds.Height),
            Maximized = window.WindowState == WindowState.Maximized,
        };
    }

    /// <summary>Shows a card (or part of one) of the Settings page, wherever the page is.</summary>
    internal void ShowSettingsCard(FrameworkElement target)
    {
        if (_settingsWindow != null)
        {
            if (!_hiddenToTray)
            {
                _settingsWindow.Show();
                WindowActivation.BringToFront(_settingsWindow);
            }
        }
        else
        {
            Tabs.SelectedItem = SettingsTab;
        }
        if (SettingsSearching) SettingsSearchBox.Clear();
        Dispatcher.InvokeAsync(() =>
        {
            SettingsScroller.UpdateLayout();
            bool card = target is Border || target == UpdatesCardView;
            SettingsScroller.ScrollToVerticalOffset(Math.Max(0, TopOfSetting(target) - (card ? 0 : 12)));
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Ctrl+F, in either window, goes to "Find a setting" (opening the Settings tab, or its own window, first).</summary>
    internal bool HandleSettingsKey(KeyEventArgs e)
    {
        if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return false;
        if (_settingsWindow != null)
        {
            if (!_settingsWindow.IsActive)
            {
                _settingsWindow.Show();
                WindowActivation.BringToFront(_settingsWindow);
            }
        }
        else
        {
            Tabs.SelectedItem = SettingsTab;
        }
        Dispatcher.InvokeAsync(() =>
        {
            SettingsSearchBox.Focus();
            SettingsSearchBox.SelectAll();
        }, DispatcherPriority.Loaded);
        return true;
    }

    // ------------------------------------------------------------------ the list of cards

    private void SettingsPage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!SettingsPage.IsVisible) return;
        if (_settingsSections.Count == 0) BuildSettingsSections();
        if (!SettingsSearching) ShowSettingsSections();
        FitSettingsPage();
        Dispatcher.InvokeAsync(SyncSettingsIndex, DispatcherPriority.Loaded);
    }

    private void SettingsPage_SizeChanged(object sender, SizeChangedEventArgs e) => FitSettingsPage();

    private void BuildSettingsSections()
    {
        _settingsSections.Clear();
        foreach (var card in SettingsCards.Children.OfType<FrameworkElement>())
        {
            if (card == UpdatesCardView)
            {
                _settingsSections.Add(new SettingsEntry("Updates", card));
                continue;
            }
            foreach (var title in LogicalDescendants(card).OfType<TextBlock>())
            {
                if (title.Style == _cardTitleStyle) _settingsSections.Add(new SettingsEntry(title.Text, card));
                else if (title.Style == _partTitleStyle) _settingsSections.Add(new SettingsEntry(title.Text, title) { IsPart = true });
            }
        }
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in LogicalDescendants(child)) yield return deeper;
        }
    }

    private void ShowSettingsSections()
    {
        _settingsSyncing = true;
        SettingsIndex.ItemsSource = _settingsSections;
        _settingsSyncing = false;
        AutomationProperties.SetName(SettingsIndex, "Settings sections");
        SettingsNoResults.Visibility = Visibility.Collapsed;
        SyncSettingsIndex();
    }

    private bool SettingsSearching => SettingsSearchBox.Text.Trim().Length > 0;

    /// <summary>How far down the cards an element is.</summary>
    private double TopOfSetting(FrameworkElement element)
    {
        try
        {
            return element.TranslatePoint(new Point(0, 0), SettingsCards).Y;
        }
        catch (InvalidOperationException)
        {
            return 0; // not on the page (yet)
        }
    }

    private void SettingsScroller_ScrollChanged(object sender, ScrollChangedEventArgs e) => SyncSettingsIndex();

    /// <summary>Chooses the card showing at the top of the page in the list (the last one, at the very end).</summary>
    private void SyncSettingsIndex()
    {
        if (SettingsSearching || _settingsSections.Count == 0 || !SettingsPage.IsVisible || !_settingsWide) return;
        double offset = SettingsScroller.VerticalOffset;
        SettingsEntry current;
        if (_settingsGoal != null && Math.Abs(offset - _settingsGoalOffset) < 1) current = _settingsGoal;
        else
        {
            _settingsGoal = null;
            if (SettingsScroller.ScrollableHeight > 0 && offset >= SettingsScroller.ScrollableHeight - 1) current = _settingsSections[^1];
            else
            {
                current = _settingsSections[0];
                foreach (var entry in _settingsSections)
                {
                    if (TopOfSetting(entry.Target) > offset + SettingsShowingFrom) break;
                    current = entry;
                }
            }
        }
        if (SettingsIndex.SelectedItem == current) return;
        _settingsSyncing = true;
        SettingsIndex.SelectedItem = current;
        SettingsIndex.ScrollIntoView(current);
        _settingsSyncing = false;
    }

    /// <summary>
    /// Wide (its own window, or a widened panel): the list of cards beside them, with the search above it. Narrow: the
    /// search above the cards, and what it finds in their place until one is chosen.
    /// </summary>
    private void FitSettingsPage()
    {
        bool wide = SettingsPage.ActualWidth >= SettingsIndexWidth + SettingsCardsRoom;
        if (_settingsFitted && wide == _settingsWide) return;
        _settingsFitted = true;
        _settingsWide = wide;
        SettingsIndexColumn.Width = new GridLength(wide ? SettingsIndexWidth : 0);
        Grid.SetColumnSpan(SettingsTopBar, wide ? 1 : 2);
        SettingsTopBar.Margin = new Thickness(0, 0, wide ? 16 : 0, 10);
        Grid.SetRow(SettingsScroller, wide ? 0 : 1);
        Grid.SetRowSpan(SettingsScroller, wide ? 2 : 1);
        Grid.SetColumn(SettingsIndexPanel, wide ? 0 : 1);
        SettingsIndexPanel.Margin = new Thickness(0, 0, wide ? 16 : 0, 0);
        _settingsResultsOpen = false;
        UpdateSettingsListShown();
        if (wide && !SettingsSearching) Dispatcher.InvokeAsync(SyncSettingsIndex, DispatcherPriority.Loaded);
    }

    private void UpdateSettingsListShown()
    {
        bool list = _settingsWide || (_settingsResultsOpen && SettingsSearching);
        SettingsIndexPanel.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroller.Visibility = list && !_settingsWide ? Visibility.Hidden : Visibility.Visible;
    }

    private void CloseSettingsResults()
    {
        if (!_settingsResultsOpen) return;
        _settingsResultsOpen = false;
        UpdateSettingsListShown();
    }

    /// <summary>Scrolls the page to a card, a part or a setting found; a setting found lights up for a moment.</summary>
    private void GoToSetting(SettingsEntry entry)
    {
        if (entry.IsResult) CloseSettingsResults();
        SettingsScroller.UpdateLayout();
        bool card = entry.Target is Border || entry.Target == UpdatesCardView;
        bool part = entry.Target.Style == _partTitleStyle;
        // A card or part goes to the top; a setting a little way down, with what's above it in view
        double offset = Math.Max(0, TopOfSetting(entry.Target) - (card ? 0 : part ? 12 : 96));
        _settingsGoal = entry.IsResult ? null : entry;
        _settingsGoalOffset = Math.Min(offset, SettingsScroller.ScrollableHeight);
        SettingsScroller.ScrollToVerticalOffset(offset);
        if (entry.IsResult) FlashSetting(entry.FlashTarget);
    }

    private void SettingsIndexItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: SettingsEntry entry }) GoToSetting(entry);
    }

    /// <summary>Beside the cards, the arrow keys go through the list and the page follows; a click goes there when the button comes up.</summary>
    private void SettingsIndex_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsSyncing || !_settingsWide || Mouse.LeftButton == MouseButtonState.Pressed) return;
        if (SettingsIndex.SelectedItem is SettingsEntry entry) GoToSetting(entry);
    }

    private void SettingsIndex_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Up && SettingsIndex.SelectedIndex <= 0 && SettingsSearching)
        {
            SettingsSearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SettingsSearching)
        {
            SettingsSearchBox.Clear();
            SettingsSearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space && SettingsIndex.SelectedItem is SettingsEntry entry)
        {
            GoToSetting(entry);
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------ search

    private void ClearSettingsSearch_Click(object sender, RoutedEventArgs e)
    {
        SettingsSearchBox.Clear();
        SettingsSearchBox.Focus();
    }

    /// <summary>
    /// The box's own clear button shows while it has the cursor; this one stands in for it otherwise (so there's
    /// one, not two on top of each other).
    /// </summary>
    private void UpdateClearSearchButton() =>
        ClearSettingsSearchButton.Visibility = SettingsSearchBox.Text.Length > 0 && !SettingsSearchBox.IsKeyboardFocused
            ? Visibility.Visible : Visibility.Collapsed;

    private void SettingsSearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateClearSearchButton();

    private void SettingsSearchBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UpdateClearSearchButton();
        if (!SettingsSearching || _settingsWide || _settingsResultsOpen) return;
        _settingsResultsOpen = true;
        UpdateSettingsListShown();
    }

    private void SettingsSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when SettingsSearchBox.Text.Length > 0:
                SettingsSearchBox.Clear();
                e.Handled = true;
                break;
            case Key.Enter when SettingsSearching && SettingsIndex.Items.Count > 0:
                GoToSetting((SettingsEntry)(SettingsIndex.SelectedItem ?? SettingsIndex.Items[0]));
                e.Handled = true;
                break;
            case Key.Down when SettingsIndex.Items.Count > 0 && SettingsIndexPanel.IsVisible:
                // Into the list: the first setting found, or the card showing
                if (SettingsSearching || SettingsIndex.SelectedIndex < 0)
                {
                    _settingsSyncing = !_settingsWide;
                    SettingsIndex.SelectedIndex = 0;
                    _settingsSyncing = false;
                }
                SettingsIndex.UpdateLayout();
                (SettingsIndex.ItemContainerGenerator.ContainerFromIndex(SettingsIndex.SelectedIndex) as ListBoxItem)?.Focus();
                e.Handled = true;
                break;
        }
    }

    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool typed = SettingsSearchBox.Text.Length > 0;
        SettingsSearchHint.Visibility = typed ? Visibility.Collapsed : Visibility.Visible;
        UpdateClearSearchButton();
        if (!SettingsSearching)
        {
            _settingsResultsOpen = false;
            UpdateSettingsListShown();
            ShowSettingsSections();
            return;
        }
        var found = FindSettings(SettingsSearchBox.Text);
        _settingsSyncing = true;
        SettingsIndex.ItemsSource = found;
        SettingsIndex.SelectedItem = null;
        _settingsSyncing = false;
        AutomationProperties.SetName(SettingsIndex, "Settings found");
        SettingsNoResults.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _settingsResultsOpen = true;
        UpdateSettingsListShown();
    }

    private enum FindKind { Title, Setting, Text }

    /// <summary>
    /// Something on the page the search can find: a card or part title, a setting (a check box, a button, or a label
    /// with the box or list after it, and that list's choices), or a line of text (a description, or a status).
    /// </summary>
    private sealed class Findable
    {
        public required FindKind Kind { get; init; }
        public required string Label { get; init; }
        public string? Path { get; init; }
        public required FrameworkElement Target { get; init; }
        public FrameworkElement? Flash { get; init; }
        public List<string> More { get; } = new();

        /// <summary>Text that isn't about a setting: its label only names its part of the page, like the path.</summary>
        public bool LabelIsPlace { get; init; }
    }

    /// <summary>Where the walk through a card is: its card and part, the setting a description below would be about, and the label a box belongs to.</summary>
    private sealed class FindWalk
    {
        public required FrameworkElement Card { get; init; }
        public string Section = "";
        public string? Part;
        public Findable? Last;
        public Findable? Field;
        public readonly List<Findable> Found = new();
        public string Path => Part == null ? Section : $"{Section} › {Part}";
    }

    /// <summary>Everything on the page the search can find, in order. Read afresh each time, since choices and statuses change.</summary>
    private List<Findable> SettingsFindables()
    {
        var all = new List<Findable>();
        foreach (var card in SettingsCards.Children.OfType<FrameworkElement>())
        {
            // (Not IsVisible: the cards are hidden while what's found shows in their place)
            if (card.Visibility != Visibility.Visible) continue;
            var walk = new FindWalk { Card = card };
            if (card is UpdatesCard updates)
            {
                walk.Section = "Updates";
                walk.Found.Add(new Findable { Kind = FindKind.Title, Label = "Updates", Target = card });
                Collect(updates.Content, walk);
            }
            else if (card is Border border)
            {
                Collect(border.Child, walk);
            }
            all.AddRange(walk.Found);
        }
        return all;
    }

    private void Collect(object? node, FindWalk w)
    {
        switch (node)
        {
            case UIElement { Visibility: Visibility.Collapsed }:
                return;
            case TextBlock t when t.Style == _cardTitleStyle:
                w.Section = t.Text;
                w.Part = null;
                w.Last = w.Field = null;
                w.Found.Add(new Findable { Kind = FindKind.Title, Label = t.Text, Target = w.Card, Flash = t });
                return;
            case TextBlock t when t.Style == _partTitleStyle:
                w.Part = t.Text;
                w.Last = w.Field = null;
                w.Found.Add(new Findable { Kind = FindKind.Title, Label = t.Text, Path = w.Section, Target = t });
                return;
            case TextBlock t when t.Style == _iconStyle:
                return;
            case TextBlock t when t.Style == _hintStyle || t.Style == _updatesHintStyle && t.Style != null
                                  || t.Style == null && TextOfBlock(t).Length > 60:
                // A description says more about the setting above it; otherwise it stands for its part of the page
                var owner = w.Last;
                foreach (var line in LinesOf(t))
                {
                    w.Found.Add(new Findable
                    {
                        Kind = FindKind.Text, Label = owner?.Label ?? w.Part ?? w.Section, Path = w.Path,
                        Target = owner?.Target ?? t, More = { line }, LabelIsPlace = owner == null,
                    });
                }
                return;
            case TextBlock t:
                // A label ("Save recordings to", "Topic", "Font"): the setting after it. Lower case ("days", "GB"): its unit.
                string text = TextOfBlock(t);
                if (text.Length == 0 || text == w.Section) return;
                if (char.IsLower(text[0]))
                {
                    (w.Field ?? w.Last)?.More.Add(text);
                    return;
                }
                var label = new Findable { Kind = FindKind.Setting, Label = text, Path = w.Path, Target = t };
                Add(w, label, t);
                w.Field = label;
                return;
            case CheckBox c:
                Add(w, new Findable { Kind = FindKind.Setting, Label = TextOf(c.Content), Path = w.Path, Target = c }, c);
                return;
            case Button b:
                // (A description after a button is about its card or part, not the button: it's found as itself.
                // A color button shows the color, "#000000": its label above names it.)
                string caption = TextOf(b.Content);
                if (!caption.StartsWith('#'))
                    Add(w, new Findable { Kind = FindKind.Setting, Label = caption, Path = w.Path, Target = b }, b);
                w.Last = null;
                return;
            case ComboBox combo:
                if ((w.Field ?? w.Last) is { } about)
                {
                    about.More.AddRange(ChoicesOf(combo));
                    AddWords(about, combo);
                }
                return;
            case Control box when box is TextBox or PasswordBox or Slider:
                if ((w.Field ?? w.Last) is { } named) AddWords(named, box);
                return;
            case UserControl u:
                Collect(u.Content, w);
                return;
            case Panel p:
                foreach (var child in p.Children) Collect(child, w);
                return;
            case Decorator d:
                Collect(d.Child, w);
                return;
        }
    }

    private static void Add(FindWalk w, Findable found, FrameworkElement? words)
    {
        if (found.Label.Length == 0) return;
        if (words != null) AddWords(found, words);
        w.Found.Add(found);
        w.Last = found;
    }

    /// <summary>A control's tooltip and spoken name, which can say more than its label.</summary>
    private static void AddWords(Findable found, FrameworkElement element)
    {
        if (element.ToolTip is string tip) found.More.Add(tip);
        else if (element.ToolTip is TextBlock tipBlock) found.More.Add(tipBlock.Text);
        var name = AutomationProperties.GetName(element);
        if (!string.IsNullOrEmpty(name)) found.More.Add(name);
        var help = AutomationProperties.GetHelpText(element);
        if (!string.IsNullOrEmpty(help)) found.More.Add(help);
    }

    /// <summary>A check box's or button's words, without its icon.</summary>
    private string TextOf(object? content) => content switch
    {
        string s => s,
        TextBlock t => TextOfBlock(t),
        Panel p => string.Join(" ", p.Children.OfType<TextBlock>().Where(t => t.Style != _iconStyle).Select(TextOfBlock)).Trim(),
        _ => "",
    };

    private static string TextOfBlock(TextBlock t) => string.Join(" ", LinesOf(t));

    /// <summary>A list's choices as it shows them.</summary>
    private static IEnumerable<string> ChoicesOf(ComboBox combo)
    {
        foreach (var item in combo.Items)
        {
            string? text = item switch
            {
                string s => s,
                ComboBoxItem { Content: string s } => s,
                _ => item?.ToString(),
            };
            if (!string.IsNullOrEmpty(text)) yield return text;
        }
    }

    /// <summary>A text block's lines, with its runs put together.</summary>
    private static IEnumerable<string> LinesOf(TextBlock t)
    {
        var text = new StringBuilder();
        if (t.Inlines.Count == 0) text.Append(t.Text);
        foreach (var inline in t.Inlines)
        {
            if (inline is LineBreak) text.Append('\n');
            else if (inline is Run run) text.Append(run.Text);
            else text.Append(new TextRange(inline.ContentStart, inline.ContentEnd).Text);
        }
        return text.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
    }

    /// <summary>
    /// The settings that have every word typed, the best first: card and part titles, then settings named by the
    /// words as typed, then by the words in any order, then by the words and their card, then by their choices or
    /// tooltips, then by their descriptions. The card's name alone doesn't find a setting: the card is found.
    /// </summary>
    private List<SettingsEntry> FindSettings(string query)
    {
        var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string phrase = string.Join(' ', words);
        var ranked = new List<(int Rank, int Order, SettingsEntry Entry)>();
        var places = new HashSet<FrameworkElement>();
        int order = 0;
        foreach (var f in SettingsFindables())
        {
            order++;
            string label = f.LabelIsPlace ? "" : f.Label.ToLowerInvariant(), path = (f.Path ?? "").ToLowerInvariant();
            bool inLabel = words.All(label.Contains);
            int rank;
            string? said = null;
            switch (f.Kind)
            {
                case FindKind.Title when inLabel:
                    rank = 0;
                    break;
                case FindKind.Setting when label.Contains(phrase):
                    rank = 1;
                    break;
                case FindKind.Setting when inLabel:
                    rank = 2;
                    break;
                case FindKind.Setting when words.All(w => label.Contains(w) || path.Contains(w)) && words.Any(label.Contains):
                    rank = 3;
                    break;
                case FindKind.Setting or FindKind.Text:
                    // Every word somewhere in it, one at least in its own words; the first that's not in its name or
                    // card is said
                    string more = string.Join(' ', f.More).ToLowerInvariant();
                    if (!words.All(w => label.Contains(w) || path.Contains(w) || more.Contains(w))) continue;
                    if (!words.Any(w => label.Contains(w) || more.Contains(w))) continue;
                    var word = words.FirstOrDefault(w => !label.Contains(w) && !path.Contains(w));
                    if (word != null) said = f.More.FirstOrDefault(m => m.Contains(word, StringComparison.OrdinalIgnoreCase));
                    rank = f.Kind == FindKind.Setting ? 4 : 5;
                    break;
                default:
                    continue;
            }
            var entry = new SettingsEntry(f.Label, f.Target, f.Flash)
            {
                IsResult = true,
                Hint = f.Kind == FindKind.Title
                    ? f.Path
                    : said == null ? f.Path
                    : f.Kind == FindKind.Setting && said.Length <= 40 ? $"{f.Path} · {said}"
                    : $"{f.Path} · {SettingsSnippet(said, words)}",
                Tip = f.Label,
            };
            ranked.Add((rank, order, entry));
        }
        // One line for each place on the page, the best reason it was found
        var results = new List<SettingsEntry>();
        foreach (var (_, _, entry) in ranked.OrderBy(r => r.Rank).ThenBy(r => r.Order))
            if (places.Add(entry.FlashTarget) && results.Count < 60) results.Add(entry);
        return results;
    }

    /// <summary>A few words of a long text around the first word looked for.</summary>
    private static string SettingsSnippet(string text, string[] words)
    {
        int at = words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        int start = at <= 30 ? 0 : text.LastIndexOf(' ', at - 24) + 1;
        while (start > 0 && start < at && !char.IsLetterOrDigit(text[start])) start++; // from a word, not "+,"
        string part = text[start..];
        if (part.Length > 110)
        {
            int cut = part.LastIndexOf(' ', 110);
            part = part[..(cut > 40 ? cut : 110)] + "…";
        }
        return (start > 0 ? "…" : "") + part;
    }

    // ------------------------------------------------------------------ lighting up what the search went to

    private void FlashSetting(FrameworkElement element)
    {
        if (_settingsFlash is { } old) old.Layer.Remove(old.Adorner);
        _settingsFlash = null;
        var layer = AdornerLayer.GetAdornerLayer(element);
        if (layer == null) return;
        var accent = TryFindResource("AccentFillColorDefaultBrush") is SolidColorBrush brush ? brush.Color : Colors.DodgerBlue;
        var adorner = new FlashAdorner(element, accent) { Opacity = 0 };
        layer.Add(adorner);
        _settingsFlash = (layer, adorner);
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.15))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.3))));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.2)), new QuadraticEase()));
        fade.Completed += (_, _) =>
        {
            layer.Remove(adorner);
            if (_settingsFlash?.Adorner == adorner) _settingsFlash = null;
        };
        adorner.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>A rounded outline in the accent color, faintly filled, around a setting.</summary>
    private sealed class FlashAdorner : Adorner
    {
        private readonly Pen _pen;
        private readonly Brush _fill;

        public FlashAdorner(UIElement element, Color accent) : base(element)
        {
            IsHitTestVisible = false;
            // Brushes of their own in the accent's color: the theme's brush follows the theme, so it can't be frozen
            var line = new SolidColorBrush(accent);
            line.Freeze();
            _pen = new Pen(line, 2);
            _pen.Freeze();
            _fill = new SolidColorBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
            _fill.Freeze();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var box = new Rect(AdornedElement.RenderSize);
            box.Inflate(6, 3);
            dc.DrawRoundedRectangle(_fill, _pen, box, 6, 6);
        }
    }
}
