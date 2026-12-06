using System.ServiceProcess;
using System.Text.Json;
using System.Text.RegularExpressions;
using Floo.Core.Net;

namespace Floo.Host;

/// <summary>
/// Checks the things outside Floo that decide whether this PC can be reached after a
/// restart with nobody at it. Reads settings only; changes nothing.
/// </summary>
internal static partial class Doctor
{
    public static int Run()
    {
        var problems = 0;

        void Report(bool? ok, string what, string detail)
        {
            Console.WriteLine($"  {(ok is null ? "NOTE" : ok.Value ? "OK  " : "FIX ")}  {what}: {detail}");
            problems += ok == false ? 1 : 0;
        }

        Console.WriteLine("Floo service");
        var (installed, running, automatic) = ServiceState();
        Report(installed, "Installed", installed ? "yes" : "no. Run FlooInstall.exe.");
        if (installed)
        {
            Report(running, "Running", running ? "yes" : "no. Start it with \"sc start FlooHost\" as administrator.");
            Report(automatic, "Starts with Windows", automatic ? "yes" : "no. Run FlooInstall.exe again.");
            Report(
                Installer.IsListedInApps(),
                "Listed in Installed apps",
                Installer.IsListedInApps() ? "yes, with an Uninstall button" : "no. Run FlooInstall.exe again.");
        }

        var status = ControlClient.Send("STATUS", out var problem);
        if (status is { Ok: true })
        {
            Report(true, "Host answering", Installer.DescribeStatus(status.Fields));
        }
        else if (problem == "access denied")
        {
            Report(null, "Host answering", "it is running. Its details are shown to administrators only; \"floo-host status\" asks for the rights.");
        }
        else
        {
            Report(installed ? false : null, "Host answering", "no host is running on this PC right now.");
        }

        var (_, firewall) = Installer.Run("netsh", $"advfirewall firewall show rule name=\"{Installer.FirewallRule}\"");
        var hasRule = firewall.Contains(Installer.FirewallRule, StringComparison.OrdinalIgnoreCase);
        var scope = RemoteAddresses().Match(firewall);
        Report(
            installed ? hasRule : null,
            "Firewall rule",
            hasRule
                ? $"present{(scope.Success ? $", admits {scope.Groups[1].Value.Trim()}" : string.Empty)}"
                : "none. The installer adds one; without it other PCs cannot connect.");

        Report(
            installed ? (SasPolicy.Read() & SasPolicy.Services) != 0 : null,
            "Ctrl+Alt+Del",
            (SasPolicy.Read() & SasPolicy.Services) != 0
                ? "services may press it"
                : "Windows is not set to let services press it. The installer sets this unless told not to.");

        Console.WriteLine();
        Console.WriteLine("Tailscale");
        var address = TailscaleAddress.FindLocal();
        Report(address is not null, "Connected", address?.ToString() ?? "no Tailscale address on this PC. Start Tailscale and sign in.");

        var service = TailscaleService.Read();
        Report(
            service switch
            {
                TailscaleServiceState.Running => true,
                TailscaleServiceState.Disabled => false,
                _ => null,
            },
            "Service",
            service switch
            {
                TailscaleServiceState.Running => "running. If it stops, Floo's service starts it again after a minute.",
                TailscaleServiceState.Stopped => "stopped. Floo's service starts it again once it has been stopped for a minute.",
                TailscaleServiceState.Changing => "starting or stopping.",
                TailscaleServiceState.Disabled => "disabled in Services, so it never starts and Floo leaves it alone. Set it to Automatic.",
                _ => "not installed.",
            });

        var tailscale = FindTailscale();
        if (tailscale is null)
        {
            Report(null, "Settings", "tailscale.exe was not found, so its settings could not be read.");
        }
        else
        {
            var unattended = ReadUnattended(tailscale);
            Report(
                unattended,
                "Runs before sign-in",
                unattended switch
                {
                    true => "yes (\"Run unattended\" is on)",
                    false => "no. Turn on \"Run unattended\" in the Tailscale menu, under Preferences. " +
                             "Without it there is no route to this PC until someone signs in.",
                    null => "could not be read. Check that \"Run unattended\" is ticked in the Tailscale menu.",
                });

            var (known, expiry) = ReadKeyExpiry(tailscale);
            Report(
                known ? expiry is null : null,
                "Key expiry",
                !known
                    ? "could not be read. In the Tailscale admin console, disable key expiry for this PC."
                    : expiry is null
                        ? "off, so this PC stays on your network indefinitely"
                        : $"this PC drops off your network on {expiry.Value.LocalDateTime:d MMM yyyy} " +
                          $"({(expiry.Value - DateTimeOffset.Now).TotalDays:F0} days). Disable key expiry for it in the Tailscale admin console.");
        }

        Console.WriteLine();
        Console.WriteLine("Power");
        ReportTimeout(Report, "STANDBYIDLE", "Sleep on mains power", "Settings > System > Power > Screen and sleep");
        ReportTimeout(Report, "HIBERNATEIDLE", "Hibernate on mains power", "Control Panel > Power Options > advanced settings");

        Console.WriteLine();
        Console.WriteLine("Check these yourself; Floo cannot see them");
        Report(null, "BitLocker start-up PIN", "if one is set, the PC waits for it at power-on and nothing can connect until it is typed.");
        Report(null, "Power cuts", "set the BIOS to power on when mains returns if you want the PC back after an outage.");
        Report(null, "Lid and display", "a laptop with its lid closed, or a PC with no monitor attached, may have no screen to share.");

        Console.WriteLine();
        Console.WriteLine(problems == 0
            ? "Nothing needs fixing."
            : $"{problems} item(s) marked FIX need attention before this PC can be relied on after a restart.");
        return problems == 0 ? 0 : 1;
    }

    private static void ReportTimeout(Action<bool?, string, string> report, string setting, string what, string where)
    {
        // powercfg prints the mains value and then the battery value, each as 0x followed by eight digits.
        // Matching the numbers rather than the labels keeps this working on non-English Windows.
        var (code, output) = Installer.Run("powercfg", $"/query SCHEME_CURRENT SUB_SLEEP {setting}");
        var values = HexValues().Matches(output);
        if (code != 0 || values.Count < 2)
        {
            report(null, what, "could not be read.");
            return;
        }

        var seconds = Convert.ToInt32(values[^2].Value, 16);
        report(
            seconds == 0,
            what,
            seconds == 0 ? "never" : $"after {seconds / 60} minutes. Set it to Never in {where}, or the PC will stop answering.");
    }

    private static (bool Installed, bool Running, bool Automatic) ServiceState()
    {
        try
        {
            using var service = new ServiceController(HostService.ServiceId);
            return (true, service.Status == ServiceControllerStatus.Running, service.StartType == ServiceStartMode.Automatic);
        }
        catch (InvalidOperationException)
        {
            return (false, false, false);
        }
    }

    private static string? FindTailscale()
    {
        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        return File.Exists(installed) ? installed : null;
    }

    /// <summary>"Run unattended" appears in Tailscale's preferences as ForceDaemon.</summary>
    private static bool? ReadUnattended(string tailscale)
    {
        try
        {
            var (code, output) = Installer.Run(tailscale, "debug prefs");
            if (code != 0)
            {
                return null;
            }

            using var json = JsonDocument.Parse(output);
            return json.RootElement.TryGetProperty("ForceDaemon", out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static (bool Known, DateTimeOffset? Expiry) ReadKeyExpiry(string tailscale)
    {
        try
        {
            var (code, output) = Installer.Run(tailscale, "status --json");
            if (code != 0)
            {
                return (false, null);
            }

            using var json = JsonDocument.Parse(output);
            if (!json.RootElement.TryGetProperty("Self", out var self))
            {
                return (false, null);
            }

            // No KeyExpiry field means expiry is disabled for this device.
            return self.TryGetProperty("KeyExpiry", out var expiry) && expiry.TryGetDateTimeOffset(out var when)
                ? (true, when)
                : (true, null);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, null);
        }
    }

    [GeneratedRegex("0x[0-9a-fA-F]{8}")]
    private static partial Regex HexValues();

    [GeneratedRegex(@"RemoteIP:\s*(.+)")]
    private static partial Regex RemoteAddresses();
}
