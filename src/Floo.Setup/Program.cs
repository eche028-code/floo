using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;

return Setup.Run(args);

/// <summary>
/// FlooInstall.exe. It carries the Floo program files inside itself, unpacks them into
/// Program Files, and then hands over to the unpacked floo-host.exe, which registers the
/// service, the firewall rule, the Installed apps entry and the Start Menu entries.
///
/// Double-clicked, it explains what it will do, asks one question and waits for a yes.
/// With --quiet it asks nothing, for running from a script. With --update, as Floo's own
/// service runs it, it also keeps every setting of the copy it replaces.
///
/// The new files are unpacked beside the old ones first and swapped in only once they are
/// all there; if anything fails, the old files go back and the old service starts again.
/// </summary>
internal static class Setup
{
    private const string ServiceId = "FlooHost";
    private const string KeptFile = "install-state.txt";

    private const string Usage = """
        FlooInstall.exe [--quiet] [--allow-from <ip>[,<ip>...]] [--view-only] [--no-clipboard] [--no-sas]
        FlooInstall.exe --update [--log <file>]

          --quiet          Ask nothing and do not wait at the end.
          --allow-from     Limit the firewall rule to these addresses. Default: the whole Tailscale range.
          --view-only      Viewers can watch this PC but not control it.
          --no-clipboard   Do not share the clipboard.
          --no-sas         Do not change the Windows setting that lets a service press Ctrl+Alt+Del.
          --update         Replace the installed copy and keep all its settings. Implies --quiet.
          --log            Also write everything shown to this file.
        """;

    private sealed class SetupException(string message) : Exception(message);

    private sealed record Options(
        bool Quiet,
        string? AllowFrom,
        bool ViewOnly,
        bool NoClipboard,
        bool NoSas,
        string? ExtractOnly,
        bool Update = false,
        string? Log = null);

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

        using var log = options.Log is { } logPath ? OpenLog(logPath) : null;
        var quiet = options.Quiet || options.Update;
        var version = typeof(Setup).Assembly.GetName().Version?.ToString(3) ?? "?";
        var target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Floo");
        TrySetTitle($"Floo {version} setup");

        var code = 1;
        string? failure = null;
        try
        {
            Console.WriteLine($"Floo {version} setup{(options.Update ? ", updating the installed copy" : string.Empty)}");
            Console.WriteLine();
            if (!options.Update)
            {
                Introduce(target, options);
            }

            if (!quiet)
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

            var staging = target + ".new";
            Step("Unpacking the new files", () =>
            {
                staging = FileSwap.FreshFolder(staging);
                return $"{Extract(payload, staging)} files";
            });

            var hadService = Run("sc.exe", $"query {ServiceId}").Code == 0;
            Step("Stopping a running copy", StopService);

            string backup;
            try
            {
                backup = string.Empty;
                Step($"Putting them in {target}", () =>
                {
                    backup = FileSwap.Replace(target, staging, KeptFile);
                    return "done";
                });
            }
            catch (SwapException e)
            {
                FileSwap.Discard(staging);
                throw new SetupException(e.Message + (hadService ? Restart() : string.Empty));
            }

            code = Register(target, options, log is not null);
            if (code != 0 && hadService)
            {
                // Better a running service with the new files than none at all; the log says what failed.
                Run("sc.exe", $"start {ServiceId}");
            }

            Step("Removing the previous version's files", () => FileSwap.Discard(backup));
            FileSwap.Discard(staging);
            if (code != 0)
            {
                failure = $"the last step ended with code {code}";
            }
        }
        catch (SetupException e)
        {
            failure = e.Message;
            Console.Error.WriteLine();
            Console.Error.WriteLine(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            failure = e.Message;
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Setup failed: {e.Message}");
        }
        finally
        {
            // One line Floo's update service reads back to tell whoever asked how it went.
            if (log is not null)
            {
                Console.WriteLine();
                Console.WriteLine(failure is null ? $"RESULT\tok\t{version}" : $"RESULT\tfailed\t{failure.ReplaceLineEndings(" ")}");
            }

            if (!quiet)
            {
                Console.WriteLine();
                Console.Write("Press Enter to close this window.");
                Console.ReadLine();
            }
        }

        return code;
    }

    private static void Introduce(string target, Options options)
    {
        Console.WriteLine("Floo lets you see and control this PC from your other Windows PCs on Tailscale, and them from this one.");
        Console.WriteLine("Setup will:");
        Console.WriteLine($"  - copy the program to {target}");
        Console.WriteLine("  - add a Windows service, \"Floo Host\", that starts with Windows so this PC can be reached");
        Console.WriteLine("    even before anyone signs in, and installs Floo updates when you ask for them");
        Console.WriteLine("  - add one firewall rule for incoming connections on TCP port 38417");
        if (!options.NoSas)
        {
            Console.WriteLine("  - let that service press Ctrl+Alt+Del when you ask it to from another PC");
        }

        Console.WriteLine("  - list Floo under Settings > Apps > Installed apps, and in the Start Menu");
        Console.WriteLine();
        Console.WriteLine("Out of the box every Windows PC on your Tailscale network may connect. To limit that, open Floo");
        Console.WriteLine("afterwards and choose \"Admin panel\"; the first time, it asks you to choose a password for it.");
        Console.WriteLine();
    }

    /// <summary>Starts the old service again after a failed swap, and says so for the message.</summary>
    private static string Restart() =>
        Run("sc.exe", $"start {ServiceId}").Code == 0
            ? " The previous version is running again."
            : " The previous version could not be started again; run FlooInstall.exe to repair it.";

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
                case "--update":
                    options = options with { Update = true };
                    break;
                case "--log" when i + 1 < args.Length:
                    options = options with { Log = args[++i] };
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

        if (options.Update && (options.AllowFrom is not null || options.ViewOnly || options.NoClipboard || options.NoSas))
        {
            throw new SetupException("--update keeps the installed settings, so it takes no other settings.");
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
        Console.WriteLine("on your Tailscale network; either way, Floo's admin panel decides which PCs get any further.");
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

    private static int Extract(Stream payload, string target)
    {
        var root = Path.GetFullPath(target);
        Directory.CreateDirectory(root);
        payload.Position = 0;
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

    /// <summary>Hands over to the unpacked program, which prints its own steps into this window (and the log).</summary>
    private static int Register(string target, Options options, bool logging)
    {
        var start = new ProcessStartInfo(Path.Combine(target, "floo-host.exe")) { UseShellExecute = false };
        start.ArgumentList.Add("register");
        if (options.Update)
        {
            start.ArgumentList.Add("--keep-settings");
        }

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

        if (logging)
        {
            // Its output goes through this program, so that the log gets it too.
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.CreateNoWindow = true;
        }

        try
        {
            using var process = Process.Start(start) ?? throw new SetupException("Could not start the unpacked program.");
            if (logging)
            {
                process.OutputDataReceived += (_, e) => Forward(e.Data, Console.Out);
                process.ErrorDataReceived += (_, e) => Forward(e.Data, Console.Error);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }

            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new SetupException($"Could not start the unpacked program: {e.Message}");
        }

        static void Forward(string? line, TextWriter to)
        {
            if (line is not null)
            {
                to.WriteLine(line);
            }
        }
    }

    /// <summary>Copies everything written to the console into <paramref name="path"/> as well, appending.</summary>
    private static StreamWriter OpenLog(string path)
    {
        var file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
        Console.SetOut(TextWriter.Synchronized(new Tee(Console.Out, file)));
        Console.SetError(TextWriter.Synchronized(new Tee(Console.Error, file)));
        return file;
    }

    private sealed class Tee(TextWriter console, TextWriter file) : TextWriter
    {
        public override Encoding Encoding => console.Encoding;

        public override void Write(char value)
        {
            Both(w => w.Write(value));
        }

        public override void Write(string? value)
        {
            Both(w => w.Write(value));
        }

        public override void WriteLine(string? value)
        {
            Both(w => w.WriteLine(value));
        }

        public override void Flush()
        {
            Both(w => w.Flush());
        }

        private void Both(Action<TextWriter> write)
        {
            foreach (var writer in new[] { console, file })
            {
                try
                {
                    write(writer);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    // No console when run by the service, or the log went away: the other still gets it.
                }
            }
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
        catch (Exception e) when (e is SetupException or SwapException)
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
