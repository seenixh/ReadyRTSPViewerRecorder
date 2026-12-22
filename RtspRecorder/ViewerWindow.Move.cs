using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using RtspRecorder.Services;
using RtspRecorder.Services.Onvif;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace RtspRecorder;

/// <summary>
/// Moving the camera (pan, tilt and zoom), for cameras that can: the pad over the live picture (its button in the bar,
/// or P), or Alt with the arrow keys and + and −. It moves for as long as a button or key is held, and stops by itself
/// if the app or the network goes away meanwhile (see <see cref="CameraMover"/>).
/// </summary>
public partial class ViewerWindow
{
    private static readonly TimeSpan SayAgain = TimeSpan.FromMilliseconds(500);
    private readonly DispatcherTimer _moveTimer = new() { Interval = SayAgain };
    private PtzInfo? _moves;
    private bool _padOpen;
    private HoldButton? _heldButton;
    private bool _heldByKeys;
    private string? _hold;             // this press
    private CameraMove _moving;
    private HoldButton? _clicked;      // the click that ends a press that already moved it
    private Task _lastSaid = Task.CompletedTask;
    private bool _swallowAlt;          // (Alt let go after moving isn't meant for the window's menu)

    private void SetUpMoving()
    {
        _padOpen = _host.Settings.ViewerMoveOpen;
        MoveToggle.IsChecked = _padOpen;
        MoveSpeedSlider.Value = _host.Settings.ViewerMoveSpeed * 100;
        foreach (var button in MoveButtons)
        {
            button.HeldChanged += MoveButton_HeldChanged;
            button.Click += MoveButton_Click;
        }
        PositionsButton.ContextMenu = new ContextMenu();
        PositionsButton.ContextMenu.Opened += Menu_Opened;
        PositionsButton.ContextMenu.Closed += Menu_Closed;
        _moveTimer.Tick += (_, _) => KeepMoving();
        Deactivated += (_, _) => LetGoOfKeys();
        UpdateMoving();
    }

    private IEnumerable<HoldButton> MoveButtons => MoveArrows.Children.OfType<HoldButton>().Concat(ZoomButtons.Children.OfType<HoldButton>());

    private bool CanMoveNow => _moves != null && WatchingLive;

    /// <summary>Shows what this camera can do, where there's room for it (from the viewer's tick).</summary>
    private void UpdateMoving()
    {
        _moves = _host.CameraMoves;
        var button = _moves != null ? Visibility.Visible : Visibility.Collapsed;
        if (MoveToggle.Visibility != button)
        {
            MoveToggle.Visibility = button;
            FitControls(ControlsRow.ActualWidth);
        }
        bool show = _padOpen && CanMoveNow && !(_fullscreen && _controlsHidden && _hold == null);
        MovePad.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!CanMoveNow && _hold != null) StopMoving();
        if (!show || _moves is not { } can) return;
        MoveArrows.Visibility = can.PanTilt ? Visibility.Visible : Visibility.Collapsed;
        ZoomButtons.Visibility = can.Zoom ? Visibility.Visible : Visibility.Collapsed;
        HomeButton.Visibility = can.Home ? Visibility.Visible : Visibility.Collapsed;
        PositionsButton.Visibility = can.Presets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // In full screen it keeps clear of the controls and the list
        MovePad.Margin = _fullscreen
            ? new Thickness(20, 20, 20 + (OverlayFilesHost.IsVisible ? OverlayFilesHost.Width : 0), 20 + (OverlayPanelHost.IsVisible ? OverlayPanelHost.ActualHeight : 0))
            : new Thickness(20);
    }

    // (not Click: a screen reader presses it without one)
    private void MoveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (MoveToggle.IsChecked != _padOpen) OpenPad(MoveToggle.IsChecked == true);
    }

    private void OpenPad(bool open)
    {
        _padOpen = open;
        MoveToggle.IsChecked = open;
        _host.Settings.ViewerMoveOpen = open;
        _host.Settings.Save();
        if (!open) StopMoving();
        else if (!WatchingLive) ShowNote("The buttons to move the camera show up while you watch live.");
        UpdateMoving();
    }

    private void MoveSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_host == null) return; // (while the window is being made)
        _host.Settings.ViewerMoveSpeed = Math.Clamp(e.NewValue / 100, 0.1, 1); // (saved when the viewer closes)
    }

    // ------------------------------------------------------------------ holding

    // Tag: "pan,tilt,zoom", each -1, 0 or 1
    private static CameraMove DirectionOf(HoldButton button)
    {
        var parts = ((string)button.Tag).Split(',').Select(p => double.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        return new CameraMove(parts[0], parts[1], parts[2]);
    }

    private CameraMove AtSpeed(CameraMove d)
    {
        double speed = _host.Settings.ViewerMoveSpeed;
        return CameraMove.Of(d.Pan * speed, d.Tilt * speed, d.Zoom * speed);
    }

    private void MoveButton_HeldChanged(HoldButton button, bool held)
    {
        if (held)
        {
            _heldButton = button;
            _heldByKeys = false;
            StartMoving(AtSpeed(DirectionOf(button)));
        }
        else if (ReferenceEquals(_heldButton, button))
        {
            StopMoving();
        }
    }

    // A press is done by the time it clicks. One without holding (a screen reader's, say) moves it a little.
    private void MoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not HoldButton button || ReferenceEquals(_clicked, button))
        {
            _clicked = null;
            return;
        }
        StartMoving(AtSpeed(DirectionOf(button)));
        StopMoving();
    }

    private void StartMoving(CameraMove move)
    {
        if (!CanMoveNow) return;
        _hold ??= Guid.NewGuid().ToString("N");
        _moving = move;
        _moveTimer.Start();
        Say(_host.MoveCameraAsync(move, _hold));
    }

    private void KeepMoving()
    {
        if (_heldByKeys)
        {
            // (a key let go while another window had the keyboard doesn't say so)
            var move = KeysHeld();
            if (move.IsStill)
            {
                StopMoving();
                return;
            }
        }
        if (_hold == null || !CanMoveNow)
        {
            StopMoving();
            return;
        }
        // On a slow network the last word may still be on its way: one at a time
        if (_lastSaid.IsCompleted) Say(_host.MoveCameraAsync(_moving, _hold));
        if (_fullscreen) ShowControlsForAWhile();
    }

    private void StopMoving()
    {
        _moveTimer.Stop();
        _clicked = _heldButton;
        _heldButton = null;
        _heldByKeys = false;
        if (_hold is not { } hold) return;
        _hold = null;
        _moving = default;
        Say(_host.StopCameraAsync(hold));
    }

    private async void Say(Task<string?> asked)
    {
        _lastSaid = asked;
        if (await asked is { } problem) ShowStatus(problem);
    }

    // ------------------------------------------------------------------ positions

    private async void Home_Click(object sender, RoutedEventArgs e) => await GoToAsync(null, "its home position");

    private void Positions_Click(object sender, RoutedEventArgs e)
    {
        if (_moves is not { } can) return;
        var menu = PositionsButton.ContextMenu!;
        menu.Items.Clear();
        menu.Items.Add(new MenuItem { Header = "Positions saved in the camera", IsEnabled = false });
        foreach (var preset in can.Presets)
        {
            // (a TextBlock: an underscore in the name isn't a shortcut)
            var item = new MenuItem { Header = new TextBlock { Text = preset.Name } };
            item.Click += async (_, _) => await GoToAsync(preset.Token, preset.Name);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = PositionsButton;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    private async Task GoToAsync(string? token, string name) =>
        ShowStatus(await _host.CameraGoToAsync(token) ?? $"The camera goes to {name}.");

    // ------------------------------------------------------------------ keys

    private static CameraMove KeysHeld()
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return default;
        static int Down(params Key[] keys) => keys.Any(Keyboard.IsKeyDown) ? 1 : 0;
        return new CameraMove(Down(Key.Right) - Down(Key.Left), Down(Key.Up) - Down(Key.Down),
            Down(Key.OemPlus, Key.Add) - Down(Key.OemMinus, Key.Subtract));
    }

    /// <summary>Alt with an arrow, + or −: moves the camera while they're held. True when the key was for that.</summary>
    private bool MoveKeyDown(Key key)
    {
        if (_moves == null || Keyboard.Modifiers != ModifierKeys.Alt) return false;
        if (key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract)) return false;
        _swallowAlt = true;
        if (!WatchingLive)
        {
            ShowNote("The camera can be moved while you watch live.");
            return true;
        }
        MoveWithKeys();
        return true;
    }

    private void MoveKeyUp(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt && _swallowAlt)
        {
            _swallowAlt = false;
            e.Handled = true;
        }
        if (_heldByKeys) MoveWithKeys();
    }

    // Another window gets the keyboard (Alt+Tab): it won't say here when the keys are let go
    private void LetGoOfKeys()
    {
        if (_heldByKeys) StopMoving();
    }

    private void MoveWithKeys()
    {
        var move = AtSpeed(KeysHeld());
        if (move.IsStill)
        {
            if (_heldByKeys) StopMoving();
            return;
        }
        if (_heldByKeys && move == _moving) return; // (a held key repeats)
        _heldByKeys = true;
        StartMoving(move);
    }
}
