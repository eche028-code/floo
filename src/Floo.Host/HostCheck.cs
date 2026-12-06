using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Floo.Core;
using Floo.Desktop;
using Floo.Media.Diagnostics;
using SharpGen.Runtime;

namespace Floo.Host;

/// <summary>
/// "floo-host check": tests on this PC everything a session needs, with no network and
/// no second PC. Nothing captured is saved or sent, no key reaches an application, and the
/// clipboard the person is using is not touched.
/// </summary>
internal static class HostCheck
{
    public static int Run(CommandLine options)
    {
        var frames = options.IntValue("frames", 180, 1, 100_000);
        var mbps = options.IntValue("mbps", 8, 1, 100);

        Console.WriteLine($"Capturing, compressing and decompressing {frames} frames of this screen...");
        PipelineReport report;
        try
        {
            report = PipelineCheck.Run(frames, 60, mbps * 1_000_000);
        }
        catch (Exception e) when (e is InvalidOperationException or SharpGenException or COMException)
        {
            Console.Error.WriteLine($"The video check failed: {e.Message}");
            return 1;
        }

        Console.WriteLine($"Display        {report.Width}x{report.Height} on {report.Adapter} ({report.Output})");
        Console.WriteLine($"Encoder        {report.Encoder}");
        if (report.RejectedSettings.Count > 0)
        {
            Console.WriteLine($"  refused      {string.Join(", ", report.RejectedSettings)}");
        }

        Console.WriteLine($"Frames         {report.FramesIn} in, {report.FramesEncoded} compressed, {report.FramesDecoded} decompressed");
        Console.WriteLine($"Screen changes {report.ScreenChanges} of {report.FramesIn} frames, {report.Keyframes} keyframe(s)");
        Console.WriteLine($"Sizes          first frame {report.FirstFrameBytes / 1024.0:F0} KB, later frames {report.AverageLaterFrameBytes / 1024.0:F1} KB on average");
        Console.WriteLine($"Compress       {report.AverageEncodeMs:F1} ms average, {report.WorstEncodeMs:F1} ms worst");
        Console.WriteLine($"Decompress     {report.AverageDecodeMs:F1} ms average, {report.WorstDecodeMs:F1} ms worst");
        Console.WriteLine($"  of which     {report.ToVideoFormatMs:F1} ms converting pixels before compressing, {report.FromVideoFormatMs:F1} ms after decompressing");
        Console.WriteLine($"Picture match  first frame {report.FirstFramePsnr:F1} dB, last frame {report.LastFramePsnr:F1} dB (40+ looks identical)");

        // The host compresses and the viewer decompresses, so each side has its own budget.
        const double budget = 1000.0 / 60;
        Console.WriteLine($"As a host      {Verdict(report.AverageEncodeMs, budget)}");
        Console.WriteLine($"As a viewer    {Verdict(report.AverageDecodeMs, budget)}");

        var input = InputSelfCheck.Run();
        Console.WriteLine($"Keyboard       {(input.Keyboard ? "works" : "PROBLEM")}: {input.KeyboardDetail}");
        Console.WriteLine($"Mouse          {(input.Mouse ? "works" : "PROBLEM")}: {input.MouseDetail}");

        var (clipboardOk, clipboardDetail) = RunClipboardCheckInChildProcess();
        Console.WriteLine($"Clipboard      {(clipboardOk ? "works" : "PROBLEM")}: {clipboardDetail}");
        return report.FramesDecoded > 0 && input.Keyboard && input.Mouse && clipboardOk ? 0 : 1;

        static string Verdict(double ms, double budget) => ms < budget
            ? $"fast enough for 60 frames a second ({ms:F1} of {budget:F1} ms used)"
            : $"too slow for 60 frames a second ({ms:F1} ms, budget {budget:F1} ms)";
    }

    /// <summary>Internal command run by "check". Prints one line and exits.</summary>
    public static int RunClipboardIsolated()
    {
        var (ok, detail) = ClipboardSelfCheck.RunIsolated();
        Console.WriteLine(detail);
        return ok ? 0 : 1;
    }

    /// <summary>The clipboard test has to be the first thing its process does, so it gets a process of its own.</summary>
    private static (bool Ok, string Detail) RunClipboardCheckInChildProcess()
    {
        if (Environment.ProcessPath is not { } self)
        {
            return (false, "could not start the clipboard test");
        }

        try
        {
            using var child = Process.Start(new ProcessStartInfo(self, "check-clipboard")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (child is null)
            {
                return (false, "could not start the clipboard test");
            }

            var output = child.StandardOutput.ReadToEnd().Trim();
            if (!child.WaitForExit(30_000))
            {
                child.Kill();
                return (false, "the clipboard test did not finish");
            }

            return (child.ExitCode == 0, output.Length > 0 ? output : $"the clipboard test ended with code {child.ExitCode}");
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return (false, $"could not start the clipboard test: {e.Message}");
        }
    }
}
