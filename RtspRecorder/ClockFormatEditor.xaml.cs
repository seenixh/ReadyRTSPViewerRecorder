using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using RtspRecorder.Services;
using DragEventArgs = System.Windows.DragEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;

namespace RtspRecorder;

/// <summary>
/// Edits how the date and time on the video read: two ready-made formats, or the parts (weekday, month, hours, AM/PM …)
/// in any order: added in turn, dragged about, and each written the way that's chosen for it. Between two parts is a
/// small button with what goes there (a space, a comma, a slash …), which has a menu to choose another.
/// </summary>
public partial class ClockFormatEditor : UserControl
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<(Button Button, TextBlock Text, string Parts)> _presets = [];
    private readonly List<(Grid Holder, Button Button, TextBlock Value, Rectangle Before, Rectangle After)> _chips = [];
    private TimestampOverlay? _overlay;
    private int _chosen = -1;
    private bool _updating;
    private long _shownSecond = -1;
    private Point? _pressedAt;
    private int _pressed = -1;

    public ClockFormatEditor()
    {
        InitializeComponent();
        foreach (var parts in new[] { ClockFormat.MonthFirst, ClockFormat.DayFirst }) AddPreset(parts);
        DataContextChanged += (_, _) => Attach(DataContext as TimestampOverlay);
        // (the examples show the time now)
        _clock.Tick += (_, _) =>
        {
            if (DateTime.Now.Ticks / TimeSpan.TicksPerSecond != _shownSecond) ShowTime();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ShowTime();
                _clock.Start();
            }
            else _clock.Stop();
        };
    }

    private void Attach(TimestampOverlay? overlay)
    {
        if (_overlay != null) _overlay.PropertyChanged -= Overlay_Changed;
        _overlay = overlay;
        if (_overlay != null) _overlay.PropertyChanged += Overlay_Changed;
        _chosen = -1;
        Rebuild();
    }

    private void Overlay_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TimestampOverlay.Parts)) Rebuild();
    }

    // ------------------------------------------------------------------ what it shows

    private void AddPreset(string parts)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 5, 10, 6) };
        button.Click += (_, _) =>
        {
            if (_overlay == null) return;
            _chosen = -1;
            _overlay.Parts = parts;
        };
        PresetsPanel.Children.Add(button);
        _presets.Add((button, text, parts));
    }

    /// <summary>The buttons for the format as it is now.</summary>
    private void Rebuild()
    {
        if (_overlay is not { } overlay) return;
        _updating = true;
        var parts = ClockFormat.Parse(overlay.Parts);
        if (_chosen >= parts.Count) _chosen = parts.Count - 1;

        foreach (var (button, _, preset) in _presets)
        {
            bool used = overlay.Parts == preset;
            Mark(button, used);
            AutomationProperties.SetItemStatus(button, used ? "in use" : "");
        }

        PartsPanel.Children.Clear();
        _chips.Clear();
        for (int i = 0; i < parts.Count; i++) AddChip(parts[i], i);
        NoPartsText.Visibility = parts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = parts.Count > 0;

        AddPanel.Children.Clear();
        foreach (var part in ClockFormat.CanAdd(overlay.Parts))
        {
            var add = new Button
            {
                Content = "+ " + NameOf(part), Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(9, 4, 9, 5), FontSize = 12,
                ToolTip = TipOf(part),
            };
            AutomationProperties.SetName(add, "Add " + NameOf(part));
            int place = AddPanel.Children.Count;
            add.Click += (_, _) =>
            {
                Change(ClockFormat.Add(overlay.Parts, part), -1);
                FocusAdd(place);
            };
            AddPanel.Children.Add(add);
        }

        PartRow.Visibility = _chosen >= 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_chosen >= 0)
        {
            var part = parts[_chosen];
            EarlierButton.IsEnabled = _chosen > 0;
            LaterButton.IsEnabled = _chosen < parts.Count - 1;
            var styles = ClockFormat.StylesOf(part.Part);
            StyleCombo.ItemsSource = styles.Select(s => DescribeStyle(s)).ToList();
            StyleCombo.SelectedIndex = styles.ToList().FindIndex(s => s.Token == part.Token);
            StyleCombo.IsEnabled = styles.Count > 1;
            RemoveButton.ToolTip = $"Take {NameOf(part.Part)} out";
        }

        string note = parts.Count == 0
            ? "With no parts, no date or time shows on the video."
            : ClockFormat.IsTwelveHour(overlay.Parts) && !parts.Any(p => p.Part is ClockPart.UpperAmPm or ClockPart.LowerAmPm)
                ? "Without AM/PM, 8:05 can be the morning or the evening. Add AM/PM, or use the 24-hour hours."
                : ClockFormat.ChangesAtNoon(overlay.Parts)
                    ? "In recordings, am/pm can change a few seconds after noon and midnight. AM/PM changes on time."
                    : "";
        NoteText.Text = note;
        NoteText.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _updating = false;
        ShowTime();
    }

    private void AddChip(ClockFormat.Piece part, int index)
    {
        var value = new TextBlock { FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        var name = new TextBlock { Text = NameOf(part.Part), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.75 };
        var button = new Button
        {
            Content = new StackPanel { Children = { value, name } }, Padding = new Thickness(9, 3, 9, 4), MinWidth = 40,
            Cursor = Cursors.Hand, ToolTip = "Drag it to another place, or click it to change it",
        };
        AutomationProperties.SetName(button, $"{NameOf(part.Part)}, part {index + 1}");
        AutomationProperties.SetItemStatus(button, index == _chosen ? "chosen" : "");
        Mark(button, index == _chosen);
        button.Click += (_, _) =>
        {
            _chosen = _chosen == index ? -1 : index;
            Rebuild();
            _chips[index].Button.Focus();
        };
        button.PreviewMouseLeftButtonDown += (_, e) => (_pressedAt, _pressed) = (e.GetPosition(this), index);
        button.PreviewMouseLeftButtonUp += (_, _) => _pressedAt = null;
        button.PreviewMouseMove += Chip_MouseMove;

        // A line either side shows where a part being dragged will go
        Rectangle Line(HorizontalAlignment side)
        {
            var line = new Rectangle { Width = 3, HorizontalAlignment = side, RadiusX = 1.5, RadiusY = 1.5, Visibility = Visibility.Hidden, IsHitTestVisible = false };
            line.SetResourceReference(Shape.FillProperty, "AccentFillColorDefaultBrush");
            return line;
        }
        var (before, after) = (Line(HorizontalAlignment.Left), Line(HorizontalAlignment.Right));
        button.Margin = new Thickness(4, 0, 4, 0);
        var holder = new Grid { Margin = new Thickness(-1, 0, -1, 6), Children = { button, before, after } };
        // (a part and what comes after it stay together when the row wraps)
        var pair = new StackPanel { Orientation = Orientation.Horizontal, Children = { holder } };
        if (ClockFormat.GapAfter(_overlay?.Parts, index) is { } gap) pair.Children.Add(GapButton(gap, index));
        PartsPanel.Children.Add(pair);
        _chips.Add((holder, button, value, before, after));
    }

    /// <summary>What goes between a part and the next: click it to choose something else.</summary>
    private Button GapButton(ClockFormat.Gap gap, int index)
    {
        bool sign = gap.Text.Trim().Length > 0;
        var button = new Button
        {
            Content = new TextBlock
            {
                Text = sign ? gap.Text.Trim() : gap.Name, FontSize = sign ? 15 : 10.5,
                FontWeight = sign ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center,
            },
            MinWidth = 24, MinHeight = 0, Height = 28, Padding = new Thickness(4, 0, 4, 1), Margin = new Thickness(0, 0, 0, 6),
            VerticalAlignment = VerticalAlignment.Center, Background = System.Windows.Media.Brushes.Transparent, Cursor = Cursors.Hand,
        };
        var parts = ClockFormat.Parse(_overlay?.Parts);
        string between = $"between {NameOf(parts[index].Part)} and {NameOf(parts[index + 1].Part)}";
        button.ToolTip = $"{gap.Label} {between}. Click to change it.";
        AutomationProperties.SetName(button, $"{gap.Label}, {between}");

        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            menu.Items.Add(new MenuItem { Header = char.ToUpperInvariant(between[0]) + between[1..], IsEnabled = false });
            foreach (var choice in ClockFormat.Gaps)
            {
                string shown = choice.Text.Trim();
                var item = new MenuItem { Header = choice.Label, InputGestureText = shown, IsCheckable = true, IsChecked = choice == gap };
                item.Click += (_, _) =>
                {
                    if (_overlay is { } overlay) Change(ClockFormat.SetGap(overlay.Parts, index, choice.Name), _chosen);
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        };
        return button;
    }

    /// <summary>An accent outline: the format in use, the part that's chosen.</summary>
    private static void Mark(Button button, bool on)
    {
        if (on)
        {
            button.SetResourceReference(BorderBrushProperty, "AccentFillColorDefaultBrush");
            button.BorderThickness = new Thickness(2);
        }
        else
        {
            button.ClearValue(BorderBrushProperty);
            button.BorderThickness = new Thickness(1);
        }
    }

    /// <summary>The time now in every example.</summary>
    private void ShowTime()
    {
        if (_overlay is not { } overlay) return;
        var now = DateTime.Now;
        _shownSecond = now.Ticks / TimeSpan.TicksPerSecond;
        foreach (var (button, text, parts) in _presets)
        {
            text.Text = ClockFormat.Lines(parts, now)[0];
            AutomationProperties.SetName(button, "Use " + text.Text);
        }
        var shown = ClockFormat.Parse(overlay.Parts);
        for (int i = 0; i < _chips.Count && i < shown.Count; i++)
            _chips[i].Value.Text = shown[i].Part == ClockPart.NewLine ? "↵" : ClockFormat.Text(shown[i].Style, now);
        ExampleText.Text = shown.Count == 0 ? "(nothing)" : string.Join("\n", overlay.ClockLines(now));
    }

    private static string NameOf(ClockPart part) => part switch
    {
        ClockPart.Hours12 => "Hours",
        ClockPart.Hours24 => "Hours (24)",
        ClockPart.UpperAmPm => "AM/PM",
        ClockPart.LowerAmPm => "am/pm",
        ClockPart.NewLine => "New line",
        _ => part.ToString(),
    };

    private static string TipOf(ClockPart part) => part switch
    {
        ClockPart.Hours12 => "The hours from 1 to 12 (8 PM is 8): takes the 24-hour hours' place",
        ClockPart.Hours24 => "24-hour time (8 PM is 20): takes the 12-hour hours' and AM/PM's place",
        ClockPart.UpperAmPm => "AM or PM, in capitals (it goes with 12-hour hours)",
        ClockPart.LowerAmPm => "am or pm, in small letters (it goes with 12-hour hours)",
        ClockPart.NewLine => "What comes after it goes on the next line",
        _ => $"Add the {NameOf(part).ToLowerInvariant()}",
    };

    private static string DescribeStyle(ClockFormat.Style style)
    {
        var early = new DateTime(2026, 1, 5, 8, 5, 5); // (one with zeros to leave out)
        string example = ClockFormat.Text(style, early);
        return style.Token switch
        {
            "M" or "d" or "h" or "H" => $"{example}  (no zero in front)",
            "MM" or "dd" or "hh" or "HH" => $"{example}  (two digits)",
            "tt" => "AM or PM",
            "am" => "am or pm",
            "|" => "Starts a new line",
            "mm" or "ss" => $"{example}  (two digits)",
            _ => example,
        };
    }

    // ------------------------------------------------------------------ changing it

    private void Change(string parts, int chosen)
    {
        if (_overlay is not { } overlay) return;
        _chosen = chosen;
        if (parts == overlay.Parts) Rebuild();
        else overlay.Parts = parts;
    }

    private void Earlier_Click(object sender, RoutedEventArgs e) => MoveChosen(-1, EarlierButton);

    private void Later_Click(object sender, RoutedEventArgs e) => MoveChosen(+1, LaterButton);

    private void MoveChosen(int by, Button pressed)
    {
        if (_overlay is not { } overlay || _chosen < 0) return;
        Change(ClockFormat.Move(overlay.Parts, _chosen, _chosen + by), _chosen + by);
        if (pressed.IsEnabled) pressed.Focus();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_overlay is { } overlay && _chosen >= 0) Change(ClockFormat.Remove(overlay.Parts, _chosen), -1);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        Change("", -1);
        FocusAdd(0);
    }

    /// <summary>The buttons are made anew with each change: the keyboard stays where it was.</summary>
    private void FocusAdd(int place)
    {
        if (AddPanel.Children.Count > 0) AddPanel.Children[Math.Min(place, AddPanel.Children.Count - 1)].Focus();
    }

    private void StyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _overlay is not { } overlay || _chosen < 0 || StyleCombo.SelectedIndex < 0) return;
        var styles = ClockFormat.StylesOf(ClockFormat.Parse(overlay.Parts)[_chosen].Part);
        Change(ClockFormat.SetStyle(overlay.Parts, _chosen, styles[StyleCombo.SelectedIndex].Token), _chosen);
    }

    // ------------------------------------------------------------------ dragging a part

    private const string DragFormat = "RtspRecorder.ClockPart";

    private void Chip_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pressedAt is not { } from) return;
        var moved = e.GetPosition(this) - from;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressedAt = null;
        var button = (Button)sender;
        button.ReleaseMouseCapture(); // (so letting go isn't a click)
        button.Opacity = 0.5;
        DragDrop.DoDragDrop(button, new DataObject(DragFormat, _pressed), DragDropEffects.Move);
        button.Opacity = 1;
        ShowDropLine(-1);
    }

    private void Parts_DragOver(object sender, DragEventArgs e)
    {
        bool ours = e.Data.GetDataPresent(DragFormat);
        e.Effects = ours ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        if (ours) ShowDropLine(DropPlace(e.GetPosition(PartsPanel)));
    }

    private void Parts_DragLeave(object sender, DragEventArgs e) => ShowDropLine(-1);

    private void Parts_Drop(object sender, DragEventArgs e)
    {
        if (_overlay is not { } overlay || e.Data.GetData(DragFormat) is not int from) return;
        e.Handled = true;
        int to = DropPlace(e.GetPosition(PartsPanel));
        if (to > from) to--; // (it leaves its old place first)
        Change(ClockFormat.Move(overlay.Parts, from, to), -1);
    }

    /// <summary>Before which part a drop at <paramref name="at"/> goes (as many as there are = after the last).</summary>
    private int DropPlace(Point at)
    {
        for (int i = 0; i < _chips.Count; i++)
        {
            var holder = _chips[i].Holder;
            var corner = holder.TranslatePoint(new Point(0, 0), PartsPanel);
            if (at.Y > corner.Y + holder.ActualHeight + holder.Margin.Bottom) continue; // a row further down
            if (at.Y < corner.Y || at.X < corner.X + holder.ActualWidth / 2) return i; // (the gap after it is past its middle)
        }
        return _chips.Count;
    }

    private void ShowDropLine(int place)
    {
        for (int i = 0; i < _chips.Count; i++)
        {
            _chips[i].Before.Visibility = i == place ? Visibility.Visible : Visibility.Hidden;
            _chips[i].After.Visibility = i == _chips.Count - 1 && place == _chips.Count ? Visibility.Visible : Visibility.Hidden;
        }
    }
}
