using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Floo.Core.Net;

/// <summary>A device on this PC's Tailscale network, as Tailscale describes it.</summary>
/// <param name="Name">
/// What to call it: the machine name it was given in Tailscale's admin console, tidied
/// ("gwelup-server" becomes "Gwelup Server"); or, if it was never renamed there, its own
/// computer name. See <see cref="Tailnet.FriendlyName"/>.
/// </param>
/// <param name="DnsName">Its full MagicDNS name, without the trailing dot, or null.</param>
/// <param name="Address">Its Tailscale IPv4 address.</param>
/// <param name="Os">The operating system Tailscale reports, such as "windows".</param>
/// <param name="Online">Whether Tailscale currently sees it as connected.</param>
/// <param name="IsSelf">True for this PC.</param>
/// <param name="Id">Tailscale's stable ID for the device. It survives renames and address changes.</param>
/// <param name="IsShared">True for a device shared in from somebody else's Tailscale network.</param>
/// <param name="RoutesOthers">
/// True for a subnet router: traffic it forwards from other machines arrives with its address,
/// so a connection from it says nothing about which machine is really at the other end.
/// </param>
/// <param name="ComputerName">The name Windows (or the device's own system) gives it, when it reports one.</param>
public sealed record TailnetDevice(
    string Name,
    string? DnsName,
    IPAddress Address,
    string Os,
    bool Online,
    bool IsSelf,
    string Id = "",
    bool IsShared = false,
    bool RoutesOthers = false,
    string? ComputerName = null)
{
    public bool IsWindows => string.Equals(Os, "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One of this person's own Windows PCs: the kind of device Floo connects to and lets in.
    /// Phones, Linux gateways, shared-in devices and subnet routers are not.
    /// </summary>
    public bool IsNetworkPc => IsWindows && !IsShared && !RoutesOthers;

    /// <summary>True when <paramref name="name"/> is what Floo calls it, its computer name, or the first part of its MagicDNS name.</summary>
    public bool IsCalled(string name) =>
        string.Equals(Name, name, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ComputerName, name, StringComparison.OrdinalIgnoreCase) ||
        (DnsName is not null && string.Equals(DnsName.Split('.')[0], name, StringComparison.OrdinalIgnoreCase));
}

/// <param name="Running">False when Tailscale is installed but stopped or signed out.</param>
/// <param name="Self">This PC, when Tailscale knows it.</param>
/// <param name="Peers">The other devices on the network.</param>
public sealed record TailnetSnapshot(bool Running, TailnetDevice? Self, IReadOnlyList<TailnetDevice> Peers)
{
    /// <summary>The device, this PC included, that has <paramref name="address"/>, or null.</summary>
    public TailnetDevice? Find(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return Self?.Address.Equals(address) == true ? Self : Peers.FirstOrDefault(p => p.Address.Equals(address));
    }
}

/// <summary>
/// Reads the device list from the Tailscale program on this PC. Nothing is sent to any other
/// device: Tailscale already knows its network and answers from memory.
/// </summary>
public static class Tailnet
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>The Tailscale command-line program, or null when Tailscale is not installed.</summary>
    public static string? FindProgram()
    {
        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        return File.Exists(installed) ? installed : null;
    }

    /// <summary>Asks Tailscale for its device list. Returns null when Tailscale is missing or does not answer.</summary>
    public static async Task<TailnetSnapshot?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var program = FindProgram();
        if (program is null)
        {
            return null;
        }

        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("status");
        start.ArgumentList.Add("--json");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        Process? process = null;
        try
        {
            process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            _ = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return Parse(await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or JsonException or InvalidOperationException or IOException)
        {
            return null;
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                process.Dispose();
            }
        }
    }

    /// <summary>Reads the output of "tailscale status --json".</summary>
    public static TailnetSnapshot Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var running = root.TryGetProperty("BackendState", out var state) &&
                      state.ValueKind == JsonValueKind.String &&
                      state.GetString() == "Running";

        var self = root.TryGetProperty("Self", out var selfElement) ? ReadDevice(selfElement, isSelf: true) : null;

        var peers = new List<TailnetDevice>();
        if (root.TryGetProperty("Peer", out var peerMap) && peerMap.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in peerMap.EnumerateObject())
            {
                if (ReadDevice(entry.Value, isSelf: false) is { } device)
                {
                    peers.Add(device);
                }
            }
        }

        return new TailnetSnapshot(running, self, peers);
    }

    private static TailnetDevice? ReadDevice(JsonElement element, bool isSelf)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        IPAddress? address = null;
        var own = new List<IPAddress>();
        if (element.TryGetProperty("TailscaleIPs", out var addresses) && addresses.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in addresses.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && IPAddress.TryParse(item.GetString(), out var parsed))
                {
                    own.Add(parsed);
                    if (address is null && TailscaleAddress.IsTailscale(parsed))
                    {
                        address = parsed;
                    }
                }
            }
        }

        if (address is null)
        {
            return null;
        }

        var dnsName = Text(element, "DNSName")?.TrimEnd('.');
        var computerName = Text(element, "HostName")?.Trim();
        if (string.IsNullOrEmpty(computerName) || computerName.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            computerName = null;
        }

        var name = FriendlyName(computerName, string.IsNullOrEmpty(dnsName) ? null : dnsName.Split('.')[0]) ?? address.ToString();
        var online = element.TryGetProperty("Online", out var onlineElement) && onlineElement.ValueKind == JsonValueKind.True;
        var shared = element.TryGetProperty("ShareeNode", out var sharee) && sharee.ValueKind == JsonValueKind.True;
        return new TailnetDevice(
            Wire.DeviceNames.Clean(name),
            string.IsNullOrEmpty(dnsName) ? null : dnsName,
            address,
            Text(element, "OS") ?? string.Empty,
            online || isSelf,
            isSelf,
            Text(element, "ID") ?? string.Empty,
            shared,
            RoutesOthers(element, own),
            computerName is null ? null : Wire.DeviceNames.Clean(computerName));
    }

    /// <summary>
    /// What to call a device. Tailscale names each machine after its computer name, made fit
    /// for a web address ("Acuity_Server" becomes "acuity-server"), unless someone renames it in
    /// Tailscale's admin console. A renamed machine is called by that name, with its hyphens
    /// turned into spaces and each word capitalised: "gwelup-server" becomes "Gwelup Server".
    /// One that was never renamed keeps its computer name as Windows has it, such as "MSI".
    /// </summary>
    /// <param name="computerName">The device's own name for itself, or null.</param>
    /// <param name="machineName">The first part of its MagicDNS name: its machine name in Tailscale, or null.</param>
    /// <returns>The name, or null when there is neither.</returns>
    public static string? FriendlyName(string? computerName, string? machineName)
    {
        if (string.IsNullOrWhiteSpace(machineName))
        {
            return string.IsNullOrWhiteSpace(computerName) ? null : computerName;
        }

        if (computerName is not null && AsMachineName(computerName) == machineName.ToLowerInvariant())
        {
            return computerName;
        }

        return string.Join(' ', machineName
            .Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
    }

    /// <summary>A computer name as Tailscale makes it into a machine name: lower case, other characters as single hyphens.</summary>
    private static string AsMachineName(string computerName)
    {
        var made = new StringBuilder(computerName.Length);
        foreach (var c in computerName.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                made.Append(c);
            }
            else if (made.Length > 0 && made[^1] != '-')
            {
                made.Append('-');
            }
        }

        return made.ToString().TrimEnd('-');
    }

    /// <summary>
    /// True when the device carries traffic for addresses other than its own: a subnet router.
    /// Tailscale lists those routes as the device's primary routes, and as allowed addresses wider
    /// than the device's own.
    /// </summary>
    private static bool RoutesOthers(JsonElement element, List<IPAddress> own)
    {
        if (element.TryGetProperty("PrimaryRoutes", out var routes) &&
            routes.ValueKind == JsonValueKind.Array &&
            routes.GetArrayLength() > 0)
        {
            return true;
        }

        if (!element.TryGetProperty("AllowedIPs", out var allowed) || allowed.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in allowed.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (text is null || !IPNetwork.TryParse(text, out var network))
            {
                continue;
            }

            var single = network.PrefixLength == (network.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
            if (!single || !own.Contains(network.BaseAddress))
            {
                return true;
            }
        }

        return false;
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
