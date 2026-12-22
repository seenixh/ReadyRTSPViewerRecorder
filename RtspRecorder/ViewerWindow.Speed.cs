using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RtspRecorder.Services;

namespace RtspRecorder;

/// <summary>
/// Speed (its button after Live, or [ slower, ] faster, = normal): recordings play at ¼× to 16×, kept in the settings.
/// The live picture always plays at 1×. Auto play goes by where the recording is, so it plays its finds at the chosen
/// speed too (its countdown runs that much faster or slower).
/// </summary>
public partial class ViewerWindow
{
    private static readonly double[] SpeedPresets = [0.25, 0.5, 1, 1.5, 2, 4, 8, 16];
    private double _speed = 1;
    private string? _speedTip;

    /// <summary>The rate for what's playing: the chosen speed for a recording, 1 for the live picture.</summary>
    private float PlayerRate => _mode == Mode.Live ? 1f : (float)_speed;

    private void SetUpSpeed()
    {
        _speed = NearestSpeed(_host.Settings.ViewerSpeed);
        SpeedButton.ContextMenu = BuildSpeedMenu();
        UpdateSpeedUi();
    }

    private static double NearestSpeed(double speed) =>
        SpeedPresets.MinBy(s => Math.Abs(Math.Log(s) - Math.Log(Math.Clamp(speed, 0.25, 16))));

    /// <summary>"¼×", "½×", "1×", "1.5×" …</summary>
    private static string SpeedName(double speed) => speed switch
    {
        0.25 => "¼×",
        0.5 => "½×",
        _ => speed.ToString("0.##", CultureInfo.CurrentCulture) + "×",
    };

    private ContextMenu BuildSpeedMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "Recordings play at", IsEnabled = false });
        foreach (var speed in SpeedPresets)
        {
            // Checkable so the theme draws the tick next to the current speed (set when the menu opens).
            var item = new MenuItem
            {
                Header = speed == 1 ? "1× (normal)" : SpeedName(speed),
                Tag = speed,
                IsCheckable = true,
            };
            item.Click += (_, _) => SetSpeed(speed);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "[ slower, ] faster, = normal · live always plays at 1×", IsEnabled = false });
        menu.Opened += (_, _) =>
        {
            Menu_Opened(menu, new RoutedEventArgs());
            foreach (var entry in menu.Items.OfType<MenuItem>())
                if (entry.Tag is double s) entry.IsChecked = s == _speed;
        };
        menu.Closed += (_, _) => Menu_Closed(menu, new RoutedEventArgs());
        return menu;
    }

    private void SpeedButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = SpeedButton.ContextMenu;
        menu.PlacementTarget = SpeedButton;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>[ and ]: the next slower or faster speed.</summary>
    private void StepSpeed(int direction)
    {
        int index = Array.IndexOf(SpeedPresets, _speed);
        int next = Math.Clamp(index + direction, 0, SpeedPresets.Length - 1);
        if (next == index)
        {
            ShowStatus(direction > 0 ? $"{SpeedName(_speed)} is the fastest." : $"{SpeedName(_speed)} is the slowest.");
            return;
        }
        SetSpeed(SpeedPresets[next]);
    }

    private void SetSpeed(double speed)
    {
        speed = NearestSpeed(speed);
        bool changed = speed != _speed;
        _speed = speed;
        _host.Settings.ViewerSpeed = speed;
        if (changed) _host.Settings.Save();
        ApplyRate();
        UpdateSpeedUi();
        string name = speed == 1 ? "normal speed (1×)" : SpeedName(speed);
        ShowStatus(_mode == Mode.Live
            ? $"Recordings now play at {name}. The live picture always plays at 1×."
            : $"Playing at {name}.");
        if (Updater.SeparateCopy) _host.Log($"Test: speed {SpeedName(speed)} ({_mode}).");
    }

    /// <summary>Sets the player's rate for what's playing (queued, after the media it applies to has started).</summary>
    private void ApplyRate()
    {
        float rate = PlayerRate;
        var mode = _mode;
        Enqueue(() =>
        {
            if (Math.Abs(_player.Rate - rate) > 0.001f) _player.SetRate(rate);
            if (Updater.SeparateCopy)
            {
                float now = _player.Rate;
                Dispatcher.InvokeAsync(() => _host.Log($"Test: player rate {now.ToString("0.##", CultureInfo.InvariantCulture)} ({mode})."));
            }
        });
    }

    private void UpdateSpeedUi()
    {
        SpeedText.Text = SpeedName(_speed);
        string tip = _mode == Mode.Live
            ? $"Speed for recordings: {SpeedName(_speed)}. The live picture always plays at 1×. Click to change it ([ slower, ] faster, = normal)."
            : $"Playing at {SpeedName(_speed)}{(_speed == 1 ? " (normal speed)" : "")}. Click to change it ([ slower, ] faster, = normal).";
        if (tip == _speedTip) return;
        _speedTip = tip;
        SpeedButton.ToolTip = tip;
    }
}
