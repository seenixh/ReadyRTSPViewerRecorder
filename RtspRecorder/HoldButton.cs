using System.Windows;
using System.Windows.Controls;

namespace RtspRecorder;

/// <summary>A button that says when it's pressed and when it's let go (the mouse leaving it counts as letting go).</summary>
public sealed class HoldButton : Button
{
    /// <summary>Pressed (true) or let go (false).</summary>
    public event Action<HoldButton, bool>? HeldChanged;

    protected override void OnIsPressedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsPressedChanged(e);
        HeldChanged?.Invoke(this, (bool)e.NewValue);
    }
}
