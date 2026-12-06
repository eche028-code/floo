using Porthole.Core;
using Porthole.Core.Net;
using Porthole.Core.Security;
using Porthole.Core.Wire;

return await ViewerCli.RunAsync(args);

internal static class ViewerCli
{
    private const string Usage = """
        Porthole viewer: runs on the PC you are sitting at.

          porthole-viewer pair <address> <code> [--port <n>]
              Pair with a host, using the code printed by "porthole-host run --pair".

          porthole-viewer ping <host> [--count <n>]
              Connect to a paired host and measure the round trip. No code needed.

          porthole-viewer list
              Show paired hosts.

          porthole-viewer forget <host>
              Remove a paired host from this PC.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h" or "/?")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }

        try
        {
            var rest = args[1..];
            return args[0].ToLowerInvariant() switch
            {
                "pair" => await PairAsync(CommandLine.Parse(rest, [], ["port"])),
                "ping" => await PingAsync(CommandLine.Parse(rest, [], ["count"])),
                "list" => List(CommandLine.Parse(rest, [], [])),
                "forget" => Forget(CommandLine.Parse(rest, [], [])),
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
        catch (ConnectException e)
        {
            return Fail(e.Message);
        }
        catch (Exception e) when (e is IOException or ProtocolException or InvalidDataException)
        {
            return Fail($"The connection failed: {e.Message}");
        }
    }

    private static async Task<int> PairAsync(CommandLine options)
    {
        if (options.Positionals.Count < 2)
        {
            throw new UsageException("pair needs the host's address and the code it printed.");
        }

        var address = options.Positionals[0];
        var code = string.Concat(options.Positionals.Skip(1)); // tolerate a code typed with spaces
        var port = options.IntValue("port", Protocol.DefaultPort, 1, 65535);

        var directory = AppPaths.DataDirectory("viewer");
        using var identity = DeviceIdentity.LoadOrCreate(directory, "viewer");
        var hosts = OpenHosts(directory);

        var host = await ViewerClient.PairAsync(identity, hosts, DeviceNames.Local, address, port, code);
        Console.WriteLine($"Paired with \"{host.Name}\" at {host.Address}:{host.Port}.");
        Console.WriteLine($"Try it:  porthole-viewer ping {host.Name}");
        return 0;
    }

    private static async Task<int> PingAsync(CommandLine options)
    {
        if (options.Positionals.Count != 1)
        {
            throw new UsageException("ping needs the host's name. See \"porthole-viewer list\".");
        }

        var count = options.IntValue("count", 4, 1, 1000);
        var directory = AppPaths.DataDirectory("viewer");
        var host = OpenHosts(directory).FindByName(options.Positionals[0]);
        if (host is null)
        {
            return Fail($"No paired host is called \"{options.Positionals[0]}\". See \"porthole-viewer list\".");
        }

        using var identity = DeviceIdentity.LoadOrCreate(directory, "viewer");
        await using var session = await ViewerClient.ConnectAsync(identity, host, DeviceNames.Local);
        Console.WriteLine($"Connected to \"{session.HostName}\" at {session.Remote}. Identity verified.");

        var times = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            var elapsed = (await session.PingAsync()).TotalMilliseconds;
            times.Add(elapsed);
            Console.WriteLine($"  reply {i + 1}: {elapsed:F1} ms");
        }

        Console.WriteLine($"Round trip: min {times.Min():F1} ms, average {times.Average():F1} ms, max {times.Max():F1} ms");
        return 0;
    }

    private static int List(CommandLine options)
    {
        if (options.Positionals.Count > 0)
        {
            throw new UsageException("list takes no arguments.");
        }

        var hosts = OpenHosts(AppPaths.DataDirectory("viewer")).Peers;
        if (hosts.Count == 0)
        {
            Console.WriteLine("No paired hosts. Run \"porthole-host run --pair\" on the other PC to get a code.");
            return 0;
        }

        foreach (var host in hosts)
        {
            Console.WriteLine($"{host.Name,-24} {host.Address}:{host.Port}  paired {host.PairedAt.LocalDateTime:yyyy-MM-dd HH:mm}  key {host.KeyHash[..16]}");
        }

        return 0;
    }

    private static int Forget(CommandLine options)
    {
        if (options.Positionals.Count != 1)
        {
            throw new UsageException("forget needs the host's name. See \"porthole-viewer list\".");
        }

        var name = options.Positionals[0];
        if (!OpenHosts(AppPaths.DataDirectory("viewer")).Remove(name))
        {
            return Fail($"No paired host is called \"{name}\".");
        }

        Console.WriteLine($"Forgot \"{name}\".");
        return 0;
    }

    private static TrustStore OpenHosts(string directory) => TrustStore.Open(Path.Combine(directory, "hosts.json"));

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
