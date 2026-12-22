using System.Windows;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using RtspRecorder.Services.Onvif;

namespace RtspRecorder;

// Finding cameras on the network, and moving the one that's being watched (ONVIF).
public partial class MainWindow
{
    private CameraControl? _steering;
    private long _cameraCheckedAt = long.MinValue / 2;

    /// <summary>The camera's pan, tilt and zoom, looked for from the first time someone could use them.</summary>
    private CameraControl Steering
    {
        get
        {
            if (_steering == null)
            {
                _steering = new CameraControl(text => Dispatcher.InvokeAsync(() => AppendLog(text)), Updater.TestEnv(OnvifDiscovery.TestVariable));
                _steering.ServiceFound += (service, canMove) => Dispatcher.InvokeAsync(() => RememberService(service, canMove));
            }
            return _steering;
        }
    }

    /// <summary>
    /// What the camera can do when it comes to moving; null when it can't be moved. Asked again and again by the viewer
    /// and for the web page: that keeps it up to date.
    /// </summary>
    internal PtzInfo? CameraMoves
    {
        get
        {
            if (Environment.TickCount64 - _cameraCheckedAt >= 1000) UseCamera();
            return Steering.Can;
        }
    }

    private void RememberService(Uri service, bool canMove)
    {
        if (_settings.OnvifService == service.ToString() && _settings.OnvifCanMove == canMove) return;
        (_settings.OnvifService, _settings.OnvifCanMove) = (service.ToString(), canMove);
        _settings.Save();
        _detections.Options = DetectionOptionsNow();
    }

    /// <summary>What to look for, and whether this camera can turn (then that's watched for too).</summary>
    private DetectionOptions DetectionOptionsNow() => _settings.Detection.ToOptions() with
    {
        CameraMoves = _settings.OnvifCanMove && Uri.TryCreate(_settings.OnvifService, UriKind.Absolute, out var service) &&
                      string.Equals(service.Host.Trim('[', ']'), RtspUrl.Parts(_settings.Url)?.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase),
    };

    private void UseCamera(bool now = false)
    {
        _cameraCheckedAt = Environment.TickCount64;
        // (the settings hold what's connected: not an address that's still being typed)
        var parts = RtspUrl.Parts(RtspUrl.WithCredentials(_settings.Url, _settings.Username, _settings.Password));
        LogPrivacy.AddPrivateHost(_settings.Url, LogPrivacy.CameraMark);
        Steering.Use(parts?.Host, parts?.User ?? "", parts?.Password ?? "", _settings.OnvifService, now);
    }

    private void StopMovingForExit() => _steering?.EndAsync().Wait(TimeSpan.FromSeconds(3));

    private void FindCameras_Click(object sender, RoutedEventArgs e)
    {
        var current = GetStreamUrl(out _);
        var dialog = new FindCamerasDialog(current, AppendLog) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Chosen is not { } chosen || _recorder != null) return;

        UrlBox.Text = chosen.Url;
        UserBox.Text = chosen.User;
        PasswordInput.Password = chosen.Password;
        (_settings.OnvifService, _settings.OnvifCanMove) = (chosen.Service.ToString(), chosen.CanMove);
        if (_previewWanted) StopPreview();
        StartPreview();
        _detections.Options = DetectionOptionsNow();
    }

    /// <summary>In a narrow window, Find cameras shows only its icon (the address needs the room).</summary>
    private void FitConnectionBar(double width)
    {
        bool narrow = width < 1150;
        FindCamerasText.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        FindCamerasIcon.Margin = new Thickness(0, 0, narrow ? 0 : 8, 0);
    }
}
