namespace RtspRecorder.Services;

/// <summary>Stands in for the app's Updater, of which the weather only asks the version (these tests ask for no weather).</summary>
internal static class Updater
{
    public static Version CurrentVersion { get; } = new(0, 0, 0);
}
