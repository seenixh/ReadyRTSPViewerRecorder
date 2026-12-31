using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RtspRecorder.Services.Mqtt;
using RtspRecorder.Services.Web;

namespace RtspRecorder.Services;

/// <summary>User settings, saved as JSON in %AppData%\RtspRecorder. The URL and password are encrypted for the current Windows user.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// %AppData%\RtspRecorder, unless the RTSPRECORDER_SETTINGS_DIR environment variable points elsewhere
    /// (handy for running separately configured copies, e.g. one per camera).
    /// </summary>
    public static string SettingsFolder => _settingsFolder ??= DefaultFolder();

    private static string? _settingsFolder;

    private static string DefaultFolder() =>
        Environment.GetEnvironmentVariable("RTSPRECORDER_SETTINGS_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RtspRecorder");

    /// <summary>
    /// The viewer app (viewer-only install) keeps its own settings and logs in a Viewer subfolder. Called at
    /// start-up, before anything reads the settings.
    /// </summary>
    public static void UseViewerFolder() => _settingsFolder = Path.Combine(DefaultFolder(), "Viewer");

    private static string SettingsFile => Path.Combine(SettingsFolder, "settings.json");

    // --- Connection ---
    public string? ProtectedUrl { get; set; }
    public string Username { get; set; } = "";
    public string? ProtectedPassword { get; set; }
    public RtspTransport Transport { get; set; } = RtspTransport.Auto;
    /// <summary>Where the camera's ONVIF service is (for moving it), once it was found.</summary>
    public string? ProtectedOnvifService { get; set; }
    /// <summary>The camera at that service can be turned or zoomed (detection then watches for that).</summary>
    public bool OnvifCanMove { get; set; }

    /// <summary>Only read, to migrate settings saved by version 1.0 (TCP/UDP toggle, before Auto existed).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UseTcp { get; set; }

    // --- Recording ---
    public string OutputFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "RTSP Recordings");
    public string FilePrefix { get; set; } = "camera";
    public ContainerFormat Format { get; set; } = ContainerFormat.Mp4;
    public bool SplitEnabled { get; set; } = true;
    public double SegmentValue { get; set; } = 15;
    public SegmentUnit SegmentUnit { get; set; } = SegmentUnit.Minutes;
    public bool AlignToClock { get; set; }
    public bool RecordAudio { get; set; } = true;
    public bool AutoStartOnLaunch { get; set; }

    // --- Advanced ---
    public string? FfmpegPath { get; set; }
    public int NetworkCachingMs { get; set; } = 500;
    public bool PreviewMuted { get; set; } = true;

    // --- App ---
    public bool CloseToTray { get; set; }

    /// <summary>System-wide shortcut that opens the viewer, e.g. "Ctrl+Shift+V". Empty = none.</summary>
    public string ViewerHotkey { get; set; } = Shortcut.DefaultViewer;

    /// <summary>System-wide shortcut that opens the viewer in full screen, e.g. "Ctrl+Shift+F". Empty = none.</summary>
    public string FullscreenViewerHotkey { get; set; } = Shortcut.DefaultFullscreenViewer;

    // --- Deleting old recordings ---
    public bool PruneEnabled { get; set; }
    public int PruneDays { get; set; } = 30;
    /// <summary>Also delete the oldest recordings when the drive has less free space than <see cref="KeepFreeGb"/>.</summary>
    public bool KeepFreeEnabled { get; set; }
    public int KeepFreeGb { get; set; } = 20;

    // --- Keep only activity ---
    /// <summary>Keep only the parts of finished recordings where something was found (see ActivityTrimmer).</summary>
    public bool KeepOnlyActivity { get; set; }
    /// <summary>Seconds kept before and after each.</summary>
    public int KeepActivityPadding { get; set; } = 15;

    // --- Main window ---
    /// <summary>The width of the panel beside the video (set with the grab bar between them).</summary>
    public double SidePanelWidth { get; set; } = DefaultSidePanelWidth;
    public const double DefaultSidePanelWidth = 370;
    /// <summary>The Settings page is in a window of its own (opened again with the app), and where that window was.</summary>
    public bool SettingsInOwnWindow { get; set; }
    public WindowPlace? SettingsWindowPlace { get; set; }

    // --- Viewer window ---
    /// <summary>0–125 %, like VLC (above 100 % amplifies).</summary>
    public int ViewerVolume { get; set; } = 80;
    public bool ViewerMuted { get; set; }
    /// <summary>How far the back / forward buttons (and ← / →) jump, in seconds.</summary>
    public double ViewerBackSeconds { get; set; } = 10;
    public double ViewerForwardSeconds { get; set; } = 10;
    /// <summary>How fast the viewer plays recordings: ¼× to 16× (the live picture always plays at 1×).</summary>
    public double ViewerSpeed { get; set; } = 1;
    public bool ViewerFilesOpen { get; set; }
    /// <summary>The buttons that move the camera are shown over the live picture, and how fast they move it (0.1 to 1).</summary>
    public bool ViewerMoveOpen { get; set; }
    public double ViewerMoveSpeed { get; set; } = 0.5;
    /// <summary>A click on the viewer's picture pauses and plays (a double-click still switches full screen).</summary>
    public bool ViewerClickToPause { get; set; } = true;
    /// <summary>Hovering over a mark on the viewer's timeline shows a picture of what was found (set in the viewer).</summary>
    public bool ViewerHoverPictures { get; set; } = true;
    /// <summary>Auto play's bar goes at the top of the picture rather than the bottom (its Move button).</summary>
    public bool ViewerAutoPlayBarTop { get; set; }
    /// <summary>While auto play plays, the viewer shows only its bar: no timeline or other controls (the bar's
    /// "Auto play controls only" button).</summary>
    public bool ViewerAutoPlayControlsOnly { get; set; }
    /// <summary>Where auto play last was, for Resume: the find playing (as WatchedFinds keys it), when it started and
    /// which way auto play was going.</summary>
    public string? ViewerAutoPlayLastFind { get; set; }
    public DateTime? ViewerAutoPlayLastStart { get; set; }
    public bool ViewerAutoPlayLastForward { get; set; } = true;
    /// <summary>How the finds are drawn above the viewer's timeline (its view button): Grouped, Ungrouped, Lines or
    /// Lines paged.</summary>
    public TimelineView ViewerTimelineView { get; set; } = TimelineView.Grouped;
    /// <summary>The note that shows how to mark a clip (when Clip is pressed) was turned off ("Don't show this again").</summary>
    public bool ViewerClipTipOff { get; set; }
    /// <summary>What the viewer's timeline and Activity list show, of what's marked (its filter).</summary>
    public bool ViewerShowPeople { get; set; } = true;
    public bool ViewerShowVehicles { get; set; } = true;
    public bool ViewerShowAnimals { get; set; } = true;
    /// <summary>
    /// Saving a clip: the Save a clip window starts the next clips with the extra time chosen for the last one saved
    /// ("Remember" ticked), so many seconds before and after what was found or marked (at most 3 minutes each).
    /// </summary>
    public bool ClipRememberExtra { get; set; }
    public int ClipExtraBeforeSeconds { get; set; } = 5;
    public int ClipExtraAfterSeconds { get; set; } = 5;

    // --- Date/time and text drawn on the video ---
    public OverlaySettings Overlay { get; set; } = new();
    /// <summary>The camera picture's height the last time it played (0 = never); the overlay's background goes by it.</summary>
    public int PictureHeight { get; set; }

    // --- Your own temperature sensor, for the weather on the overlay ---
    public MqttSettings Mqtt { get; set; } = new();

    // --- Finding people and vehicles ---
    public DetectionSettings Detection { get; set; } = new();

    // --- Alerts when something is found ---
    public AlertSettings Alerts { get; set; } = new();

    // --- Watching and controlling the app from a web browser ---
    public WebAccessSettings Web { get; set; } = new();

    // --- The viewer app: the recorder it watches ---
    public RemoteViewerSettings Remote { get; set; } = new();

    // --- Updates from GitHub (Settings tab > Updates; see Services\UpdateManager.cs) ---
    /// <summary>Check for updates automatically (about once a day).</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Install updates by themselves (at a quiet moment, or on Exit). Before 1.10.0: "Keep the app up to date automatically".</summary>
    public bool AutoUpdate { get; set; } = true;
    public DateTime? LastUpdateCheckUtc { get; set; }
    /// <summary>The version you chose to skip: no reminders about it, and it's never installed by itself.</summary>
    public string? SkipVersion { get; set; }
    /// <summary>The newest version a notification has said is available (said once per version).</summary>
    public string? UpdateAnnounced { get; set; }
    /// <summary>The version an installer was started for, and that installer's process ID (see UpdateRecord).</summary>
    public string? UpdateInstalling { get; set; }
    public int UpdateInstallerPid { get; set; }
    /// <summary>A version whose update didn't install, and when: it's tried again a day later.</summary>
    public string? UpdateFailedVersion { get; set; }
    public DateTime? UpdateFailedUtc { get; set; }

    [JsonIgnore]
    public string Url
    {
        get => Unprotect(ProtectedUrl) ?? "";
        set => ProtectedUrl = Protect(value);
    }

    [JsonIgnore]
    public string Password
    {
        get => Unprotect(ProtectedPassword) ?? "";
        set => ProtectedPassword = string.IsNullOrEmpty(value) ? null : Protect(value);
    }

    [JsonIgnore]
    public string OnvifService
    {
        get => Unprotect(ProtectedOnvifService) ?? "";
        set => ProtectedOnvifService = Protect(value);
    }

    /// <summary>What was wrong with the settings file when it was read, for the log (which starts a moment later).</summary>
    public static (string Text, LogKind Kind)? LoadTrouble { get; private set; }

    public static AppSettings Load()
    {
        var (settings, problem) = SafeFile.Read(SettingsFile, Parse);
        if (problem != null)
        {
            LoadTrouble = settings != null
                ? ($"The settings file was damaged ({problem}), so the settings come from the copy kept beside it.", LogKind.Warning)
                : ($"The settings file couldn't be read ({problem}), and there's no good copy of it, so the settings are back to how they were when the app was new. The damaged file is kept as settings.damaged.json.", LogKind.Error);
        }
        return settings ?? new AppSettings();
    }

    private static AppSettings? Parse(string json)
    {
        if (JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) is not { } settings) return null;

        // 1.0 always saved UseTcp=true by default, so only an explicit UDP choice is carried over;
        // everything else moves to Auto, which handles servers that reject TCP.
        if (settings.UseTcp == false && !json.Contains("\"Transport\"", StringComparison.Ordinal))
            settings.Transport = RtspTransport.Udp;
        settings.UseTcp = null;
        settings.Overlay ??= new OverlaySettings();
        settings.Mqtt ??= new MqttSettings();
        settings.Detection ??= new DetectionSettings();
        settings.Detection.IgnoreAreas ??= [];
        settings.Alerts ??= new AlertSettings();
        settings.Alerts.QuietMinutes = Math.Clamp(settings.Alerts.QuietMinutes, 0, 1440);
        settings.KeepFreeGb = Math.Clamp(settings.KeepFreeGb, 1, 100_000);
        settings.KeepActivityPadding = Math.Clamp(settings.KeepActivityPadding, 3, 300);
        settings.Web ??= new WebAccessSettings();
        settings.Remote ??= new RemoteViewerSettings();
        settings.Detection.Sensitivity = Math.Clamp(settings.Detection.Sensitivity, 0, 2);
        settings.ViewerBackSeconds = ClampStep(settings.ViewerBackSeconds);
        settings.ViewerForwardSeconds = ClampStep(settings.ViewerForwardSeconds);
        settings.ViewerVolume = Math.Clamp(settings.ViewerVolume, 0, 125);
        settings.ViewerSpeed = double.IsFinite(settings.ViewerSpeed) ? Math.Clamp(settings.ViewerSpeed, 0.25, 16) : 1;
        settings.ViewerMoveSpeed = double.IsFinite(settings.ViewerMoveSpeed) ? Math.Clamp(settings.ViewerMoveSpeed, 0.1, 1) : 0.5;
        settings.ClipExtraBeforeSeconds = Math.Clamp(settings.ClipExtraBeforeSeconds, 0, 180);
        settings.ClipExtraAfterSeconds = Math.Clamp(settings.ClipExtraAfterSeconds, 0, 180);
        settings.SidePanelWidth = double.IsFinite(settings.SidePanelWidth)
            ? Math.Clamp(settings.SidePanelWidth, 340, 4000) : DefaultSidePanelWidth;
        return settings;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsFolder);
            SafeFile.Write(SettingsFile, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // Not being able to save settings should never interrupt a recording.
        }
    }

    /// <summary>Seek steps run from 1 second to 24 hours.</summary>
    public static double ClampStep(double seconds) =>
        double.IsFinite(seconds) ? Math.Clamp(Math.Round(seconds), 1, 86_400) : 10;

    internal static string? Protect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    internal static string? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>The viewer app's connection to a PC running the full app (its web page), with the password encrypted.</summary>
/// <summary>Where a window was on the screen, and whether it was maximized.</summary>
public sealed class WindowPlace
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

public sealed class RemoteViewerSettings
{
    /// <summary>"192.168.1.20:8080", "my-pc:8080" or a full http:// address.</summary>
    public string Address { get; set; } = "";
    public string? ProtectedPassword { get; set; }

    /// <summary>Where the viewer window was: "left,top,width,height[,max]".</summary>
    public string? Window { get; set; }

    [JsonIgnore]
    public string Password
    {
        get => AppSettings.Unprotect(ProtectedPassword) ?? "";
        set => ProtectedPassword = string.IsNullOrEmpty(value) ? null : AppSettings.Protect(value);
    }
}

/// <summary>How the finds are drawn above the viewer's timeline: Grouped (short finds that would crowd each other share
/// a numbered pill), Ungrouped (a bar each, as long as the find), Lines (a thin line where each starts) or Lines paged
/// (the lines, 40 at a time from the newest back, with page numbers under the timeline).</summary>
public enum TimelineView
{
    Grouped,
    Ungrouped,
    Lines,
    LinesPaged,
}
