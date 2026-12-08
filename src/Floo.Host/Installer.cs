using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Floo.Core;
using Floo.Core.Net;
using Floo.Core.Wire;
using Microsoft.Win32;

namespace Floo.Host;

/// <summary>
/// Makes an unpacked copy of Floo into an installed one, and takes it out again.
///
/// FlooInstall.exe unpacks the program files into Program Files and then runs
/// "floo-host register" from there, which does the rest:
///   1. Registers the service to start with Windows and to restart itself if it fails.
///   2. Adds one inbound firewall rule for the listening port, limited to the addresses given.
///   3. Allows services to press Ctrl+Alt+Del (a Windows policy), unless told not to.
///   4. Lists Floo under Settings > Apps > Installed apps, with an Uninstall button.
///   5. Adds Start Menu entries.
///   6. Starts the service.
/// "floo-host uninstall" reverses all of it and removes the files.
///
/// The program lives in Program Files because the service runs as SYSTEM: its files must sit
/// where only administrators can replace them.
/// </summary>
internal static class Installer
{
    public const string FirewallRule = "Floo host";
    private const string TailscaleRange = "100.64.0.0/10";
    private const string StateFile = "install-state.txt";
    private const string AppsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Floo";

    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Floo");

    public static string HostProgram => Path.Combine(Directory, "floo-host.exe");

    /// <summary>Floo.exe, the address book window that the Start Menu entry opens.</summary>
    public static string AppProgram => Path.Combine(Directory, "Floo.exe");

    private static string StartMenuFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Floo");

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>True when Floo appears in Windows' list of installed apps.</summary>
    public static bool IsListedInApps()
    {
        using var key = Registry.LocalMachine.OpenSubKey(AppsKey);
        return key?.GetValue("DisplayName") is string;
    }

    /// <summary>"install": kept so that people who try it are pointed to the installer.</summary>
    public static int ExplainInstall()
    {
        Console.Error.WriteLine("To install Floo, run FlooInstall.exe. It contains this program and sets everything up.");
        return 1;
    }

    /// <summary>
    /// "register": run by FlooInstall.exe once the files are in Program Files. With
    /// --keep-settings (an update), the service's options, the firewall rule and the
    /// Ctrl+Alt+Del setting are left exactly as an earlier install made them.
    /// </summary>
    public static int Register(CommandLine options)
    {
        if (!IsElevated())
        {
            Console.Error.WriteLine("This step needs administrator rights. Run FlooInstall.exe, which asks for them.");
            return 1;
        }

        var self = Environment.ProcessPath ?? string.Empty;
        if (!SamePath(self, HostProgram))
        {
            Console.Error.WriteLine($"This step is run by FlooInstall.exe from {Directory}. Run FlooInstall.exe instead.");
            return 1;
        }

        var keep = options.Has("keep-settings");
        var allowFrom = options.Value("allow-from") ?? TailscaleRange;
        foreach (var entry in allowFrom.Split(','))
        {
            if (!IPAddress.TryParse(entry.Split('/')[0], out _))
            {
                throw new UsageException($"--allow-from needs IP addresses separated by commas; \"{entry}\" is not one.");
            }
        }

        var port = options.IntValue("port", Protocol.DefaultPort, 1, 65535);
        var agentFlags = new List<string>();
        if (options.Has("view-only"))
        {
            agentFlags.Add("--view-only");
        }

        if (options.Has("no-clipboard"))
        {
            agentFlags.Add("--no-clipboard");
        }

        if (port != Protocol.DefaultPort)
        {
            agentFlags.AddRange(["--port", port.ToString()]);
        }

        var exists = ServiceExists();
        if (exists)
        {
            Step("Stopping the existing service", () =>
            {
                StopService();
                return "stopped";
            });
        }

        Step("Registering the service to start with Windows", () =>
        {
            var command = $"\"{HostProgram}\" service {string.Join(' ', agentFlags)}".TrimEnd();
            if (keep && exists)
            {
                // Same program path as before; its options (view-only, port and so on) stay as they were.
                Sc("config", HostService.ServiceId, "start=", "auto", "DisplayName=", "Floo Host");
            }
            else
            {
                Sc(exists ? "config" : "create", HostService.ServiceId, "binPath=", command, "start=", "auto", "DisplayName=", "Floo Host");
            }

            Sc("description", HostService.ServiceId, "Lets this PC's owner see and control it from their other PCs on Tailscale. Part of Floo.");
            Sc("failure", HostService.ServiceId, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/30000");
            return exists ? "updated" : "created";
        });

        var ruleExists = keep && Run("netsh", $"advfirewall firewall show rule name=\"{FirewallRule}\"").Code == 0;
        Step(ruleExists ? "Keeping the firewall rule" : $"Allowing TCP port {port} through the firewall from {allowFrom}", () =>
        {
            if (ruleExists)
            {
                return "left as it was";
            }

            Run("netsh", $"advfirewall firewall delete rule name=\"{FirewallRule}\"");
            var (code, output) = Run(
                "netsh",
                $"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow protocol=TCP " +
                $"localport={port} remoteip={allowFrom} program=\"{HostProgram}\" profile=any");
            return code == 0 ? "rule added" : throw new InvalidOperationException($"netsh said: {output.Trim()}");
        });

        if (keep)
        {
            Console.WriteLine("  Ctrl+Alt+Del setting: left as it was.");
        }
        else if (options.Has("no-sas"))
        {
            Console.WriteLine("  Ctrl+Alt+Del: left alone (--no-sas). The viewer will not be able to send it.");
        }
        else
        {
            Step("Allowing services to press Ctrl+Alt+Del", () =>
            {
                var current = SasPolicy.Read();
                if ((current & SasPolicy.Services) != 0)
                {
                    return "already allowed";
                }

                var previous = SasPolicy.Write(current | SasPolicy.Services);
                File.WriteAllText(Path.Combine(Directory, StateFile), $"sasPrevious={previous?.ToString() ?? "none"}");
                return "allowed";
            });
        }

        Step("Listing Floo under Installed apps", () =>
        {
            WriteAppsEntry();
            return "listed";
        });

        Step("Adding Start Menu entries", () =>
        {
            try
            {
                // Start clean, so entries an older version added do not linger after an upgrade.
                if (System.IO.Directory.Exists(StartMenuFolder))
                {
                    System.IO.Directory.Delete(StartMenuFolder, recursive: true);
                }

                System.IO.Directory.CreateDirectory(StartMenuFolder);
                Shortcut("Floo", AppProgram, string.Empty, "Your PCs: connect to one, or let another connect to this one");
                Shortcut("Floo - check this PC", HostProgram, "doctor", "Check the settings a restart depends on");
                return "added";
            }
            catch (Exception e) when (e is COMException or TargetInvocationException or InvalidOperationException)
            {
                return $"skipped ({(e.InnerException ?? e).Message.Trim()})";
            }
        });

        Step("Starting the service", () =>
        {
            Sc("start", HostService.ServiceId);
            return "started";
        });

        // Give the service a moment to start its agent, then show what it reports.
        ControlReply? status = null;
        for (var attempt = 0; attempt < 20 && status is null; attempt++)
        {
            Thread.Sleep(500);
            status = ControlClient.Send("STATUS", out _);
        }

        Console.WriteLine();
        Console.WriteLine(status is { Ok: true }
            ? $"Floo is installed and running. The host reports: {DescribeStatus(status.Fields)}."
            : "Floo is installed, but the host has not answered yet. Open \"Floo - check this PC\" from the Start Menu in a moment.");
        Console.WriteLine();
        Console.WriteLine("Next, from the Start Menu:");
        Console.WriteLine("  Floo                    your PCs: connect to one, and the admin panel");
        Console.WriteLine("  Floo - check this PC    check the settings a restart depends on");
        if (allowFrom == TailscaleRange && !ruleExists)
        {
            Console.WriteLine();
            Console.WriteLine("The firewall rule admits every device on your Tailscale network. Floo's admin panel decides which");
            Console.WriteLine("of your Windows PCs get further: out of the box, all of them. Open Floo to set an admin password.");
        }

        return 0;
    }

    /// <summary>"uninstall": also what the Uninstall button in Settings runs.</summary>
    public static int Uninstall(string[] originalArguments, bool quiet)
    {
        if (!IsElevated())
        {
            return Elevation.RunAgain(originalArguments);
        }

        try
        {
            Step("Closing Floo windows", CloseOpenWindows);

            Step("Stopping and removing the service", () =>
            {
                if (!ServiceExists())
                {
                    return "none installed";
                }

                StopService();
                Sc("delete", HostService.ServiceId);
                return "removed";
            });

            Step("Removing the firewall rule", () =>
            {
                var (code, _) = Run("netsh", $"advfirewall firewall delete rule name=\"{FirewallRule}\"");
                return code == 0 ? "removed" : "none found";
            });

            Step("Putting the Ctrl+Alt+Del setting back", () =>
            {
                var state = Path.Combine(Directory, StateFile);
                if (!File.Exists(state))
                {
                    return "it was not changed by the installer";
                }

                var previous = File.ReadAllText(state).Trim().Replace("sasPrevious=", string.Empty);
                SasPolicy.Restore(int.TryParse(previous, out var value) ? value : null);
                File.Delete(state);
                return "restored";
            });

            Step("Removing Floo from Installed apps and the Start Menu", () =>
            {
                Registry.LocalMachine.DeleteSubKeyTree(AppsKey, throwOnMissingSubKey: false);
                if (System.IO.Directory.Exists(StartMenuFolder))
                {
                    System.IO.Directory.Delete(StartMenuFolder, recursive: true);
                }

                return "removed";
            });

            Step($"Deleting {Directory}", () =>
            {
                if (!File.Exists(HostProgram))
                {
                    return "nothing there";
                }

                // A running program cannot delete its own files, so hand the folder to a command
                // that waits a few seconds for this one to exit and then removes it.
                Process.Start(new ProcessStartInfo(
                    "cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{Directory}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath(),
                })?.Dispose();
                return "will be gone a few seconds after this window closes";
            });

            Console.WriteLine();
            Console.WriteLine("Floo is uninstalled. This PC's key, its admin panel settings and password were kept, so installing");
            Console.WriteLine("again brings them back. To remove those too, delete this folder as administrator:");
            Console.WriteLine(@"  C:\Windows\System32\config\systemprofile\AppData\Local\Floo");
            return 0;
        }
        finally
        {
            if (!quiet)
            {
                ConsoleWindow.PauseIfOwn();
            }
        }
    }

    public static string DescribeStatus(string[] fields) => fields.Length >= 6
        ? $"listening on {fields[0]}, {fields[1]}, running as {(fields[2] == "service" ? "the service" : "an app")}, " +
          $"screen on the {fields[3]} desktop, {fields[4]}, {fields[5]}"
        : string.Join(", ", fields);

    public static bool ServiceExists() => Run("sc.exe", $"query {HostService.ServiceId}").Code == 0;

    public static (int Code, string Output) Run(string program, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException($"Could not start {program}.");

        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    /// <summary>
    /// Writes the registry entry Windows reads to build its list of installed apps: the name
    /// and version shown, and the command the Uninstall button runs.
    /// </summary>
    private static void WriteAppsEntry()
    {
        long bytes = 0;
        foreach (var file in new DirectoryInfo(Directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            bytes += file.Length;
        }

        using var key = Registry.LocalMachine.CreateSubKey(AppsKey, writable: true);
        key.SetValue("DisplayName", "Floo");
        key.SetValue("DisplayVersion", AppInfo.Version);
        key.SetValue("Publisher", "Floo (self-hosted)");
        key.SetValue("Comments", "Self-hosted remote desktop between your own PCs.");
        key.SetValue("InstallLocation", Directory);
        key.SetValue("DisplayIcon", AppProgram);
        key.SetValue("UninstallString", $"\"{HostProgram}\" uninstall");
        key.SetValue("QuietUninstallString", $"\"{HostProgram}\" uninstall --quiet");
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        key.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Closes any open address book from this install, so its program file can be deleted. It may
    /// be in the notification area, with no window to close, so it is asked to exit by signal.
    /// One that does not exit when asked is ended.
    /// </summary>
    private static string CloseOpenWindows()
    {
        var closed = 0;
        using var self = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppProgram)))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is not { } path || !SamePath(path, AppProgram))
                    {
                        continue;
                    }

                    // The signal only reaches this Windows session, and versions before it came in do not listen.
                    if (process.SessionId != self.SessionId || !AddressBookSignals.AskToExit())
                    {
                        process.CloseMainWindow();
                    }

                    if (!process.WaitForExit(3000))
                    {
                        process.Kill();
                        process.WaitForExit(2000);
                    }

                    closed++;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException)
                {
                    // Gone already, or not ours to touch.
                }
            }
        }

        return closed == 0 ? "none open" : $"{closed} closed";
    }

    /// <summary>Creates a Start Menu shortcut through the Windows Script Host, which every Windows has.</summary>
    private static void Shortcut(string name, string target, string arguments, string description)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")
                   ?? throw new InvalidOperationException("Windows Script Host is not available");
        var shell = Activator.CreateInstance(type)!;
        try
        {
            var link = type.InvokeMember(
                "CreateShortcut", BindingFlags.InvokeMethod, null, shell, [Path.Combine(StartMenuFolder, name + ".lnk")])!;
            try
            {
                Set(link, "TargetPath", target);
                Set(link, "Arguments", arguments);
                Set(link, "WorkingDirectory", Directory);
                Set(link, "Description", description);
                link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }

        static void Set(object link, string property, string value) =>
            link.GetType().InvokeMember(property, BindingFlags.SetProperty, null, link, [value]);
    }

    private static void StopService()
    {
        Run("sc.exe", $"stop {HostService.ServiceId}");
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var (_, output) = Run("sc.exe", $"query {HostService.ServiceId}");
            if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                // The service's own program file is released a moment after it reports stopped.
                Thread.Sleep(500);
                return;
            }

            Thread.Sleep(500);
        }

        throw new InvalidOperationException("the service did not stop within 20 seconds");
    }

    /// <summary>Runs sc.exe with each argument passed exactly as given, quotes and spaces included.</summary>
    private static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start sc.exe.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sc {arguments[0]} failed with code {process.ExitCode}: {output.Trim()}");
        }
    }

    private static void Step(string what, Func<string> action)
    {
        Console.Write($"  {what}... ");
        try
        {
            Console.WriteLine(action());
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("FAILED");
            throw new InvalidOperationException($"{what} failed: {e.Message}", e);
        }
    }

    private static bool SamePath(string a, string b) =>
        a.Length > 0 && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Starts this same program again with administrator rights, through the Windows permission prompt.</summary>
internal static class Elevation
{
    public static int RunAgain(string[] arguments)
    {
        var program = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find this program's own path.");
        var start = new ProcessStartInfo(program) { UseShellExecute = true, Verb = "runas" };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            Console.WriteLine("This needs administrator rights. Approve the Windows prompt; the result appears in a new window.");
            using var elevated = Process.Start(start);
            if (elevated is null)
            {
                return 1;
            }

            elevated.WaitForExit();
            return elevated.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            Console.Error.WriteLine("Cancelled at the Windows permission prompt. Nothing was changed.");
            return 1;
        }
    }
}
