using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.ServiceProcess;
using Floo.Core;
using Floo.Core.Security;
using Floo.Core.Net;
using Floo.Core.Wire;
using Floo.Host;

return await HostCli.RunAsync(args);

internal static class HostCli
{
    private const string Usage = """
        Floo host: runs on the PC that gets controlled.

        Installed with FlooInstall.exe, the host runs as a Windows service that starts with
        Windows, before anyone signs in. These commands talk to it. They need administrator
        rights and ask for them when run from an ordinary window.

          floo-host pair
              Let one new viewer connect: prints the one-time code it needs.

          floo-host status | logs [--lines <n>] | doctor
              status: what the running host reports. logs: its recent log lines.
              doctor: check the Windows and Tailscale settings a restart depends on. Changes nothing.

          floo-host uninstall [--quiet]
              Remove Floo from this PC: the service, the firewall rule, the policy change, the
              Installed apps entry, the Start Menu entries and the program files.

        Any time:

          floo-host list
              Show paired viewers.

          floo-host revoke <name>
              Remove a paired viewer. Takes effect on its next connection.

          floo-host check [--frames <n>] [--mbps <n>]
              Test screen capture, compression, input and the clipboard on this PC and report.
              Nothing is saved or sent anywhere.

        Without installing:

          floo-host run [--pair] [--view-only] [--no-clipboard] [--bind <ip>] [--port <n>]
              Share this PC while this window stays open and you are signed in. It cannot show
              the login screen, the lock screen or UAC prompts; only the service can.
              With --pair, also print a one-time code for a new viewer.
        """;

    private static string[] _arguments = [];

    public static async Task<int> RunAsync(string[] args)
    {
        _arguments = args;
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h" or "/?")
        {
            Console.WriteLine(Usage);
            ConsoleWindow.PauseIfOwn();
            return args.Length == 0 ? 1 : 0;
        }

        InputSelfCheck.UseRealPixels();
        var command = args[0].ToLowerInvariant();
        var code = await DispatchAsync(command, args[1..]);

        // Opened from the Start Menu, these would vanish before their answer could be read.
        if (command is "pair" or "doctor" or "status" or "logs" or "list" or "revoke" or "check")
        {
            ConsoleWindow.PauseIfOwn();
        }

        return code;
    }

    private static async Task<int> DispatchAsync(string command, string[] rest)
    {
        try
        {
            string[] serving = ["view-only", "no-clipboard"];
            return command switch
            {
                "run" => await ServeAsync(CommandLine.Parse(rest, ["pair", .. serving], ["bind", "port"])),
                "agent" => await AgentAsync(CommandLine.Parse(rest, serving, ["bind", "port"])),
                "service" => RunService(rest),
                "install" => Installer.ExplainInstall(),
                "register" => Installer.Register(CommandLine.Parse(rest, [.. serving, "no-sas", "keep-settings"], ["allow-from", "port"])),
                "uninstall" => Installer.Uninstall(_arguments, quiet: rest.Contains("--quiet")),
                "doctor" => Doctor.Run(),
                "pair" => Pair(),
                "status" => Status(),
                "logs" => Logs(CommandLine.Parse(rest, [], ["lines"])),
                "list" => List(CommandLine.Parse(rest, [], [])),
                "revoke" => Revoke(CommandLine.Parse(rest, [], [])),
                "check" => HostCheck.Run(CommandLine.Parse(rest, [], ["frames", "mbps"])),
                "check-clipboard" => HostCheck.RunClipboardIsolated(),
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
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Fail(e.Message);
        }
    }

    /// <summary>
    /// A command could not reach the running host. When that is because the host runs as the
    /// service and this window is not an administrator's, ask Windows for the rights and run
    /// the same command again, rather than sending the person off to find another window.
    /// </summary>
    private static int Unreachable(string? problem) =>
        problem == "access denied" && !Installer.IsElevated()
            ? Elevation.RunAgain(_arguments)
            : Fail(Explain(problem));

    /// <summary>"run": the host in a console window, for as long as the window stays open.</summary>
    private static async Task<int> ServeAsync(CommandLine options)
    {
        var hostOptions = ReadServingOptions(options, keepTrying: false, underService: false);
        using var runtime = new HostRuntime(hostOptions, Log);

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        var running = runtime.RunAsync(stop.Token);
        IPEndPoint endpoint;
        try
        {
            endpoint = await runtime.Started;
        }
        catch (HostStartException e)
        {
            await Task.WhenAny(running);
            return Fail(e.Message);
        }
        catch (OperationCanceledException)
        {
            await running;
            return 0;
        }

        Console.WriteLine(hostOptions.AllowInput
            ? "Paired viewers can see this screen and use its keyboard and mouse."
            : "View-only: paired viewers can see this screen but cannot control it.");
        Console.WriteLine(hostOptions.AllowClipboard
            ? "Clipboard: text and pictures copied on either PC are shared during a session."
            : "Clipboard: not shared.");
        Console.WriteLine("Running as an app: the login screen, lock screen and UAC prompts cannot be shown. Install the service for those.");

        if (options.Has("pair") && runtime.OpenPairing(TimeSpan.FromMinutes(5)) is { } window)
        {
            PrintPairing(endpoint.Address.ToString(), endpoint.Port, window.Code, 5);
            _ = window.Completion.ContinueWith(
                finished => Log(finished.Result is { } viewer
                    ? $"Pairing is closed. \"{viewer.Name}\" can now connect."
                    : "Pairing closed without a new device."),
                TaskScheduler.Default);
        }

        Console.WriteLine("Press Ctrl+C to stop.");
        await running;
        Console.WriteLine("Stopped.");
        return 0;
    }

    /// <summary>"agent": the host with no console, started by the service inside the session that owns the screen.</summary>
    private static async Task<int> AgentAsync(CommandLine options)
    {
        var log = new FileLog(Path.Combine(AppPaths.DataDirectory("host"), "logs", "agent.log"));
        using var identity = WindowsIdentity.GetCurrent();
        using var self = Process.GetCurrentProcess();
        log.Write($"agent starting: version {AppInfo.Version}, running as {identity.Name}, session {self.SessionId}");
        if (!identity.IsSystem)
        {
            log.Write("not running as SYSTEM, so the login screen, lock screen and UAC prompts cannot be shown");
        }

        try
        {
            var hostOptions = ReadServingOptions(options, keepTrying: true, underService: identity.IsSystem);
            using var runtime = new HostRuntime(hostOptions, log.Write, log);
            await runtime.RunAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            log.Write($"agent failed: {e}");
            return 1;
        }

        log.Write("agent stopped");
        return 0;
    }

    /// <summary>"service": the entry point Windows calls. Not for running by hand.</summary>
    private static int RunService(string[] agentArguments)
    {
        if (Environment.UserInteractive)
        {
            return Fail("This command is started by Windows. To set Floo up, run FlooInstall.exe.");
        }

        ServiceBase.Run(new HostService(agentArguments));
        return 0;
    }

    private static HostOptions ReadServingOptions(CommandLine options, bool keepTrying, bool underService)
    {
        if (options.Positionals.Count > 0)
        {
            throw new UsageException($"Unexpected argument \"{options.Positionals[0]}\".");
        }

        IPAddress? bind = null;
        if (options.Value("bind") is { } bindText && !IPAddress.TryParse(bindText, out bind))
        {
            throw new UsageException("--bind needs an IP address.");
        }

        var allowInput = !options.Has("view-only");
        return new HostOptions(
            bind,
            options.IntValue("port", Protocol.DefaultPort, 1, 65535),
            allowInput,
            AllowClipboard: allowInput && !options.Has("no-clipboard"),
            keepTrying,
            underService);
    }

    private static int Pair()
    {
        var reply = ControlClient.Send("PAIR", out var problem, fields =>
        {
            switch (fields[0])
            {
                case "OK" when fields.Length >= 5:
                    PrintPairing(fields[1], int.Parse(fields[2]), fields[3], int.Parse(fields[4]));
                    Console.WriteLine("Waiting for the other PC. Ctrl+C closes pairing.");
                    break;
                case "DONE":
                    Console.WriteLine(fields.Length > 1 && fields[1].Length > 0
                        ? $"Paired with \"{fields[1]}\". It can now connect."
                        : "Pairing closed without a new device.");
                    break;
            }
        });

        if (reply is null)
        {
            return Unreachable(problem);
        }

        return reply.Ok ? 0 : Fail($"The host could not open pairing: {string.Join(' ', reply.Fields)}.");
    }

    private static int Status()
    {
        var reply = ControlClient.Send("STATUS", out var problem);
        if (reply is null)
        {
            return Unreachable(problem);
        }

        Console.WriteLine($"The host reports: {Installer.DescribeStatus(reply.Fields)}.");
        return 0;
    }

    private static int Logs(CommandLine options)
    {
        var reply = ControlClient.Send($"LOGS\t{options.IntValue("lines", 50, 1, 1000)}", out var problem);
        if (reply is null)
        {
            return Unreachable(problem);
        }

        if (reply.Lines.Count == 0)
        {
            Console.WriteLine("The running host keeps no log file. (Only the service's agent does; \"run\" logs to its window.)");
        }

        foreach (var line in reply.Lines)
        {
            Console.WriteLine(line);
        }

        return 0;
    }

    private static int List(CommandLine options)
    {
        if (options.Positionals.Count > 0)
        {
            throw new UsageException("list takes no arguments.");
        }

        // Ask the running host if there is one: the service keeps its own list, which only it can read.
        var rows = new List<(string Name, DateTimeOffset PairedAt, string Key)>();
        var reply = ControlClient.Send("LIST", out var problem);
        if (reply is not null)
        {
            foreach (var line in reply.Lines)
            {
                var fields = line.Split('\t');
                if (fields.Length == 3 && DateTimeOffset.TryParse(fields[1], out var when))
                {
                    rows.Add((fields[0], when, fields[2]));
                }
            }
        }
        else if (problem == "not running")
        {
            foreach (var peer in OpenOwnViewers().Peers)
            {
                rows.Add((peer.Name, peer.PairedAt, peer.KeyHash[..16]));
            }
        }
        else
        {
            return Unreachable(problem);
        }

        if (rows.Count == 0)
        {
            Console.WriteLine("No paired viewers. Run \"floo-host pair\" to add one.");
            return 0;
        }

        foreach (var (name, pairedAt, key) in rows)
        {
            Console.WriteLine($"{name,-24} paired {pairedAt.LocalDateTime:yyyy-MM-dd HH:mm}  key {key}");
        }

        return 0;
    }

    private static int Revoke(CommandLine options)
    {
        if (options.Positionals.Count != 1)
        {
            throw new UsageException("revoke needs the viewer's name. See \"floo-host list\".");
        }

        var name = options.Positionals[0];
        var reply = ControlClient.Send($"REVOKE\t{name}", out var problem);
        if (reply is null && problem != "not running")
        {
            return Unreachable(problem);
        }

        var removed = reply?.Ok ?? OpenOwnViewers().Remove(name);
        if (!removed)
        {
            return Fail($"No paired viewer is called \"{name}\".");
        }

        Console.WriteLine($"Revoked \"{name}\". It can no longer connect.");
        return 0;
    }

    private static TrustStore OpenOwnViewers() =>
        TrustStore.Open(Path.Combine(AppPaths.DataDirectory("host"), "viewers.json"));

    private static void PrintPairing(string address, int port, string code, int minutes)
    {
        var portHint = port == Protocol.DefaultPort ? string.Empty : $" --port {port}";
        Console.WriteLine();
        Console.WriteLine($"Pairing is open for {minutes} minutes. On the other PC, run:");
        Console.WriteLine();
        Console.WriteLine($"  floo-viewer pair {address} {code}{portHint}");
        Console.WriteLine();
    }

    private static string Explain(string? problem) => problem switch
    {
        "not running" => "No Floo host is running on this PC. Install Floo with FlooInstall.exe, or start one for now with \"floo-host run\".",
        "access denied" => "The Floo service is running, and only administrators may do this.",
        _ => $"Could not talk to the running host: {problem}.",
    };

    private static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
