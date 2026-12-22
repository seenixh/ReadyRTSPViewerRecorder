using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace RtspRecorder.Services;

/// <summary>
/// The logs saved to one text file, to send for a problem to be looked at: what this copy is (its version, Windows, the
/// PC and how it's set up), then the app's log for the last days and the logs of the updates it installed. Everything in
/// it is masked for personal details (see <see cref="LogPrivacy"/>), so it can be read before it's sent. (The same
/// report as Ready Zoom's and Ready Radio's Save logs….)
/// </summary>
public static class LogReport
{
    /// <summary>How many days of the log go in (the newest), and at most how much of it.</summary>
    private const int Days = 7;
    private const int MostChars = 4_000_000;

    private static string AppName => App.Viewer != null ? "Ready RTSP Viewer" : "Ready RTSP Viewer/Recorder";

    /// <summary>"ReadyRTSPViewerRecorder-logs-2026-12-18-2310.txt"</summary>
    public static string FileName =>
        $"{(App.Viewer != null ? "ReadyRTSPViewer" : "ReadyRTSPViewerRecorder")}-logs-{DateTime.Now:yyyy-MM-dd-HHmm}.txt";

    /// <summary>"Windows 11 25H2 (build 26300.1234), X64"</summary>
    public static string WindowsText
    {
        get
        {
            var v = Environment.OSVersion.Version;
            string name = v.Major == 10 && v.Build >= 22000 ? "Windows 11" : v.Major == 10 ? "Windows 10" : $"Windows {v.Major}.{v.Minor}";
            string? release = null;
            int? revision = null;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                release = key?.GetValue("DisplayVersion") as string;
                revision = key?.GetValue("UBR") as int?;
            }
            catch
            {
                // The build alone will do.
            }
            string build = revision is { } r ? $"{v.Build}.{r}" : $"{v.Build}";
            return $"{name}{(string.IsNullOrWhiteSpace(release) ? "" : " " + release)} (build {build}), {RuntimeInformation.OSArchitecture}";
        }
    }

    /// <summary>"1.14.0 (installed for this account)"</summary>
    public static string VersionText
    {
        get
        {
            string how;
            try
            {
                how = Updater.GetMode() switch
                {
                    Updater.Mode.Silent => "installed for this account",
                    Updater.Mode.NeedsAdmin => "installed for all users",
                    Updater.Mode.Off when Updater.SeparateCopy => "a test copy",
                    Updater.Mode.Off => "updates off",
                    _ => "not installed",
                };
            }
            catch
            {
                how = "not known how it was installed";
            }
            return $"{Updater.CurrentVersionText} ({how})";
        }
    }

    /// <summary>The first line of each run's log: "Ready RTSP Viewer/Recorder 1.14.0 (…) started, on Windows 11 …".</summary>
    public static string StartLine => $"{AppName} {VersionText} started, on {WindowsText}, {RuntimeInformation.FrameworkDescription}.";

    /// <summary>
    /// Writes the logs to a file. <paramref name="about"/> adds what the window knows (how it's set up, what it's
    /// doing). Everything is masked for personal details.
    /// </summary>
    public static void Save(string path, IEnumerable<string> about)
    {
        var text = new StringBuilder();
        text.AppendLine($"{AppName} logs, saved {DateTime.Now:yyyy-MM-dd HH:mm}");
        text.AppendLine("Personal details are masked: " + string.Join(", ", LogPrivacy.Marks) + " stand in for them.");
        text.AppendLine();
        text.AppendLine("== This copy ==");
        text.AppendLine($"{AppName} {VersionText}, {RuntimeInformation.FrameworkDescription}");
        text.AppendLine(WindowsText);
        text.AppendLine($"Processor: {Environment.ProcessorCount} logical cores; memory: {MemoryText()}");
        foreach (var line in about) text.AppendLine(line);

        text.AppendLine();
        text.AppendLine($"== The app's log, the last {Days} days (oldest first) ==");
        var days = AppLog.Files().TakeLast(Days).ToList();
        var logs = new StringBuilder();
        foreach (var file in days)
        {
            if (Read(file) is not { } log) continue;
            logs.Append(log);
            if (!log.EndsWith('\n')) logs.AppendLine();
        }
        if (logs.Length > MostChars)
        {
            // The newest part: where the problem usually is
            int cut = logs.ToString().IndexOf('\n', logs.Length - MostChars);
            logs.Remove(0, cut < 0 ? logs.Length - MostChars : cut + 1);
            logs.Insert(0, "(the oldest lines are left out, to keep the file small)" + Environment.NewLine);
        }
        text.Append(logs.Length > 0 ? logs.ToString() : "(empty)" + Environment.NewLine);

        text.AppendLine();
        text.AppendLine("== The logs of updates the app installed (the last 3) ==");
        var updates = UpdateLogs();
        if (updates.Count == 0) text.AppendLine("(none)");
        foreach (var file in updates)
        {
            text.AppendLine($"--- {Path.GetFileName(file)} ---");
            text.AppendLine(Read(file) ?? "(couldn't be read)");
        }

        // Masked once more as a whole: lines written by versions from before the masking, and the installers' own logs
        File.WriteAllText(path, LogPrivacy.Scrub(text.ToString()), new UTF8Encoding(false));
    }

    /// <summary>Asks where (the desktop the first time, then the folder chosen last), and saves the logs there; null
    /// when canceled, or it couldn't be saved (it says why).</summary>
    public static string? SaveWithDialog(System.Windows.Window owner, IEnumerable<string> about)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"Save {AppName}'s logs",
            Filter = "Text file (*.txt)|*.txt",
            FileName = FileName,
            InitialDirectory = StartFolder(),
        };
        if (dialog.ShowDialog(owner) != true) return null;
        try
        {
            Save(dialog.FileName, about);
        }
        catch (Exception ex)
        {
            AppLog.Error("Save logs", ex);
            System.Windows.MessageBox.Show(owner, "The logs couldn't be saved there: " + ex.Message, AppName, System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return null;
        }
        AppLog.Write("The logs were saved to a file, to send.");
        try
        {
            File.WriteAllText(LastFolderFile, Path.GetDirectoryName(dialog.FileName));
        }
        catch (Exception)
        {
            // (Next time it starts on the desktop again.)
        }
        return dialog.FileName;
    }

    /// <summary>The folder the logs were last saved to, kept with the settings: Save logs starts there next time.</summary>
    private static string LastFolderFile => Path.Combine(AppSettings.SettingsFolder, "save-logs-folder.txt");

    /// <summary>Where the save dialog starts: the folder used last, or the desktop.</summary>
    private static string StartFolder()
    {
        try
        {
            if (File.Exists(LastFolderFile) && File.ReadAllText(LastFolderFile).Trim() is { Length: > 0 } folder && Directory.Exists(folder))
                return folder;
        }
        catch (Exception)
        {
            // (unreadable: the desktop)
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    /// <summary>
    /// Says where the logs went, by the button (no window to close): "Saved to …" and a Show in folder link; when
    /// reporting a problem, also that GitHub's form opened, to drag the file into.
    /// </summary>
    public static void ShowSaved(System.Windows.Controls.TextBlock target, string path, bool reporting = false)
    {
        target.Inlines.Clear();
        target.Inlines.Add(new System.Windows.Documents.Run("Saved to " + path + ". "));
        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Show in folder"));
        link.Click += (_, _) => ShowInFolder(path);
        target.Inlines.Add(link);
        if (reporting)
            target.Inlines.Add(new System.Windows.Documents.Run(
                " GitHub's form for a new issue opened in your browser: say what happened, and drag the file into it."));
        target.ToolTip = path;
        target.Visibility = System.Windows.Visibility.Visible;
    }

    /// <summary>The address of GitHub's form for a new issue, with the version and Windows filled in (nothing personal).</summary>
    public static string IssueUrl()
    {
        string body =
            "**What happened?**\n\n\n" +
            "**What did you expect to happen?**\n\n\n" +
            "**How to make it happen again** (if you know)\n\n\n" +
            $"**Logs**\nIn {AppName}: {(App.Viewer != null ? "Connect › Save logs…" : "Settings › Problems and logs › Save logs…")}, " +
            "then drag the file it saved into this box.\n\n" +
            $"---\n{AppName} {VersionText} · {WindowsText}";
        return $"{Updater.IssuesUrl}/new?body={Uri.EscapeDataString(body)}";
    }

    public static void OpenIssueForm()
    {
        try
        {
            Process.Start(new ProcessStartInfo(IssueUrl()) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("Couldn't open the browser", ex);
        }
    }

    public static void ShowInFolder(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path } });
            else if (Path.GetDirectoryName(path) is { } folder && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("Couldn't show the file in its folder", ex);
        }
    }

    private static string MemoryText()
    {
        try
        {
            long bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return bytes > 0 ? $"{bytes / (1024.0 * 1024 * 1024):0.#} GB" : "not known";
        }
        catch
        {
            return "not known";
        }
    }

    private static List<string> UpdateLogs()
    {
        try
        {
            return Directory.Exists(AppLog.Folder)
                ? Directory.GetFiles(AppLog.Folder, Services.UpdateLogs.Pattern).OrderBy(File.GetLastWriteTime).TakeLast(3).ToList()
                : [];
        }
        catch
        {
            return [];
        }
    }

    // Read even while the app is writing to it
    private static string? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
