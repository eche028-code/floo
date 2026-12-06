using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Floo.Core.Net;

/// <summary>A device on this PC's Tailscale network, as Tailscale describes it.</summary>
/// <param name="Name">The device's own computer name.</param>
/// <param name="DnsName">Its full MagicDNS name, without the trailing dot, or null.</param>
/// <param name="Address">Its Tailscale IPv4 address.</param>
/// <param name="Os">The operating system Tailscale reports, such as "windows".</param>
/// <param name="Online">Whether Tailscale currently sees it as connected.</param>
/// <param name="IsSelf">True for this PC.</param>
public sealed record TailnetDevice(string Name, string? DnsName, IPAddress Address, string Os, bool Online, bool IsSelf)
{
    public bool IsWindows => string.Equals(Os, "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="name"/> is this device's computer name or the first part of its MagicDNS name.</summary>
    public bool IsCalled(string name) =>
        string.Equals(Name, name, StringComparison.OrdinalIgnoreCase) ||
        (DnsName is not null && string.Equals(DnsName.Split('.')[0], name, StringComparison.OrdinalIgnoreCase));
}

/// <param name="Running">False when Tailscale is installed but stopped or signed out.</param>
/// <param name="Self">This PC, when Tailscale knows it.</param>
/// <param name="Peers">The other devices on the network.</param>
public sealed record TailnetSnapshot(bool Running, TailnetDevice? Self, IReadOnlyList<TailnetDevice> Peers);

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
        if (element.TryGetProperty("TailscaleIPs", out var addresses) && addresses.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in addresses.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    IPAddress.TryParse(item.GetString(), out var parsed) &&
                    TailscaleAddress.IsTailscale(parsed))
                {
                    address = parsed;
                    break;
                }
            }
        }

        if (address is null)
        {
            return null;
        }

        var dnsName = Text(element, "DNSName")?.TrimEnd('.');
        var name = Text(element, "HostName");
        if (string.IsNullOrWhiteSpace(name) || name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            name = string.IsNullOrEmpty(dnsName) ? address.ToString() : dnsName.Split('.')[0];
        }

        var online = element.TryGetProperty("Online", out var onlineElement) && onlineElement.ValueKind == JsonValueKind.True;
        return new TailnetDevice(
            Wire.DeviceNames.Clean(name),
            string.IsNullOrEmpty(dnsName) ? null : dnsName,
            address,
            Text(element, "OS") ?? string.Empty,
            online || isSelf,
            isSelf);
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
