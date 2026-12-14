using System.Drawing;
using Forms = System.Windows.Forms;

namespace RtspRecorder.Services;

/// <summary>The notification-area (system tray) icon with its right-click menu.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Icon _normalIcon;
    private readonly Icon _recordingIcon;
    private readonly Forms.ToolStripMenuItem _viewerItem;
    private readonly Forms.ToolStripMenuItem _recordItem;
    private bool _recording;

    /// <param name="iconStream">The app icon.</param>
    /// <param name="recordingIconStream">The same camera with a red lens, shown while recording.</param>
    public TrayIcon(Stream iconStream, Stream recordingIconStream)
    {
        var size = Forms.SystemInformation.SmallIconSize;
        _normalIcon = new Icon(iconStream, size);
        _recordingIcon = new Icon(recordingIconStream, size);

        var open = new Forms.ToolStripMenuItem("Open Ready RTSP Viewer/Recorder", null, (_, _) => OpenRequested?.Invoke());
        open.Font = new Font(open.Font, FontStyle.Bold);
        _viewerItem = new Forms.ToolStripMenuItem("Open viewer", null, (_, _) => ViewerRequested?.Invoke());
        _recordItem = new Forms.ToolStripMenuItem("Start recording", null, (_, _) => ToggleRecordingRequested?.Invoke());
        var exit = new Forms.ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke());

        var menu = new Forms.ContextMenuStrip();
        menu.Items.AddRange([open, _viewerItem, new Forms.ToolStripSeparator(), _recordItem, new Forms.ToolStripSeparator(), exit]);
        menu.Opening += (_, _) => _recordItem.Text = _recording ? "Stop recording" : "Start recording";

        _icon = new Forms.NotifyIcon
        {
            Icon = _normalIcon,
            Text = "Ready RTSP Viewer/Recorder",
            ContextMenuStrip = menu,
            Visible = false,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            var action = _tipAction;
            _tipAction = null;
            (action ?? (() => OpenRequested?.Invoke()))();
        };
        // A notification that went away without a click leaves nothing behind for the next one.
        _icon.BalloonTipClosed += (_, _) => _tipAction = null;
    }

    private Action? _tipAction;

    public event Action? OpenRequested;
    public event Action? ViewerRequested;
    public event Action? ToggleRecordingRequested;
    public event Action? ExitRequested;

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    /// <summary>Turns the icon's lens red while recording, and shows the viewer shortcut in the menu.</summary>
    public void Update(bool recording, string? viewerShortcut)
    {
        _recording = recording;
        _icon.Icon = recording ? _recordingIcon : _normalIcon;
        _icon.Text = recording ? "Ready RTSP Viewer/Recorder — recording" : "Ready RTSP Viewer/Recorder — not recording";
        _viewerItem.Text = viewerShortcut != null ? $"Open viewer ({viewerShortcut})" : "Open viewer";
    }

    /// <summary>A Windows notification. <paramref name="onClick"/> runs when it's clicked (by default the app opens).</summary>
    public void ShowTip(string title, string text, Action? onClick = null, bool warning = false)
    {
        _tipAction = onClick;
        _icon.ShowBalloonTip(5000, title, text, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _normalIcon.Dispose();
        _recordingIcon.Dispose();
    }
}
