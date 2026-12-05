using System.Windows;
using System.Windows.Controls;
using Size = System.Windows.Size;

namespace RtspRecorder;

/// <summary>
/// A text with other elements straight after it, on one line (the viewer's position and its activity-period
/// button). When space runs short the text gets narrower (and trims), so the elements after it stay whole.
/// </summary>
public sealed class TextThenPanel : Panel
{
    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count == 0) return default;
        double rest = 0, height = 0;
        for (int i = 1; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            child.Measure(new Size(double.PositiveInfinity, available.Height));
            rest += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        var first = InternalChildren[0];
        first.Measure(new Size(Math.Max(0, available.Width - rest), available.Height));
        height = Math.Max(height, first.DesiredSize.Height);
        return new Size(first.DesiredSize.Width + rest, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (InternalChildren.Count == 0) return final;
        double rest = 0;
        for (int i = 1; i < InternalChildren.Count; i++) rest += InternalChildren[i].DesiredSize.Width;
        var first = InternalChildren[0];
        double x = Math.Min(first.DesiredSize.Width, Math.Max(0, final.Width - rest));
        first.Arrange(new Rect(0, 0, x, final.Height));
        for (int i = 1; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, final.Height));
            x += child.DesiredSize.Width;
        }
        return final;
    }
}
