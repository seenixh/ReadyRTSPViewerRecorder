using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;

namespace RtspRecorder;

// Keeping space free, keeping only activity, alerts, and the areas detection ignores.
public partial class MainWindow
{
    /// <summary>Below this much free space the drive counts as almost full (shown in red, and alerted).</summary>
    private const long LowDisk = 2 * DiskSpace.GB;

    private bool _spaceCheckRunning;
    private bool _diskLow;            // shown, and told to the web page
    private bool _diskLowAlerted;     // alerted once until there's room again

    private readonly SemaphoreSlim _trimGate = new(1, 1);
    private readonly HashSet<string> _trimming = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _trimTries = new(StringComparer.OrdinalIgnoreCase);

    private readonly AlertSender _alerts = new();

    /// <summary>The tray icon is there when closing to the tray, and for Windows notifications.</summary>
    private bool TrayWanted => _settings.CloseToTray || _settings.Alerts.Windows;

    private void LoadActivitySettingsIntoUi()
    {
        KeepFreeCheck.IsChecked = _settings.KeepFreeEnabled;
        KeepFreeBox.Text = _settings.KeepFreeGb.ToString(CultureInfo.CurrentCulture);
        KeepActivityCheck.IsChecked = _settings.KeepOnlyActivity;
        KeepActivityPaddingBox.Text = _settings.KeepActivityPadding.ToString(CultureInfo.CurrentCulture);

        var a = _settings.Alerts;
        if (!AlertSettings.IsValidTopic(a.NtfyTopic))
        {
            a.NtfyTopic = AlertSettings.NewTopic();
            _settings.Save();
        }
        AlertWindowsCheck.IsChecked = a.Windows;
        AlertPhoneCheck.IsChecked = a.Phone;
        AlertPeopleCheck.IsChecked = a.People;
        AlertVehiclesCheck.IsChecked = a.Vehicles;
        AlertAnimalsCheck.IsChecked = a.Animals;
        AlertQuietBox.Text = a.QuietMinutes.ToString(CultureInfo.CurrentCulture);
        AlertTopicBox.Text = a.NtfyTopic;
        AlertServerBox.Text = a.NtfyServer;
        AlertTokenBox.Password = a.NtfyToken;
        AlertPictureCheck.IsChecked = a.SendPicture;
        UpdateKeepFreeHint();
        UpdateKeepActivityHint();
        UpdateAlertUi();
        UpdateIgnoreAreasUi();
    }

    // ------------------------------------------------------------------ keeping space free

    private static int? ParseWhole(string text, int min, int max) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var v) && v >= min && v <= max ? v : null;

    private void KeepFreeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _settingCheckQuietly) return;
        if (KeepFreeCheck.IsChecked == true)
        {
            if (ParseWhole(KeepFreeBox.Text, 1, 100_000) is not { } gb)
            {
                SetCheckQuietly(KeepFreeCheck, false);
                ShowError("Enter how many GB to keep free (1 or more) first.");
                return;
            }
            _settings.KeepFreeEnabled = true;
            _settings.KeepFreeGb = gb;
            _settings.Save();
            AppendLog($"Keeping {gb} GB free: the oldest recordings are deleted when there's less.");
            _ = RunSpaceCheckAsync(announce: true);
        }
        else
        {
            _settings.KeepFreeEnabled = false;
            _settings.Save();
            AppendLog("No longer deleting recordings to keep space free.");
            _ = RunSpaceCheckAsync(announce: false);
        }
        UpdateKeepFreeHint();
    }

    private void KeepFreeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyKeepFreeGb();

    private void KeepFreeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyKeepFreeGb();
    }

    private void ApplyKeepFreeGb()
    {
        if (ParseWhole(KeepFreeBox.Text, 1, 100_000) is not { } gb)
        {
            KeepFreeBox.Text = _settings.KeepFreeGb.ToString(CultureInfo.CurrentCulture);
            return;
        }
        if (gb == _settings.KeepFreeGb) return;
        _settings.KeepFreeGb = gb;
        _settings.Save();
        UpdateKeepFreeHint();
        if (_settings.KeepFreeEnabled)
        {
            AppendLog($"Keeping {gb} GB free now.");
            _ = RunSpaceCheckAsync(announce: true);
        }
    }

    private void UpdateKeepFreeHint()
    {
        int gb = ParseWhole(KeepFreeBox.Text, 1, 100_000) ?? _settings.KeepFreeGb;
        var drive = DiskSpace.DriveName(RecordingsFolder);
        KeepFreeHint.Text = KeepFreeCheck.IsChecked == true
            ? $"On: whenever {(drive.Length > 0 ? drive : "the drive")} has less than {gb} GB free, the oldest recordings in the folder above are deleted, without asking, until there's {gb} GB free again (checked every minute). The recording being made is never deleted."
            : "When on, the oldest recordings are deleted automatically when the drive runs short of space, so recording never stops because the drive is full. The same files as above are deleted, and only those.";
    }

    /// <summary>
    /// Deletes the oldest recordings while the drive has less free space than chosen, and warns when it's almost full.
    /// </summary>
    private async Task RunSpaceCheckAsync(bool announce)
    {
        if (_spaceCheckRunning) return;
        _spaceCheckRunning = true;
        try
        {
            var folder = RecordingsFolder;
            var free = await Task.Run(() => DiskSpace.FreeBytes(folder));
            if (free is not { } bytes)
            {
                UpdateDiskWarning(null, false);
                return;
            }

            bool shortOfTarget = false;
            if (_settings.KeepFreeEnabled)
            {
                long target = _settings.KeepFreeGb * DiskSpace.GB;
                if (bytes < target)
                {
                    var keep = FilesToKeep().ToList();
                    var result = await Task.Run(() =>
                        RecordingPruner.Delete(RecordingPruner.FindOldestForSpace(folder, target - bytes, keep)));
                    if (result.Deleted > 0 || result.Failed > 0)
                    {
                        AppendLog($"Deleted the {result.Deleted} oldest recording(s) to keep {_settings.KeepFreeGb} GB free, freeing {Format.Bytes(result.BytesFreed)}." +
                                  (result.Failed > 0 ? $" {result.Failed} couldn't be deleted (open in another program?) and will be tried again." : ""));
                        ForgetDeleted(result.DeletedPaths);
                    }
                    bytes = await Task.Run(() => DiskSpace.FreeBytes(folder)) ?? bytes;
                    shortOfTarget = bytes < target;
                }
                else if (announce)
                {
                    AppendLog($"{Format.Bytes(bytes)} free: no recordings need deleting.");
                }
            }
            UpdateDiskWarning(bytes, shortOfTarget);
        }
        catch (Exception ex)
        {
            AppendLog("Couldn't check the free space: " + ex.Message);
        }
        finally
        {
            _spaceCheckRunning = false;
        }
    }

    /// <summary>Shows (and, while recording, alerts) when the drive is almost full.</summary>
    private void UpdateDiskWarning(long? free, bool shortOfTarget)
    {
        string? text = null;
        bool almostFull = free is { } bytes && bytes < LowDisk;
        if (free is { } f && (almostFull || shortOfTarget))
        {
            text = f < LowDisk
                ? $"The recordings drive is almost full ({Format.Bytes(f)} free). Recording stops when it's full."
                : $"Only {Format.Bytes(f)} free, less than the {_settings.KeepFreeGb} GB to keep free, and there are no more recordings to delete.";
            if (!_settings.KeepFreeEnabled) text += " Free some space, or turn on deleting the oldest recordings (Settings, Delete old recordings).";
        }
        _diskLow = text != null;
        DiskWarningText.Text = text ?? "";
        DiskWarningText.Visibility = text != null ? Visibility.Visible : Visibility.Collapsed;

        if (text != null && !_diskLowAlerted && _recorder != null)
        {
            _diskLowAlerted = true;
            AppendLog(text);
            SendAlert("disk", almostFull ? "The recordings drive is almost full" : "Less free space than chosen", text, "warning", warning: true);
        }
        // Alerted again only once there was room in between.
        if (free is { } room && room > LowDisk + DiskSpace.GB && !shortOfTarget) _diskLowAlerted = false;
    }

    /// <summary>Takes deleted recordings out of the lists and the viewer's timeline.</summary>
    private void ForgetDeleted(IEnumerable<string> paths)
    {
        var deleted = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (deleted.Count == 0) return;
        foreach (var path in deleted) _detections.Forget(path);
        for (int i = _files.Count - 1; i >= 0; i--)
            if (deleted.Contains(_files[i].Path)) _files.RemoveAt(i);
        if (_sessionFiles.RemoveAll(f => deleted.Contains(f.Path)) > 0) RaiseStreamStateChanged();
        NoFilesText.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _webChanges++;
        UpdateFreeSpace();
    }

    private void SetCheckQuietly(System.Windows.Controls.CheckBox box, bool value)
    {
        _settingCheckQuietly = true;
        try { box.IsChecked = value; }
        finally { _settingCheckQuietly = false; }
    }

    // ------------------------------------------------------------------ keeping only activity

    private void KeepActivityCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _settingCheckQuietly) return;
        _settings.KeepOnlyActivity = KeepActivityCheck.IsChecked == true;
        if (ParseWhole(KeepActivityPaddingBox.Text, 3, 300) is { } padding) _settings.KeepActivityPadding = padding;
        _settings.Save();
        AppendLog(_settings.KeepOnlyActivity
            ? $"Keep only activity: on. Finished recordings keep only the parts where something was found, with {_settings.KeepActivityPadding} s before and after."
            : "Keep only activity: off. Recordings are kept whole.");
        UpdateKeepActivityHint();
    }

    private void KeepActivityPaddingBox_LostFocus(object sender, RoutedEventArgs e) => ApplyKeepActivityPadding();

    private void KeepActivityPaddingBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyKeepActivityPadding();
    }

    private void ApplyKeepActivityPadding()
    {
        if (ParseWhole(KeepActivityPaddingBox.Text, 3, 300) is not { } padding)
        {
            KeepActivityPaddingBox.Text = _settings.KeepActivityPadding.ToString(CultureInfo.CurrentCulture);
            return;
        }
        if (padding == _settings.KeepActivityPadding) return;
        _settings.KeepActivityPadding = padding;
        _settings.Save();
        UpdateKeepActivityHint();
    }

    private void UpdateKeepActivityHint()
    {
        int padding = ParseWhole(KeepActivityPaddingBox.Text, 3, 300) ?? _settings.KeepActivityPadding;
        if (KeepActivityCheck.IsChecked != true)
        {
            KeepActivityHint.Text =
                "When on, each recording file is still recorded whole and checked for people, vehicles and animals as it's recorded. " +
                "Once a file is finished, only the parts where something was found are kept (each as a file of its own, with a little " +
                "before and after), and the rest is deleted, without asking. A file where nothing was found is deleted. Anything " +
                "detection misses is gone for good, so recording everything (this off) is the safer choice.";
        }
        else if (!_settings.Detection.Enabled)
        {
            KeepActivityHint.Text = "Detection is off (Settings, Detection), so nothing is checked and every recording is kept whole.";
        }
        else
        {
            KeepActivityHint.Text =
                $"On: once a file is finished and checked, only the parts with {KindsShown()} are kept, with {padding} seconds before " +
                "and after each; the rest is deleted, without asking. Areas to ignore count as nothing found. A file that wasn't " +
                "checked to the end (for example the app was closed while recording) is kept whole.";
        }
    }

    /// <summary>"people, vehicles or animals": the kinds ticked in Settings, Detection.</summary>
    private string KindsShown()
    {
        var d = _settings.Detection;
        var kinds = new List<string>();
        if (d.People) kinds.Add("people");
        if (d.Vehicles) kinds.Add("vehicles");
        if (d.Animals) kinds.Add("animals");
        return kinds.Count switch
        {
            0 => "nothing ticked (so nothing is kept)",
            1 => kinds[0],
            _ => string.Join(", ", kinds.Take(kinds.Count - 1)) + " or " + kinds[^1],
        };
    }

    /// <summary>A recording was checked as far as it goes: one checked to the end while recording may be cut down.</summary>
    private void OnDetectionFinished(DetectionFinished f)
    {
        if (!f.Live || !f.Complete || !_settings.KeepOnlyActivity || !_settings.Detection.Enabled) return;
        if (_activeFile != null && string.Equals(_activeFile.Path, f.Path, StringComparison.OrdinalIgnoreCase)) return;
        _ = TrimAsync(f.Path);
    }

    private async Task TrimAsync(string path)
    {
        if (!_trimming.Add(path)) return;
        await _trimGate.WaitAsync();
        try
        {
            if (!_settings.KeepOnlyActivity || !File.Exists(path) || FfmpegPath is not { } ffmpeg) return;
            var name = Path.GetFileName(path);
            var relevant = (_detections.EventsFor(path) ?? []).Where(e => _settings.Detection.Shows(e.Category)).ToList();
            double padding = _settings.KeepActivityPadding;
            var result = await Task.Run(() => ActivityTrimmer.TrimAsync(ffmpeg, path, relevant, padding, CancellationToken.None));

            if (result.Error != null)
            {
                int tries = _trimTries.GetValueOrDefault(path) + 1;
                _trimTries[path] = tries;
                bool again = result.InUse && tries < 6;
                AppendLog($"Keep only activity: {name} is kept whole for now. {result.Error}" +
                          (again ? " Trying again in 2 minutes." : ""));
                if (again) _ = TrimAgainLaterAsync(path);
                return;
            }
            _trimTries.Remove(path);
            if (!result.Changed)
            {
                AppendLog($"Keep only activity: kept {name} whole (only {Format.Duration(TimeSpan.FromSeconds(result.Seconds - result.KeptSeconds))} of it had nothing found, too little to cut).");
                return;
            }

            ReplaceRecording(path, result.Pieces);
            AppendLog(result.Pieces.Count == 0
                ? $"Keep only activity: deleted {name}, nothing was found in it ({Format.Bytes(result.BytesFreed)} freed)."
                : $"Keep only activity: kept {result.Pieces.Count} part(s) of {name} ({Format.Duration(TimeSpan.FromSeconds(result.KeptSeconds))} " +
                  $"of {Format.Duration(TimeSpan.FromSeconds(result.Seconds))}), {Format.Bytes(result.BytesFreed)} freed.");
            UpdateFreeSpace();
        }
        catch (Exception ex)
        {
            AppendLog($"Keep only activity: {Path.GetFileName(path)}: {ex.Message}");
        }
        finally
        {
            _trimGate.Release();
            _trimming.Remove(path);
        }
    }

    private async Task TrimAgainLaterAsync(string path)
    {
        await Task.Delay(TimeSpan.FromMinutes(2));
        if (!_closing) await TrimAsync(path);
    }

    /// <summary>Puts the parts kept in the place of the recording they came from (lists, timeline, web page).</summary>
    private void ReplaceRecording(string path, IReadOnlyList<ActivityTrimmer.Piece> pieces)
    {
        _detections.Forget(path);
        var files = pieces.Select(p => new RecordingFile(p.Path, p.Start)
        {
            Ended = p.Start + TimeSpan.FromSeconds(p.Seconds),
            Size = p.Size,
        }).ToList();
        foreach (var f in files) _detections.Forget(f.Path);

        int listed = IndexOfPath(_files, path);
        if (listed >= 0)
        {
            _files.RemoveAt(listed);
            foreach (var f in files) _files.Insert(listed, f); // newest first
        }
        int inSession = _sessionFiles.FindIndex(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        if (inSession >= 0)
        {
            _sessionFiles.RemoveAt(inSession);
            _sessionFiles.InsertRange(inSession, files); // oldest first
        }
        foreach (var f in files) f.DetectionSummary = DetectionSummaryFor(f.Path);
        NoFilesText.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RaiseStreamStateChanged();
        DetectionsChanged?.Invoke(path);
        foreach (var f in files) DetectionsChanged?.Invoke(f.Path);
    }

    private static int IndexOfPath(IList<RecordingFile> list, string path)
    {
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Parts of cuts that never finished (the app was closed meanwhile), left in the recordings folder.</summary>
    private static void DeleteLeftoverParts(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("~*.part"))
            {
                if (DateTime.Now - file.LastWriteTime < TimeSpan.FromHours(1)) continue;
                try { file.Delete(); } catch { /* next time */ }
            }
        }
        catch
        {
            // Folder not readable.
        }
    }

    // ------------------------------------------------------------------ alerts

    private void AlertSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        SaveAlertSettingsFromUi();
    }

    private void AlertText_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_uiReady) SaveAlertSettingsFromUi();
    }

    private void AlertText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _uiReady) SaveAlertSettingsFromUi();
    }

    private void SaveAlertSettingsFromUi()
    {
        var a = _settings.Alerts;
        bool wasWindows = a.Windows, wasPhone = a.Phone;
        a.Windows = AlertWindowsCheck.IsChecked == true;
        a.Phone = AlertPhoneCheck.IsChecked == true;
        a.People = AlertPeopleCheck.IsChecked == true;
        a.Vehicles = AlertVehiclesCheck.IsChecked == true;
        a.Animals = AlertAnimalsCheck.IsChecked == true;
        a.SendPicture = AlertPictureCheck.IsChecked == true;
        if (ParseWhole(AlertQuietBox.Text, 0, 1440) is { } quiet) a.QuietMinutes = quiet;
        else AlertQuietBox.Text = a.QuietMinutes.ToString(CultureInfo.CurrentCulture);

        var topic = AlertTopicBox.Text.Trim();
        if (AlertSettings.IsValidTopic(topic)) a.NtfyTopic = topic;
        else AlertTopicBox.Text = a.NtfyTopic;
        var server = AlertServerBox.Text.Trim();
        a.NtfyServer = server.Length == 0 ? AlertSettings.DefaultServer : server;
        a.NtfyToken = AlertTokenBox.Password;
        _settings.Save();

        if (a.Windows != wasWindows) AppendLog($"Windows notifications for alerts: {(a.Windows ? "on" : "off")}.");
        if (a.Phone != wasPhone) AppendLog($"Phone alerts (ntfy): {(a.Phone ? "on" : "off")}.");
        if (_tray != null) _tray.Visible = TrayWanted || _hiddenToTray;
        UpdateAlertUi();
    }

    private void UpdateAlertUi()
    {
        var a = _settings.Alerts;
        PhonePanel.IsEnabled = a.Phone;
        AlertTestButton.IsEnabled = a.Any;
        var problem = a.Phone ? AlertSender.Address(a).Problem : null;
        if (problem != null) AlertStatusText.Text = problem;
        else if (AlertStatusText.Text.StartsWith("The ", StringComparison.Ordinal)) AlertStatusText.Text = "";

        AlertHint.Text = !a.Any
            ? "Alerts come while recording, with detection on, when something new starts moving (not when a check of older recordings finds something). A drive running out of space is alerted too."
            : !_settings.Detection.Enabled
                ? "Detection is off (above), so there's nothing to alert about. A drive running out of space is still alerted."
                : !a.People && !a.Vehicles && !a.Animals
                    ? "Nothing is ticked under Alert me about. A drive running out of space is still alerted."
                    : "Alerts come while recording, when something new starts moving. A drive running out of space is alerted too.";
    }

    private void NewAlertTopic_Click(object sender, RoutedEventArgs e)
    {
        AlertTopicBox.Text = AlertSettings.NewTopic();
        SaveAlertSettingsFromUi();
        AlertStatusText.Text = "New topic: subscribe to it in the ntfy app on your phone (the old one gets nothing more).";
    }

    private void CopyAlertTopic_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(AlertTopicBox.Text.Trim());
            AlertStatusText.Text = "Topic copied.";
        }
        catch (Exception ex)
        {
            AlertStatusText.Text = "Couldn't copy: " + ex.Message;
        }
    }

    private async void AlertTest_Click(object sender, RoutedEventArgs e)
    {
        SaveAlertSettingsFromUi();
        var a = _settings.Alerts;
        if (!a.Any)
        {
            AlertStatusText.Text = "Tick a Windows notification or phone alerts first.";
            return;
        }
        if (a.Windows) ShowWindowsAlert("Test alert", "Alerts from Ready RTSP Viewer/Recorder look like this.", null);
        if (!a.Phone)
        {
            AlertStatusText.Text = "Sent a Windows notification.";
            return;
        }

        AlertTestButton.IsEnabled = false;
        AlertStatusText.Text = "Sending a test alert to your phone…";
        try
        {
            byte[]? picture = null;
            if (a.SendPicture && FfmpegPath is { } ffmpeg)
            {
                var newest = _files.FirstOrDefault(f => !f.IsActive && File.Exists(f.Path));
                if (newest != null) picture = await Thumbnails.MakeAsync(ffmpeg, newest.Path, 2, null, Thumbnails.AlertWidth, CancellationToken.None);
            }
            var error = await _alerts.SendPhoneAsync(a, "Test alert",
                $"Alerts from {FilePrefix} (Ready RTSP Viewer/Recorder) will look like this.", "white_check_mark", picture);
            AlertStatusText.Text = error ?? "Sent. It should be on your phone in a few seconds. If it isn't, check that the ntfy app is subscribed to the topic.";
            AppendLog(error == null ? "Sent a test alert to the phone." : "Couldn't send the test alert: " + error);
        }
        catch (Exception ex)
        {
            AlertStatusText.Text = "Couldn't send it: " + ex.Message;
        }
        finally
        {
            AlertTestButton.IsEnabled = a.Any;
        }
    }

    /// <summary>Something new was found in the recording being made.</summary>
    private void OnFound(string path, DetectedEvent e)
    {
        var a = _settings.Alerts;
        if (!a.Any || !a.Wants(e.Category) || !_settings.Detection.Shows(e.Category)) return;
        if (!_alerts.Due(e.Category.ToString(), TimeSpan.FromMinutes(a.QuietMinutes))) return;

        var start = RecordingFile.TimeFromName(Path.GetFileName(path))
                    ?? _sessionFiles.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))?.Started
                    ?? DateTime.Now;
        var when = start + TimeSpan.FromSeconds(e.Start);
        string what = e.Category switch
        {
            DetectionCategory.Person => "Person",
            DetectionCategory.Vehicle => "Vehicle",
            _ => "Animal",
        };
        var title = $"{what} seen at {when:HH:mm:ss}";
        AppendLog("Alert: " + title + ".");
        if (a.Windows) ShowWindowsAlert(title, $"{FilePrefix}: click to watch it in the viewer.", () => WatchInViewer(when));
        if (a.Phone) _ = SendPhoneAlertAsync(title, $"Seen by {FilePrefix} at {when:HH:mm:ss}.", AlertSender.TagsFor(e.Category), path, e);
    }

    /// <summary>An alert that isn't about something found (the drive filling up): to every way alerts are sent.</summary>
    private void SendAlert(string kind, string title, string text, string tags, bool warning = false)
    {
        var a = _settings.Alerts;
        if (!a.Any || !_alerts.Due(kind, TimeSpan.FromMinutes(30))) return;
        if (a.Windows) ShowWindowsAlert(title, text, null, warning);
        if (a.Phone) _ = SendPhoneAlertAsync(title, text, tags, null, null);
    }

    // ------------------------------------------------------------------ recording that isn't

    private readonly KeepAwake _keepAwake = new("Ready RTSP Viewer/Recorder is recording.");
    private readonly RecordingWatch _recordingWatch = new();
    private bool _stoppedAlerted; // told about this time nothing is being recorded

    /// <summary>The PC doesn't go to sleep by itself while recording.</summary>
    private void KeepPcAwake(bool recording)
    {
        if (!_keepAwake.Set(recording) && recording)
            AppendLog("Windows wouldn't keep the PC awake for the recording: it stops if the PC goes to sleep.", LogKind.Warning);
    }

    private void StartWatchingRecording()
    {
        _recordingWatch.Start(Environment.TickCount64, DateTime.Now);
        _stoppedAlerted = false;
    }

    /// <summary>Every second: tells (in the log and by an alert) when nothing is being recorded, and when it is again.</summary>
    private void WatchRecording()
    {
        if (_recorder == null || _stopping) return;
        var since = _recordingWatch.Since;
        var change = _recordingWatch.Check(Environment.TickCount64, DateTime.Now, _activeFile?.Path, _activeFile?.Size ?? 0);
        if (_recordingWatch.Paused is { } pause)
            AppendLog($"The app was paused for {Format.Duration(pause)}, most likely because the PC was asleep: nothing was recorded then.", LogKind.Warning);

        if (change == RecordingWatch.Change.Stopped)
        {
            AppendLog("Nothing is being recorded. " + StoppedText(), LogKind.Warning);
            RecorderErrorText.Text = StoppedText();
            RecorderErrorText.Visibility = Visibility.Visible;
        }
        else if (change == RecordingWatch.Change.Back)
        {
            var text = $"Nothing was recorded from {ClockText(since)} to {ClockText(DateTime.Now)}.";
            AppendLog("Recording again. " + text, LogKind.Info);
            RecorderErrorText.Visibility = Visibility.Collapsed;
            if (_stoppedAlerted)
            {
                var alerts = _settings.Alerts;
                if (alerts.Windows) ShowWindowsAlert("Recording again", text, null);
                if (alerts.Phone) _ = SendPhoneAlertAsync("Recording again", $"{FilePrefix}: {text}", "white_check_mark", null, null);
            }
            _stoppedAlerted = false;
        }

        // At most one of these in half an hour (a camera that comes and goes), but one that stays away is always told about.
        var a = _settings.Alerts;
        if (!_recordingWatch.Down || _stoppedAlerted || !a.Any || !_alerts.Due("recording", TimeSpan.FromMinutes(30))) return;
        _stoppedAlerted = true;
        if (a.Windows) ShowWindowsAlert("Nothing is being recorded", StoppedText(), null, warning: true);
        if (a.Phone) _ = TellPhoneRecordingStoppedAsync();
    }

    /// <summary>What took the camera away is often the network, which the alert needs too: tried until it's sent or it's over.</summary>
    private async Task TellPhoneRecordingStoppedAsync()
    {
        var outage = _recordingWatch.Since;
        for (int minutes = 1; ; minutes = Math.Min(15, minutes * 2))
        {
            if (await SendPhoneAlertAsync("Nothing is being recorded", $"{FilePrefix}: {StoppedText()}", "warning", null, null)) return;
            await Task.Delay(TimeSpan.FromMinutes(minutes));
            if (_closing || _recorder == null || !_recordingWatch.Down || _recordingWatch.Since != outage || !_settings.Alerts.Phone) return;
        }
    }

    private string StoppedText()
    {
        var text = $"Nothing has been recorded since {ClockText(_recordingWatch.Since)}. ";
        if (_recorder?.LastCause is { } cause) text += cause + " ";
        return text + (_recorder?.State == RecorderState.Idle
            ? "Stop the recording in the app and start it again."
            : "The app keeps trying.");
    }

    private static string ClockText(DateTime time) =>
        (time.Date == DateTime.Today ? "" : time.ToString("ddd d MMM ")) + time.ToString("HH:mm:ss");

    private void ShowWindowsAlert(string title, string text, Action? onClick, bool warning = false)
    {
        if (_tray == null) return;
        _tray.Visible = true; // a notification needs the icon
        _tray.ShowTip(title, text, onClick, warning);
    }

    /// <summary>True when it was sent (if not, the log says why).</summary>
    private async Task<bool> SendPhoneAlertAsync(string title, string message, string tags, string? path, DetectedEvent? e)
    {
        var a = _settings.Alerts;
        byte[]? picture = null;
        if (a.SendPicture && path != null && e != null && FfmpegPath is { } ffmpeg)
        {
            try
            {
                picture = await Thumbnails.MakeAsync(ffmpeg, path, Thumbnails.TimeOf(e), Thumbnails.BoxOf(e), Thumbnails.AlertWidth, CancellationToken.None);
            }
            catch (Exception ex)
            {
                AppendLog("Couldn't make the alert's picture: " + ex.Message);
            }
        }
        var error = await _alerts.SendPhoneAsync(a, title, message, tags, picture);
        if (error != null) AppendLog("Couldn't send the phone alert: " + error);
        return error == null;
    }

    /// <summary>Opens the viewer at a moment (a Windows notification was clicked).</summary>
    private void WatchInViewer(DateTime moment)
    {
        OpenViewer();
        _viewer?.Watch(moment);
    }

    // ------------------------------------------------------------------ areas to ignore

    private async void ChooseIgnoreAreas_Click(object sender, RoutedEventArgs e)
    {
        ChooseIgnoreButton.IsEnabled = false;
        IgnoreAreasText.Text = "Getting a picture from the camera…";
        BitmapSource? picture;
        try
        {
            picture = await PictureForCloseUpAsync();
        }
        finally
        {
            ChooseIgnoreButton.IsEnabled = true;
            UpdateIgnoreAreasUi();
        }
        if (picture == null)
        {
            ShowError("There's no picture to choose on yet. Record for a few seconds (or click Connect), then try again.");
            return;
        }

        var dialog = new IgnoreAreasDialog(picture, _settings.Detection.IgnoreAreas) { Owner = DialogOwner };
        if (dialog.ShowDialog() == true) SetIgnoreAreas(dialog.Areas);
    }

    private void RemoveIgnoreAreas_Click(object sender, RoutedEventArgs e) => SetIgnoreAreas([]);

    private void SetIgnoreAreas(List<NormBox> areas)
    {
        _settings.Detection.IgnoreAreas = areas;
        _settings.Save();
        _detections.Options = DetectionOptionsNow();
        AppendLog(areas.Count == 0
            ? "Detection: no areas to ignore."
            : $"Detection: ignoring {areas.Count} area(s) of the picture.");
        UpdateIgnoreAreasUi();
        // What's shown changes straight away (the marks found there are hidden, not deleted).
        RefreshDetectionSummaries();
        foreach (var f in _sessionFiles) DetectionsChanged?.Invoke(f.Path);
        _webChanges++;
    }

    private void UpdateIgnoreAreasUi()
    {
        int n = _settings.Detection.IgnoreAreas.Count;
        IgnoreAreasText.Text = n switch
        {
            0 => "None: things are marked anywhere in the picture.",
            1 => "1 area of the picture is ignored.",
            _ => $"{n} areas of the picture are ignored.",
        };
        ChooseIgnoreButton.Content = n > 0 ? "Change areas…" : "Choose areas…";
        RemoveIgnoreButton.IsEnabled = n > 0;
    }
}
