using System.Net;
using System.Net.Sockets;
using Porthole.Core;
using Porthole.Core.Net;
using Porthole.Core.Security;
using Porthole.Core.Wire;
using Porthole.Host;

return await HostCli.RunAsync(args);

internal static class HostCli
{
    private const string Usage = """
        Porthole host: runs on the PC that gets controlled.

          porthole-host run [--pair] [--view-only] [--no-clipboard] [--bind <ip>] [--port <n>]
              Share this PC's screen, keyboard, mouse and clipboard with paired viewers.
              With --pair, also accept one new viewer for the next 5 minutes and
              print the code it needs. With --view-only, viewers can watch but not
              control, and the clipboard is not shared. With --no-clipboard, only the
              clipboard is left out.
              Listens on this PC's Tailscale address unless --bind says otherwise.

          porthole-host list
              Show paired viewers.

          porthole-host revoke <name>
              Remove a paired viewer. Takes effect on its next connection.

          porthole-host check [--frames <n>] [--mbps <n>]
              Test screen capture and video compression on this PC and report speeds.
              Nothing is saved or sent anywhere.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h" or "/?")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }

        InputSelfCheck.UseRealPixels();

        try
        {
            var rest = args[1..];
            return args[0].ToLowerInvariant() switch
            {
                "run" => await ServeAsync(CommandLine.Parse(rest, ["pair", "view-only", "no-clipboard"], ["bind", "port"])),
                "list" => List(CommandLine.Parse(rest, [], [])),
                "revoke" => Revoke(CommandLine.Parse(rest, [], [])),
                "check" => Check(CommandLine.Parse(rest, [], ["frames", "mbps"])),
                "check-clipboard" => CheckClipboardIsolated(),
                var other => throw new UsageException($"Unknown command \"{other}\"."),
            };
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 2;
        }
        catch (InvalidDataException e)
        {
            return Fail(e.Message);
        }
    }

    private static async Task<int> ServeAsync(CommandLine options)
    {
        if (options.Positionals.Count > 0)
        {
            throw new UsageException($"Unexpected argument \"{options.Positionals[0]}\".");
        }

        var port = options.IntValue("port", Protocol.DefaultPort, 1, 65535);

        IPAddress? bind;
        if (options.Value("bind") is { } bindText)
        {
            if (!IPAddress.TryParse(bindText, out bind))
            {
                throw new UsageException("--bind needs an IP address.");
            }
        }
        else
        {
            bind = TailscaleAddress.FindLocal();
            if (bind is null)
            {
                return Fail("No Tailscale address found on this PC. Start Tailscale, or pass --bind <ip>.");
            }
        }

        var directory = AppPaths.DataDirectory("host");
        using var identity = DeviceIdentity.LoadOrCreate(directory, "host");
        var viewers = TrustStore.Open(Path.Combine(directory, "viewers.json"));
        var name = DeviceNames.Local;

        var allowInput = !options.Has("view-only");
        var allowClipboard = allowInput && !options.Has("no-clipboard");
        await using var listener = new HostListener(identity, viewers, name, Log)
        {
            SessionFactory = context => new DesktopSession(context, allowInput, allowClipboard),
        };
        IPEndPoint endpoint;
        try
        {
            endpoint = listener.Start(new IPEndPoint(bind, port));
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return Fail($"Port {port} on {bind} is already in use. Is another porthole-host running?");
        }
        catch (SocketException e)
        {
            return Fail($"Could not listen on {bind}:{port} ({e.SocketErrorCode}).");
        }

        Console.WriteLine($"Porthole host \"{name}\" is listening on {endpoint}");
        Console.WriteLine($"Paired viewers: {viewers.Peers.Count}");
        Console.WriteLine(allowInput
            ? "Paired viewers can see this screen and use its keyboard and mouse."
            : "View-only: paired viewers can see this screen but cannot control it.");
        Console.WriteLine(allowClipboard
            ? "Clipboard: text and pictures copied on either PC are shared during a session."
            : "Clipboard: not shared.");

        if (options.Has("pair"))
        {
            var window = listener.OpenPairing(TimeSpan.FromMinutes(5));
            var portHint = port == Protocol.DefaultPort ? string.Empty : $" --port {port}";
            Console.WriteLine();
            Console.WriteLine("Pairing is open for 5 minutes. On the other PC, run:");
            Console.WriteLine();
            Console.WriteLine($"  porthole-viewer pair {endpoint.Address} {window.Code}{portHint}");
            Console.WriteLine();
            _ = window.Completion.ContinueWith(
                finished => Log(finished.Result is { } viewer
                    ? $"Pairing is closed. \"{viewer.Name}\" can now connect."
                    : "Pairing closed without a new device."),
                TaskScheduler.Default);
        }

        Console.WriteLine("Press Ctrl+C to stop.");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        await listener.RunAsync(stop.Token);
        Console.WriteLine("Stopped.");
        return 0;
    }

    private static int List(CommandLine options)
    {
        if (options.Positionals.Count > 0)
        {
            throw new UsageException("list takes no arguments.");
        }

        var viewers = TrustStore.Open(Path.Combine(AppPaths.DataDirectory("host"), "viewers.json")).Peers;
        if (viewers.Count == 0)
        {
            Console.WriteLine("No paired viewers. Run \"porthole-host run --pair\" to add one.");
            return 0;
        }

        foreach (var viewer in viewers)
        {
            Console.WriteLine($"{viewer.Name,-24} paired {viewer.PairedAt.LocalDateTime:yyyy-MM-dd HH:mm}  key {viewer.KeyHash[..16]}");
        }

        return 0;
    }

    private static int Revoke(CommandLine options)
    {
        if (options.Positionals.Count != 1)
        {
            throw new UsageException("revoke needs the viewer's name. See \"porthole-host list\".");
        }

        var name = options.Positionals[0];
        var store = TrustStore.Open(Path.Combine(AppPaths.DataDirectory("host"), "viewers.json"));
        if (!store.Remove(name))
        {
            return Fail($"No paired viewer is called \"{name}\".");
        }

        Console.WriteLine($"Revoked \"{name}\". It can no longer connect.");
        return 0;
    }

    private static int Check(CommandLine options)
    {
        var frames = options.IntValue("frames", 180, 1, 100_000);
        var mbps = options.IntValue("mbps", 8, 1, 100);

        Console.WriteLine($"Capturing, compressing and decompressing {frames} frames of this screen...");
        Porthole.Media.Diagnostics.PipelineReport report;
        try
        {
            report = Porthole.Media.Diagnostics.PipelineCheck.Run(frames, 60, mbps * 1_000_000);
        }
        catch (Exception e) when (e is InvalidOperationException or SharpGen.Runtime.SharpGenException
                                      or System.Runtime.InteropServices.COMException)
        {
            return Fail($"The video check failed: {e.Message}");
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
        var budget = 1000.0 / 60;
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

    /// <summary>
    /// The clipboard test has to be the first thing its process does, so it gets a process of its own.
    /// </summary>
    private static (bool Ok, string Detail) RunClipboardCheckInChildProcess()
    {
        if (Environment.ProcessPath is not { } self)
        {
            return (false, "could not start the clipboard test");
        }

        try
        {
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(self, "check-clipboard")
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
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, $"could not start the clipboard test: {e.Message}");
        }
    }

    /// <summary>Internal command run by "check". Prints one line and exits.</summary>
    private static int CheckClipboardIsolated()
    {
        var (ok, detail) = Porthole.Desktop.ClipboardSelfCheck.RunIsolated();
        Console.WriteLine(detail);
        return ok ? 0 : 1;
    }

    private static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
