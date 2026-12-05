using System.Globalization;
using System.Windows;

namespace RtspRecorder;

/// <summary>Asks for a custom jump length for the viewer's back / forward buttons.</summary>
public partial class SeekTimeDialog : Window
{
    public SeekTimeDialog(bool back, TimeSpan current)
    {
        InitializeComponent();
        PromptText.Text = back ? "Jump back by" : "Jump forward by";
        bool minutes = current.TotalSeconds >= 60 && current.TotalSeconds % 60 == 0;
        UnitCombo.SelectedIndex = minutes ? 1 : 0;
        AmountBox.Text = (minutes ? current.TotalMinutes : current.TotalSeconds).ToString("0.##", CultureInfo.CurrentCulture);
        Loaded += (_, _) =>
        {
            AmountBox.Focus();
            AmountBox.SelectAll();
        };
    }

    public TimeSpan Result { get; private set; }

    public bool ApplyToBoth => BothCheck.IsChecked == true;

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var text = AmountBox.Text.Trim();
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            value = double.NaN;

        double seconds = UnitCombo.SelectedIndex == 1 ? value * 60 : value;
        if (!double.IsFinite(seconds) || seconds < 1 || seconds > 86_400)
        {
            ErrorText.Text = "Enter a time from 1 second to 24 hours.";
            ErrorText.Visibility = Visibility.Visible;
            AmountBox.Focus();
            AmountBox.SelectAll();
            return;
        }

        Result = TimeSpan.FromSeconds(Math.Round(seconds));
        DialogResult = true;
    }
}
