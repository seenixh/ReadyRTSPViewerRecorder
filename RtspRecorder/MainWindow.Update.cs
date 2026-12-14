using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RtspRecorder.Services;

namespace RtspRecorder;

// Updates (Settings tab > Updates; the work is done by Services\UpdateManager.cs). A new version goes in by itself at a
// quiet moment: the app closes, its installer puts the new version in with no windows and starts it again, and it
// carries on with what it was doing, recording included (UpdateResume). It also goes in when the app is exited.
public partial class MainWindow : IUpdateHost
{
    private static TimeSpan IdleBeforeInstall => Updater.Quick ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(10);

    private readonly UpdateResume? _resume;   // what the app was doing before an update restarted it
    private readonly bool _restartedByUpdate; // started again by an update's installer (--after-update)
    private UpdateManager? _updates;
    private bool _closingForUpdate;
    private bool _sessionEnding;

    // ------------------------------------------------------------------ start

    private void StartUpdater()
    {
        _updates = new UpdateManager(_settings, this);
        UpdatesCardView.Attach(_updates, viewer: false);
        var outcome = _updates.Start(_restartedByUpdate);

        // Restarted by an update that a version before 1.10.0 started (it didn't note the version it was installing)
        if (outcome == UpdateRecord.Outcome.None && _resume != null && Releases.ParseVersion(_resume.To) is { } target)
        {
            AppendLog(Updater.CurrentVersion >= target
                ? $"Updated from version {_resume.From} to {Updater.CurrentVersionText}."
                : $"The update to version {_resume.To} didn't install; still version {Updater.CurrentVersionText}.");
        }
    }

    /// <summary>After an update restarted the app: carries on recording, previewing, etc.</summary>
    private void ResumeAfterUpdate(UpdateResume resume)
    {
        if (resume.Preview) StartPreview();
        if (resume.Recording)
        {
            if (GetStreamUrl(out _) != null) StartRecording();
        }
        if (resume.Viewer is "window" or "fullscreen") OpenViewer(resume.Viewer == "fullscreen");

        if (resume.Window == "tray" && _tray != null)
        {
            HideToTray(quiet: true);
            WindowState = WindowState.Normal; // for when it's opened from the tray
        }
        else if (resume.Manual)
        {
            // Download and install: back on the Updates card
            Tabs.SelectedItem = AdvancedTab;
            Dispatcher.InvokeAsync(() => UpdatesCardView.BringIntoView(), DispatcherPriority.Loaded);
        }
    }

    // ------------------------------------------------------------------ IUpdateHost

    /// <summary>
    /// Installing restarts the app, so it waits until nobody is using it: no viewer, web page or message open, no
    /// check of recordings running, no other copy of the app running, the PC not used for 10 minutes (unless the window
    /// is in the tray or minimized) and, while recording, the night (2 to 5 AM). After 3 days the night rule is dropped,
    /// after 7 the viewer, web page and checks, so an update can't wait for ever.
    /// </summary>
    bool IUpdateHost.IsQuietMoment(TimeSpan waited, out string? waitingFor)
    {
        if (_closing) return Waiting("the app to close", out waitingFor);
        if (UserActivity.AnyWindowBlocked()) return Waiting("a message to be closed", out waitingFor);
        if (_stopping || _pruneRunning || _webStarting) return Waiting("the app to finish what it's doing", out waitingFor);

        if (waited < TimeSpan.FromDays(7))
        {
            if (_viewer != null) return Waiting("the viewer to be closed", out waitingFor);
            if (_webServer?.InUse == true) return Waiting("nobody to be watching on the web page", out waitingFor);
            if (_detections.IsScanning) return Waiting("the check of recordings to finish", out waitingFor);
        }
        if (Updater.OtherCopiesRunning()) return Waiting("the other copies of the app to close", out waitingFor);

        var idle = UserActivity.IdleTime();
        if (_recorder != null)
        {
            if (idle < IdleBeforeInstall) return Waiting("the PC not to be in use for 10 minutes", out waitingFor);
            int hour = DateTime.Now.Hour;
            if ((hour < 2 || hour >= 5) && waited < TimeSpan.FromDays(3))
                return Waiting("the night (2 to 5 AM), as it's recording", out waitingFor);
        }
        else if (!_hiddenToTray && WindowState != WindowState.Minimized && idle < IdleBeforeInstall)
        {
            return Waiting("the PC not to be in use for 10 minutes", out waitingFor);
        }

        waitingFor = null;
        return true;
    }

    private static bool Waiting(string reason, out string? waitingFor)
    {
        waitingFor = reason;
        return false;
    }

    UpdateResume IUpdateHost.CaptureResume(bool manual) => new()
    {
        Recording = _recorder != null,
        Preview = _previewWanted,
        Window = _hiddenToTray ? "tray" : WindowState == WindowState.Minimized ? "minimized" : "normal",
        Viewer = _viewer == null ? "none" : _viewer.IsFullscreen ? "fullscreen" : "window",
        Manual = manual,
    };

    async void IUpdateHost.CloseForUpdate()
    {
        _closingForUpdate = true;
        // The installer waits for the app to close. Should anything keep it running, it ends anyway after 30 seconds.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Environment.Exit(0);
        });
        _exitRequested = true;
        if (_recorder != null) await StopRecordingAsync(); // finish the current file properly
        _closeAfterStop = true;
        Close();
    }

    void IUpdateHost.Notify(string title, string text)
    {
        AppendLog($"{title}: {text}");
        // (A copy with its own settings folder, as tests use, leaves the notifications to the log.)
        if (_tray is { Visible: true } && !Updater.SeparateCopy) _tray.ShowTip(title, text);
    }

    void IUpdateHost.Log(string line) => AppendLog(line);

    void IUpdateHost.ExitForTest() => ExitFromTray();

    /// <summary>For tests: draws the Updates card to a picture, as it is on the Settings tab.</summary>
    void IUpdateHost.RenderUpdatesCard(string file)
    {
        if (_hiddenToTray) ShowFromTray();
        Tabs.SelectedItem = AdvancedTab;
        Dispatcher.InvokeAsync(() =>
        {
            UpdatesCardView.BringIntoView();
            Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var card = UpdatesCardView;
                    double w = card.ActualWidth, h = card.ActualHeight;
                    var dpi = VisualTreeHelper.GetDpi(card);
                    var visual = new DrawingVisual();
                    using (var dc = visual.RenderOpen())
                    {
                        // (The window's backdrop isn't part of it: the theme's solid background stands in)
                        var back = TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));
                        dc.DrawRectangle(back, null, new Rect(0, 0, w, h));
                        dc.DrawRectangle(new VisualBrush(card), null, new Rect(0, 0, w, h));
                    }
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(w * dpi.DpiScaleX), (int)Math.Ceiling(h * dpi.DpiScaleY),
                        96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var stream = File.Create(file)) png.Save(stream);
                    AppendLog("Test: the Updates card was drawn to " + file);
                }
                catch (Exception ex)
                {
                    AppendLog("Test: the Updates card couldn't be drawn: " + ex.Message);
                }
            }, DispatcherPriority.ApplicationIdle);
        }, DispatcherPriority.Loaded);
    }

    // ------------------------------------------------------------------ closing

    /// <summary>As the app closes: an update that's ready goes in now (not while Windows shuts down).</summary>
    private void UpdateAtExit()
    {
        if (_updates == null) return;
        if (_closingForUpdate || _sessionEnding) _updates.Stop();
        else _updates.InstallAtExit();
    }

    /// <summary>Where updating stands, for the web page.</summary>
    private string UpdateStatusLine => _updates?.StatusLine ?? "";
}
