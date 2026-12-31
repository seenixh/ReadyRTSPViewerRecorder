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

    // The overlay's texts for the running recording (small files, which FFmpeg reads again every few frames)
    private static string RecordingOverlayFolder => System.IO.Path.Combine(AppSettings.SettingsFolder, "overlay");
    private int _recordingReload = 1;
    private readonly object _recordingTextsLock = new();
    private string? _recordingTextsWanted;
    private string? _recordingTextsWritten;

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
        MaskPrivateNames(); // (a new place, or broker, is masked in the log)
        bool on = overlay.Timestamp.Enabled && weather.IsOn && (overlay.BurnIntoRecordings || overlay.ShowOnLive);
        SetSensors(on);
        if (on && !_weatherOn && FfmpegLocator.Find(_settings.FfmpegPath ?? "") is { } ffmpeg)
            _ = OverlayFilter.CheckReloadAsync(ffmpeg); // how often a recording can read the weather again
        _weatherOn = on;
        SetWeatherPlace();
        UpdateWeatherStatus();
        _ = UpdateRecordingTextsAsync();
    }

    /// <summary>The place to get the weather for: only while something shown comes from Open-Meteo (the sun, and your
    /// own sensors' values, need no internet).</summary>
    private void SetWeatherPlace()
    {
        var weather = _settings.Overlay.Timestamp.Weather;
        bool fetch = _weatherOn && weather.NeedsWeather;
        _weather.SetPlace(fetch ? weather.Latitude : null, fetch ? weather.Longitude : null);
    }

    private void OnWeatherUpdated()
    {
        if (_closing) return;
        UpdateWeatherStatus();
        _ = UpdateRecordingTextsAsync();
    }

    private void UpdateWeatherStatus()
    {
        var timestamp = _settings.Overlay.Timestamp;
        var weather = timestamp.Weather;
        string text;
        if (!weather.Enabled) text = "";
        else if (!weather.HasPlace && !weather.ShowsOwnTemperature && !weather.ShowsOwnHumidity) text = "Find your place above to get its weather.";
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
            if (!weather.HasPlace && weather.NeedsPlace)
                text += $"{(text.Length > 0 ? " " : "")}For the rest of what's chosen, find your place above.";
        }
        WeatherStatusText.Text = text;
        WeatherStatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Every few seconds: the part of the day and the day's times change without new weather.</summary>
    private void WeatherTick()
    {
        if (!_settings.Overlay.Timestamp.Weather.Enabled) return;
        SetWeatherPlace(); // (a sensor may have gone quiet)
        UpdateSensorStatus();
        UpdateWeatherStatus();
        _ = UpdateRecordingTextsAsync();
    }

    /// <summary>Called when recording starts: how often FFmpeg is to read the overlay's texts again.</summary>
    private void PrepareRecordingOverlay(string ffmpeg)
    {
        lock (_recordingTextsLock) _recordingTextsWritten = null;
        // Whether this FFmpeg's reload takes a number of frames (usually known since the app started; FFmpeg answers
        // in a moment). Unknown, it reads the files every frame, which works with every FFmpeg.
        try
        {
            Task.Run(() => OverlayFilter.CheckReloadAsync(ffmpeg)).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
            // Every frame, then.
        }
        _recordingReload = OverlayFilter.ReloadFrames(ffmpeg);
    }

    /// <summary>How the running recording is to draw the overlay, as it's set now.</summary>
    private OverlayDrawing DrawRecordingOverlay() =>
        OverlayFilter.Draw(_settings.Overlay, RecordingOverlayFolder, _recordingReload, PictureHeight());

    /// <summary>A moment after the last change on the Overlay card: the running recording gets it too.</summary>
    private async Task UpdateRecordingOverlayAsync()
    {
        if (_recorder is not { } recorder || _stopping) return;
        if (!await UpdateRecordingTextsAsync()) return; // (without the texts' files FFmpeg wouldn't start again)
        if (ReferenceEquals(recorder, _recorder) && !_stopping) recorder.ChangeOverlay(DrawRecordingOverlay());
    }

    /// <summary>
    /// The date and time (with the weather now, or none) and the text as set now, into the running recording's files.
    /// False when that didn't work.
    /// </summary>
    private Task<bool> UpdateRecordingTextsAsync()
    {
        if (_recorder == null) return Task.FromResult(true);
        var (clock, text) = OverlayFilter.Texts(_settings.Overlay);
        var content = string.Join("\n", clock) + "\0" + string.Join("\n", text);
        lock (_recordingTextsLock)
        {
            if (content == _recordingTextsWanted && content == _recordingTextsWritten) return Task.FromResult(true);
            _recordingTextsWanted = content;
        }
        return Task.Run(() =>
        {
            lock (_recordingTextsLock)
            {
                if (content != _recordingTextsWanted || content == _recordingTextsWritten) return true; // (a newer one is on its way)
                try
                {
                    OverlayFilter.WriteTexts(RecordingOverlayFolder, clock, text);
                    _recordingTextsWritten = content;
                    return true;
                }
                catch (Exception ex)
                {
                    Dispatcher.InvokeAsync(() => AppendLog("Couldn't update the overlay's text in the recording: " + ex.Message));
                    return false;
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
