using System.Windows;
using System.Windows.Controls;

namespace RtspRecorder;

/// <summary>
/// A border around something that fills whatever height there is, such as a long list. A Grid with rows and columns
/// sized to their content first asks what's in it how tall it would be without any limit, and a list answers by making
/// all of its rows, thousands of them (the window froze for seconds), to then keep only those in view. This answers for it.
/// </summary>
public sealed class FillHeightBorder : Border
{
    protected override Size MeasureOverride(Size constraint) =>
        double.IsInfinity(constraint.Height) ? new Size(0, 0) : base.MeasureOverride(constraint);
}
