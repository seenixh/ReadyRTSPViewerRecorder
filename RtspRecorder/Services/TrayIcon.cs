using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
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

    public TrayIcon(Stream iconStream)
    {
        var size = Forms.SystemInformation.SmallIconSize;
        _normalIcon = new Icon(iconStream, size);
        _recordingIcon = MakeRecordingIcon(_normalIcon, size);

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
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();
    }

    public event Action? OpenRequested;
    public event Action? ViewerRequested;
    public event Action? ToggleRecordingRequested;
    public event Action? ExitRequested;

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    /// <summary>Shows a red dot on the icon while recording, and the viewer shortcut in the menu.</summary>
    public void Update(bool recording, string? viewerShortcut)
    {
        _recording = recording;
        _icon.Icon = recording ? _recordingIcon : _normalIcon;
        _icon.Text = recording ? "Ready RTSP Viewer/Recorder — recording" : "Ready RTSP Viewer/Recorder — not recording";
        _viewerItem.Text = viewerShortcut != null ? $"Open viewer ({viewerShortcut})" : "Open viewer";
    }

    public void ShowTip(string title, string text) =>
        _icon.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _normalIcon.Dispose();
        _recordingIcon.Dispose();
    }

    private static Icon MakeRecordingIcon(Icon baseIcon, Size size)
    {
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawIcon(baseIcon, new Rectangle(0, 0, size.Width, size.Height));
            float d = size.Width * 0.56f;
            float x = size.Width - d, y = size.Height - d;
            using var ring = new SolidBrush(Color.FromArgb(255, 24, 26, 32));
            using var red = new SolidBrush(Color.FromArgb(255, 232, 17, 35));
            g.FillEllipse(ring, x, y, d, d);
            g.FillEllipse(red, x + d * 0.14f, y + d * 0.14f, d * 0.72f, d * 0.72f);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
