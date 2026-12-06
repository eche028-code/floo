using System.Diagnostics;
using System.IO.Compression;
using System.Net;

return Setup.Run(args);

/// <summary>
/// FlooInstall.exe. It carries the Floo program files inside itself, unpacks them into
/// Program Files, and then hands over to the unpacked floo-host.exe, which registers the
/// service, the firewall rule, the Installed apps entry and the Start Menu entries.
///
/// Double-clicked, it explains what it will do, asks one question and waits for a yes.
/// With --quiet it asks nothing, for running from a script.
/// </summary>
internal static class Setup
{
    private const string ServiceId = "FlooHost";
    private const string KeptFile = "install-state.txt";

    private const string Usage = """
        FlooInstall.exe [--quiet] [--allow-from <ip>[,<ip>...]] [--view-only] [--no-clipboard] [--no-sas]

          --quiet          Ask nothing and do not wait at the end.
          --allow-from     Limit the firewall rule to these addresses. Default: the whole Tailscale range.
          --view-only      Viewers can watch this PC but not control it.
          --no-clipboard   Do not share the clipboard.
          --no-sas         Do not change the Windows setting that lets a service press Ctrl+Alt+Del.
        """;

    private sealed class SetupException(string message) : Exception(message);

    private sealed record Options(
        bool Quiet, string? AllowFrom, bool ViewOnly, bool NoClipboard, bool NoSas, string? ExtractOnly);

    public static int Run(string[] args)
    {
        Options options;
        try
        {
            options = Parse(args);
        }
        catch (SetupException e)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 2;
        }

        using var payload = typeof(Setup).Assembly.GetManifestResourceStream("payload.zip");
        if (payload is null)
        {
            Console.Error.WriteLine("This copy of the installer was built without the program files, so it has nothing to install.");
            return 1;
        }

        // For testing the packaging: unpack somewhere and stop. Not part of a normal install.
        if (options.ExtractOnly is { } folder)
        {
            Console.WriteLine($"Unpacked {Extract(payload, folder)} files to {folder}.");
            return 0;
        }

        var version = typeof(Setup).Assembly.GetName().Version?.ToString(3) ?? "?";
        var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Floo");
        TrySetTitle($"Floo {version} setup");

        var code = 1;
        try
        {
            Console.WriteLine($"Floo {version} setup");
            Console.WriteLine();
            Console.WriteLine("Floo lets you see and control this PC from your other paired PCs, and them from this one.");
            Console.WriteLine("Setup will:");
            Console.WriteLine($"  - copy the program to {target}");
            Console.WriteLine("  - add a Windows service, \"Floo Host\", that starts with Windows so this PC can be reached");
            Console.WriteLine("    even before anyone signs in");
            Console.WriteLine("  - add one firewall rule for incoming connections on TCP port 38417");
            if (!options.NoSas)
            {
                Console.WriteLine("  - let that service press Ctrl+Alt+Del when you ask it to from another PC");
            }

            Console.WriteLine("  - list Floo under Settings > Apps > Installed apps, and in the Start Menu");
            Console.WriteLine();
            Console.WriteLine("Nobody can connect until you pair another PC with this one afterwards.");
            Console.WriteLine();

            if (!options.Quiet)
            {
                if (options.AllowFrom is null)
                {
                    options = options with { AllowFrom = AskWhoMayConnect() };
                }

                Console.Write("Install now? [Y/n] ");
                var answer = Console.ReadLine()?.Trim() ?? "n";
                if (answer.Length > 0 && !answer.StartsWith('y') && !answer.StartsWith('Y'))
                {
                    Console.WriteLine("Nothing was changed.");
                    return 0;
                }

                Console.WriteLine();
            }

            Step("Stopping a running copy", StopService);
            Step($"Copying files to {target}", () =>
            {
                Clean(target);
                return $"{Extract(payload, target)} files";
            });

            code = Register(target, options);
        }
        catch (SetupException e)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(e.Message);
        }
        finally
        {
            if (!options.Quiet)
            {
                Console.WriteLine();
                Console.Write("Press Enter to close this window.");
                Console.ReadLine();
            }
        }

        return code;
    }

    private static Options Parse(string[] args)
    {
        var options = new Options(false, null, false, false, false, null);
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--quiet":
                    options = options with { Quiet = true };
                    break;
                case "--view-only":
                    options = options with { ViewOnly = true };
                    break;
                case "--no-clipboard":
                    options = options with { NoClipboard = true };
                    break;
                case "--no-sas":
                    options = options with { NoSas = true };
                    break;
                case "--allow-from" when i + 1 < args.Length:
                    options = options with { AllowFrom = CheckAddresses(args[++i]) ?? throw new SetupException($"\"{args[i]}\" is not a list of IP addresses.") };
                    break;
                case "--extract-only" when i + 1 < args.Length:
                    options = options with { ExtractOnly = args[++i] };
                    break;
                default:
                    throw new SetupException($"Unknown option \"{args[i]}\".");
            }
        }

        return options;
    }

    /// <summary>Returns the list tidied up, or null if any entry is not an IP address (optionally with /prefix).</summary>
    private static string? CheckAddresses(string text)
    {
        var entries = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return entries.Length > 0 && entries.All(entry => IPAddress.TryParse(entry.Split('/')[0], out _))
            ? string.Join(',', entries)
            : null;
    }

    private static string? AskWhoMayConnect()
    {
        Console.WriteLine("Which PCs will control this one? Type their Tailscale addresses (they start with 100.),");
        Console.WriteLine("separated by commas, and the firewall will admit only those. Leave it empty to admit any device");
        Console.WriteLine("on your Tailscale network; either way, only devices you pair can get any further.");
        while (true)
        {
            Console.Write("Address: ");
            var answer = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(answer))
            {
                Console.WriteLine();
                return null;
            }

            if (CheckAddresses(answer) is { } addresses)
            {
                Console.WriteLine();
                return addresses;
            }

            Console.WriteLine("That is not a list of IP addresses. Example: 100.101.102.103, 100.64.0.7");
        }
    }

    private static string StopService()
    {
        if (Run("sc.exe", $"query {ServiceId}").Code != 0)
        {
            return "none running";
        }

        Run("sc.exe", $"stop {ServiceId}");
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (Run("sc.exe", $"query {ServiceId}").Output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                Thread.Sleep(1000); // its files are released a moment after it reports stopped
                return "stopped";
            }

            Thread.Sleep(500);
        }

        throw new SetupException("The Floo service did not stop within 20 seconds. Restart the PC and run setup again.");
    }

    /// <summary>Removes the previous version's files so none linger, keeping the installer's own note.</summary>
    private static void Clean(string target)
    {
        if (!Directory.Exists(target))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file).Equals(KeptFile, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new SetupException(
                    $"Could not replace {Path.GetFileName(file)} because it is in use. Close any open Floo windows and run setup again.");
            }
        }
    }

    private static int Extract(Stream payload, string target)
    {
        var root = Path.GetFullPath(target);
        Directory.CreateDirectory(root);
        using var archive = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        var count = 0;
        foreach (var entry in archive.Entries)
        {
            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));

            // Refuse any entry that would land outside the target folder.
            if (!destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new SetupException($"The installer's contents are damaged (unexpected path \"{entry.FullName}\").");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            try
            {
                entry.ExtractToFile(destination, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new SetupException($"Could not write {destination}: {e.Message}");
            }

            count++;
        }

        return count;
    }

    /// <summary>Hands over to the unpacked program, which prints its own steps into this window.</summary>
    private static int Register(string target, Options options)
    {
        var start = new ProcessStartInfo(Path.Combine(target, "floo-host.exe")) { UseShellExecute = false };
        start.ArgumentList.Add("register");
        if (options.AllowFrom is { } addresses)
        {
            start.ArgumentList.Add("--allow-from");
            start.ArgumentList.Add(addresses);
        }

        if (options.ViewOnly)
        {
            start.ArgumentList.Add("--view-only");
        }

        if (options.NoClipboard)
        {
            start.ArgumentList.Add("--no-clipboard");
        }

        if (options.NoSas)
        {
            start.ArgumentList.Add("--no-sas");
        }

        try
        {
            using var process = Process.Start(start) ?? throw new SetupException("Could not start the unpacked program.");
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new SetupException($"Could not start the unpacked program: {e.Message}");
        }
    }

    private static (int Code, string Output) Run(string program, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            }) ?? throw new SetupException($"Could not start {program}.");

            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new SetupException($"Could not start {program}: {e.Message}");
        }
    }

    private static void Step(string what, Func<string> action)
    {
        Console.Write($"  {what}... ");
        try
        {
            Console.WriteLine(action());
        }
        catch (SetupException)
        {
            Console.WriteLine("FAILED");
            throw;
        }
    }

    private static void TrySetTitle(string title)
    {
        try
        {
            Console.Title = title;
        }
        catch (IOException)
        {
        }
    }
}
