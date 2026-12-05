using System.Globalization;
using System.Windows;

namespace RtspRecorder;

/// <summary>Asks how much time the viewer's timeline and activity bar should cover (a custom period).</summary>
public partial class ActivityRangeDialog : Window
{
    private static readonly TimeSpan Longest = TimeSpan.FromDays(31);

    public ActivityRangeDialog(TimeSpan current)
    {
        InitializeComponent();
        bool hours = current.TotalMinutes >= 60 && current.TotalMinutes % 60 == 0;
        UnitCombo.SelectedIndex = hours ? 1 : 0;
        AmountBox.Text = (hours ? current.TotalHours : current.TotalMinutes).ToString("0.##", CultureInfo.CurrentCulture);
        Loaded += (_, _) =>
        {
            AmountBox.Focus();
            AmountBox.SelectAll();
        };
    }

    public TimeSpan Result { get; private set; }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var text = AmountBox.Text.Trim();
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            value = double.NaN;

        double minutes = UnitCombo.SelectedIndex switch
        {
            2 => value * 24 * 60,
            1 => value * 60,
            _ => value,
        };
        if (!double.IsFinite(minutes) || minutes < 1 || minutes > Longest.TotalMinutes)
        {
            ErrorText.Text = "Enter a time from 1 minute to 31 days.";
            ErrorText.Visibility = Visibility.Visible;
            AmountBox.Focus();
            AmountBox.SelectAll();
            return;
        }

        Result = TimeSpan.FromMinutes(Math.Round(minutes));
        DialogResult = true;
    }
}
