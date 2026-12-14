using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using RtspRecorder.Services;

namespace RtspRecorder;

/// <summary>
/// Saves part of the recordings as a clip: the times to save (filled in from where the clip was marked, and can be
/// changed), then saving, then where it went.
/// </summary>
public partial class SaveClipDialog : Window
{
    private static readonly string[] TimeFormats = [@"h\:mm\:ss", @"hh\:mm\:ss", @"h\:mm", @"hh\:mm"];

    private readonly DateTime _fromDay, _toDay;
    private readonly Func<DateTime, DateTime, CancellationToken, Task<(string? Path, string? Error)>> _save;
    private CancellationTokenSource? _cts;
    private string? _saved;

    internal SaveClipDialog(DateTime from, DateTime to, string where,
        Func<DateTime, DateTime, CancellationToken, Task<(string? Path, string? Error)>> save)
    {
        InitializeComponent();
        _save = save;
        _fromDay = from.Date;
        _toDay = to.Date;
        FromBox.Text = from.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        ToBox.Text = to.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        FromDayText.Text = DayText(from);
        ToDayText.Text = DayText(to);
        WhereText.Text = "Saved as an MP4 in " + where + ". The video is copied as it was recorded, so it starts at the " +
                         "camera's keyframe just before the time above (usually a second or two before).";
        Loaded += (_, _) =>
        {
            FromBox.Focus();
            FromBox.SelectAll();
        };
        Times_Changed(this, null);
    }

    private static string DayText(DateTime t) => t.Date == DateTime.Today ? "today" : t.ToString("ddd d MMM yyyy");

    private (DateTime From, DateTime To)? Times()
    {
        if (!TryTime(FromBox.Text, out var from) || !TryTime(ToBox.Text, out var to)) return null;
        return (_fromDay + from, _toDay + to);
    }

    private static bool TryTime(string text, out TimeSpan time) =>
        TimeSpan.TryParseExact(text.Trim(), TimeFormats, CultureInfo.InvariantCulture, out time) && time < TimeSpan.FromDays(1);

    private void Times_Changed(object sender, TextChangedEventArgs? e)
    {
        if (!IsInitialized || LengthText == null) return;
        var times = Times();
        string? problem = times is not { } t ? "Type the times as hours:minutes:seconds, for example 14:05:30."
            : t.To <= t.From ? "The end has to be after the start."
            : t.To - t.From > ClipMaker.Longest ? $"A clip can be up to {ClipMaker.Longest.TotalMinutes:0} minutes long."
            : null;
        LengthText.Text = problem ?? "Length: " + Format.Duration(times!.Value.To - times.Value.From);
        SaveButton.IsEnabled = problem == null || _saved != null;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saved != null)
        {
            DialogResult = true;
            return;
        }
        if (Times() is not { } t || t.To <= t.From || t.To - t.From > ClipMaker.Longest) return;

        FromBox.IsEnabled = ToBox.IsEnabled = SaveButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        ResultText.Visibility = Visibility.Collapsed;
        _cts = new CancellationTokenSource();
        (string? Path, string? Error) result;
        try
        {
            result = await _save(t.From, t.To, _cts.Token);
        }
        catch (Exception ex)
        {
            result = (null, ex.Message);
        }
        finally
        {
            Progress.Visibility = Visibility.Collapsed;
        }
        if (!IsLoaded) return;

        ResultText.Visibility = Visibility.Visible;
        if (result.Path is { } path)
        {
            _saved = path;
            ResultText.Text = "Saved: " + System.IO.Path.GetFileName(path);
            ShowButton.Visibility = Visibility.Visible;
            SaveButton.Content = "Done";
            SaveButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ResultText.Text = "Couldn't save it. " + (result.Error ?? "");
            ResultText.Foreground = (System.Windows.Media.Brush)FindResource("SystemFillColorCriticalBrush");
            FromBox.IsEnabled = ToBox.IsEnabled = true;
            Times_Changed(this, null);
        }
    }

    private void Show_Click(object sender, RoutedEventArgs e)
    {
        if (_saved == null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", _saved } });
        }
        catch (Exception ex)
        {
            ResultText.Text = "Couldn't open the folder: " + ex.Message;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    protected override void OnClosed(EventArgs e)
    {
        _cts?.Cancel();
        base.OnClosed(e);
    }
}
