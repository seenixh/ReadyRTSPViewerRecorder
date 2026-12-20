using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using RtspRecorder.Services;

namespace RtspRecorder;

/// <summary>
/// The weather on the Overlay card: finding the place, getting the weather while it's shown, and keeping it up to
/// date in the recording (FFmpeg reads the date/time file again every few frames, so the weather, and how the date and
/// time read, change in it while recording, even when the weather is turned on after recording started).
/// </summary>
public partial class MainWindow
{
    private readonly WeatherService _weather = new();
    private bool _weatherOn;
    private CancellationTokenSource? _placeSearch;
    private bool _listingPlaces;

    // The folder of the running recording's date/time file, which FFmpeg reads again every few frames. Null when the
    // recording has no date and time.
    private string? _recordingOverlayFolder;
    private readonly object _weatherFileLock = new();
    private string? _weatherFileWanted;
    private string? _weatherFileWritten;

    private void SetUpWeather()
    {
        _weather.Updated += () => Dispatcher.InvokeAsync(OnWeatherUpdated);
        _weather.Log += message => Dispatcher.InvokeAsync(() => AppendLog(message));
        // How often a recording can read the date/time file again, found out before recording starts
        if (FfmpegLocator.Find(_settings.FfmpegPath ?? "") is { } ffmpeg) _ = OverlayFilter.CheckReloadAsync(ffmpeg);
    }

    /// <summary>After any change on the Overlay card.</summary>
    private void OnWeatherSettingsChanged()
    {
        var overlay = _settings.Overlay;
        var weather = overlay.Timestamp.Weather;
        MaskPrivateNames(); // (a new place is masked in the log)
        bool on = overlay.Timestamp.Enabled && weather.IsOn && (overlay.BurnIntoRecordings || overlay.ShowOnLive);
        bool fetch = on && weather.NeedsWeather; // (the sun needs no internet)
        _weather.SetPlace(fetch ? weather.Latitude : null, fetch ? weather.Longitude : null);
        if (on && !_weatherOn && FfmpegLocator.Find(_settings.FfmpegPath ?? "") is { } ffmpeg)
            _ = OverlayFilter.CheckReloadAsync(ffmpeg); // how often a recording can read the weather again
        _weatherOn = on;
        UpdateWeatherStatus();
        UpdateRecordingWeather();
    }

    private void OnWeatherUpdated()
    {
        if (_closing) return;
        UpdateWeatherStatus();
        UpdateRecordingWeather();
    }

    private void UpdateWeatherStatus()
    {
        var timestamp = _settings.Overlay.Timestamp;
        var weather = timestamp.Weather;
        string text;
        if (!weather.Enabled) text = "";
        else if (!weather.HasPlace) text = "Find your place above to get its weather.";
        else if (!weather.ShowsAnything) text = "Choose what to show above.";
        else if (!timestamp.Enabled) text = "Turn on the date and time above: the weather is shown with it.";
        else if (!_settings.Overlay.BurnIntoRecordings && !_settings.Overlay.ShowOnLive)
            text = "The overlay is off for recordings and the live picture (below), so nothing is shown.";
        else
        {
            var line = weather.CurrentText(timestamp.TwelveHour);
            text = line != null ? $"Now: {line}" : "";
            if (weather.NeedsWeather)
            {
                if (WeatherService.Latest is { } reading && reading.IsFor(weather.Latitude!.Value, weather.Longitude!.Value))
                {
                    var updated = reading.FetchedUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
                    text += reading.IsRecent
                        ? $" (weather updated {updated})."
                        : $"{(text.Length > 0 ? ". " : "")}The weather is out of date (last updated {updated}), so it isn't shown.";
                    if (_weather.LastError is { } error) text += $" The last update didn't work: {error}.";
                }
                else if (_weather.LastError is { } error)
                {
                    text += $"{(text.Length > 0 ? ". " : "")}Couldn't get the weather: {error}. Trying again shortly.";
                }
                else
                {
                    text += $"{(text.Length > 0 ? ". " : "")}Getting the weather…";
                }
            }
            else if (text.Length > 0)
            {
                text += ".";
            }
        }
        WeatherStatusText.Text = text;
        WeatherStatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Every few seconds: the part of the day and the day's times change without new weather.</summary>
    private void WeatherTick()
    {
        if (!_settings.Overlay.Timestamp.Weather.Enabled) return;
        UpdateWeatherStatus();
        UpdateRecordingWeather();
    }

    /// <summary>
    /// Called when recording starts with the overlay: whether it reads the date/time file again (every few frames).
    /// It does whenever the date and time are in it, so the weather can come and go and change in it while recording
    /// (turned on after recording started, too). Returns how often, in frames (0 = never).
    /// </summary>
    private int PrepareRecordingClock(string ffmpeg)
    {
        _recordingOverlayFolder = null;
        lock (_weatherFileLock) _weatherFileWritten = null;
        if (!_settings.Overlay.Timestamp.IsShown) return 0;
        // Whether this FFmpeg's reload takes a number of frames (usually known since the app started; FFmpeg answers
        // in a moment). Unknown, it reads the file every frame, which works with every FFmpeg.
        try
        {
            Task.Run(() => OverlayFilter.CheckReloadAsync(ffmpeg)).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
            // Every frame, then.
        }
        return OverlayFilter.ReloadFrames(ffmpeg);
    }

    private void RecordingClockStarted(string overlayFolder) => _recordingOverlayFolder = overlayFolder;

    /// <summary>The running recording reads its date/time file again, so changes to it show within seconds.</summary>
    private bool RecordingReadsClock => _recorder != null && _recordingOverlayFolder != null;

    /// <summary>The date and time as set now, with the weather now (or no weather), into the running recording's
    /// date/time file.</summary>
    private void UpdateRecordingWeather()
    {
        if (_recorder == null || _recordingOverlayFolder is not { } folder) return;
        var timestamp = _settings.Overlay.Timestamp;
        var content = string.Join("\n", timestamp.FfmpegLines());
        lock (_weatherFileLock)
        {
            if (content == _weatherFileWanted && content == _weatherFileWritten) return;
            _weatherFileWanted = content;
        }
        _ = Task.Run(() =>
        {
            lock (_weatherFileLock)
            {
                var content = _weatherFileWanted;
                if (content == null || content == _weatherFileWritten) return;
                try
                {
                    OverlayFilter.WriteTimestampFile(folder, content.Split('\n'));
                    _weatherFileWritten = content;
                }
                catch (Exception ex)
                {
                    Dispatcher.InvokeAsync(() => AppendLog("Couldn't update the weather in the recording: " + ex.Message));
                }
            }
        });
    }

    private void WeatherFind_Click(object sender, RoutedEventArgs e) => _ = FindWeatherPlaceAsync();

    private void WeatherSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = FindWeatherPlaceAsync();
    }

    private async Task FindWeatherPlaceAsync()
    {
        var search = WeatherSearchBox.Text.Trim();
        if (search.Length < 2)
        {
            ShowWeatherSearchHint("Type a town, city or postal code first.");
            return;
        }

        _placeSearch?.Cancel();
        var cancel = _placeSearch = new CancellationTokenSource();
        WeatherFindButton.IsEnabled = false;
        ShowWeatherSearchHint("Looking…");
        try
        {
            var places = await WeatherService.FindPlacesAsync(search, cancel.Token);
            if (cancel != _placeSearch || _closing) return;
            _listingPlaces = true;
            WeatherPlacesCombo.ItemsSource = places;
            WeatherPlacesCombo.SelectedIndex = places.Count > 0 ? 0 : -1;
            _listingPlaces = false;
            WeatherPlacesCombo.Visibility = places.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (places.Count == 0)
            {
                ShowWeatherSearchHint($"Nothing found for \"{search}\". Try the town's name, or add the state or country after a comma.");
                return;
            }
            _settings.Overlay.Timestamp.Weather.SetPlace(places[0]);
            ShowWeatherSearchHint(places.Count > 1
                ? $"{places.Count} places found; the first is chosen. If it isn't the right one, choose it in the list."
                : "");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // A newer search
        }
        catch (Exception ex)
        {
            if (cancel == _placeSearch) ShowWeatherSearchHint($"Couldn't look for it: {WeatherService.Describe(ex)}.");
        }
        finally
        {
            if (cancel == _placeSearch) WeatherFindButton.IsEnabled = true;
        }
    }

    private void ShowWeatherSearchHint(string text)
    {
        WeatherSearchHint.Text = text;
        WeatherSearchHint.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WeatherPlacesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_listingPlaces || WeatherPlacesCombo.SelectedItem is not WeatherPlace place) return;
        _settings.Overlay.Timestamp.Weather.SetPlace(place);
        ShowWeatherSearchHint("");
    }

    private void WeatherLink_Click(object sender, RoutedEventArgs e)
    {
        var url = sender == GeoNamesLink ? WeatherService.GeoNamesUrl : WeatherService.OpenMeteoUrl;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* no browser */ }
        if (sender is Hyperlink) e.Handled = true;
    }
}
