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

          floo-host status | logs [--lines <n>] | doctor
              status: what the running host reports. logs: its recent log lines.
              doctor: check the Windows and Tailscale settings a restart depends on. Changes nothing.

          floo-host uninstall [--quiet]
              Remove Floo from this PC: the service, the firewall rule, the policy change, the
              Installed apps entry, the Start Menu entries and the program files.

          floo-host reset-password
              Remove a forgotten admin panel password, so that the next person to open Floo's
              admin panel chooses a new one. Needs administrator rights.

        Who may connect, and which PCs this one may connect to, is set in Floo's admin panel:
        open Floo and choose "Admin panel".

        Any time:

          floo-host check [--frames <n>] [--mbps <n>]
              Test screen capture, compression, input and the clipboard on this PC and report.
              Nothing is saved or sent anywhere.

        Without installing:

          floo-host run [--view-only] [--no-clipboard] [--bind <ip>] [--port <n>]
              Share this PC while this window stays open and you are signed in. It cannot show
              the login screen, the lock screen or UAC prompts; only the service can. Every
              Windows PC on your Tailscale network may connect.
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
        if (command is "doctor" or "status" or "logs" or "reset-password" or "check")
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
                "run" => await ServeAsync(CommandLine.Parse(rest, serving, ["bind", "port"])),
                "agent" => await AgentAsync(CommandLine.Parse(rest, serving, ["bind", "port"])),
                "service" => RunService(rest),
                "install" => Installer.ExplainInstall(),
                "register" => Installer.Register(CommandLine.Parse(rest, [.. serving, "no-sas", "keep-settings"], ["allow-from", "port"])),
                "uninstall" => Installer.Uninstall(_arguments, quiet: rest.Contains("--quiet")),
                "doctor" => Doctor.Run(),
                "status" => Status(),
                "logs" => Logs(CommandLine.Parse(rest, [], ["lines"])),
                "reset-password" => await ResetPasswordAsync(),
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

        Console.WriteLine($"Listening on {endpoint}.");
        Console.WriteLine(hostOptions.AllowInput
            ? "Your Windows PCs on Tailscale can see this screen and use its keyboard and mouse."
            : "View-only: your Windows PCs on Tailscale can see this screen but cannot control it.");
        Console.WriteLine(hostOptions.AllowClipboard
            ? "Clipboard: text and pictures copied on either PC are shared during a session."
            : "Clipboard: not shared.");
        Console.WriteLine("Running as an app: the login screen, lock screen and UAC prompts cannot be shown. Install the service for those.");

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

    /// <summary>Clears a forgotten admin password. The service does it only for an administrator with full rights.</summary>
    private static async Task<int> ResetPasswordAsync()
    {
        if (!Installer.IsElevated())
        {
            return Elevation.RunAgain(_arguments);
        }

        var reply = await LocalAccess.ResetPasswordAsync();
        if (!reply.Ok)
        {
            return Fail(reply.Error ?? "The password could not be reset.");
        }

        Console.WriteLine("The admin panel's password is removed. The next person to open Floo's admin panel on this PC sets a new one.");
        return 0;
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
