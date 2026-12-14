using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RtspRecorder.Services;

/// <summary>Runs FFmpeg once and collects what it writes (pictures, clips, finding keyframes).</summary>
public static class FfmpegRun
{
    public sealed record Output(int ExitCode, byte[] Stdout, string Stderr);

    /// <param name="lowPriority">
    /// Below normal priority, so the work never slows down recording, the viewer or other programs.
    /// </param>
    public static async Task<Output> RunAsync(string ffmpeg, IEnumerable<string> args, CancellationToken ct, bool lowPriority = true)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg didn't start.");
        ChildProcessJob.TryAdd(process);
        if (lowPriority)
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch { /* it may have finished already */ }
        }
        using var kill = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        });

        // Nothing is ever typed into it (an FFmpeg waiting for an answer would otherwise wait for ever).
        try { process.StandardInput.Close(); } catch { /* already gone */ }
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var buffer = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer, CancellationToken.None).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new Output(process.ExitCode, buffer.ToArray(), stderr);
    }

    public static string Num(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>The last few lines FFmpeg printed, for saying why something didn't work.</summary>
    public static string Why(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var text = string.Join(" ", lines.TakeLast(2));
        return text.Length > 300 ? text[..300] + "…" : text;
    }
}
