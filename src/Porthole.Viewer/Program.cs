using Porthole.Core;
using Porthole.Core.Clipboard;
using Porthole.Core.Net;
using Porthole.Core.Security;
using Porthole.Core.Wire;
using Porthole.Desktop;
using Porthole.Viewer;

return await ViewerCli.RunAsync(args);

internal static class ViewerCli
{
    private const string Usage = """
        Porthole viewer: runs on the PC you are sitting at.

          porthole-viewer pair <address> <code> [--port <n>]
              Pair with a host, using the code printed by "porthole-host run --pair".

          porthole-viewer connect <host> [--view-only] [--no-clipboard] [--mbps <n>] [--fps <n>]
              Open a window showing the host's screen and control it with this
              PC's mouse and keyboard. Text and pictures copied on either PC are
              shared while connected. With --view-only, watch without controlling
              or sharing the clipboard. With --no-clipboard, keep clipboards separate.

          porthole-viewer ping <host> [--count <n>]
              Connect to a paired host and measure the round trip. No code needed.

          porthole-viewer watch <host> [--seconds <n>] [--stress]
              Receive the host's screen without showing it and print speeds.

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
                "connect" => await ConnectAsync(CommandLine.Parse(rest, ["view-only", "no-clipboard"], ["seconds", "mbps", "fps"])),
                "watch" => await WatchAsync(CommandLine.Parse(rest, ["stress"], ["seconds", "mbps", "fps"])),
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

    /// <summary>Opens the window that shows the host's screen and sends it this PC's mouse and keyboard.</summary>
    private static async Task<int> ConnectAsync(CommandLine options)
    {
        if (options.Positionals.Count != 1)
        {
            throw new UsageException("connect needs the host's name. See \"porthole-viewer list\".");
        }

        var fps = options.IntValue("fps", 60, 5, 60);
        var mbps = options.IntValue("mbps", 8, 1, 50);
        var closeAfter = options.IntValue("seconds", 0, 0, 86_400);

        var directory = AppPaths.DataDirectory("viewer");
        var host = OpenHosts(directory).FindByName(options.Positionals[0]);
        if (host is null)
        {
            return Fail($"No paired host is called \"{options.Positionals[0]}\". See \"porthole-viewer list\".");
        }

        using var identity = DeviceIdentity.LoadOrCreate(directory, "viewer");
        using var receiver = new VideoReceiver();
        await using var session = await ViewerClient.ConnectAsync(identity, host, DeviceNames.Local, receiver);
        receiver.Attach(session);
        session.StartKeepAlive(TimeSpan.FromSeconds(2));

        var viewOnly = options.Has("view-only");
        if (!viewOnly && string.Equals(session.HostName, DeviceNames.Local, StringComparison.OrdinalIgnoreCase))
        {
            viewOnly = true;
            Console.WriteLine("The host is this same PC, so the session is view-only. Controlling a PC from itself feeds back on itself.");
        }

        Console.WriteLine($"Connected to \"{session.HostName}\"{(viewOnly ? " (view only)" : string.Empty)}. Close the window to disconnect.");

        // Clipboard sharing goes with control: off when only watching, or when asked.
        WindowsClipboard? clipboard = null;
        ClipboardSync? clipboardSync = null;
        if (!viewOnly && !options.Has("no-clipboard"))
        {
            try
            {
                clipboard = new WindowsClipboard();
                clipboardSync = new ClipboardSync(
                    clipboard,
                    (type, payload, ct) => session.SendAsync(Channel.Clipboard, (byte)type, payload, ct),
                    _ => { });
                receiver.ClipboardFrame += clipboardSync.OnFrame;
                await session.SendAsync(Channel.Clipboard, (byte)ClipboardType.Start, ReadOnlyMemory<byte>.Empty);

                // Offer what is on this clipboard now, so "copy here, connect, paste there" works.
                clipboardSync.Start(sendCurrent: true);
                Console.WriteLine("Clipboard: text and pictures you copy on either PC are shared while connected.");
            }
            catch (InvalidOperationException e)
            {
                Console.WriteLine($"Clipboard sharing is off: {e.Message}");
            }
        }

        // Windows Forms needs its own single-threaded apartment thread with a message loop.
        string? endReason = null;
        var drawn = 0;
        var ui = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            using var form = new ViewerForm(session, receiver, viewOnly);
            form.Shown += (_, _) => session.StartVideo((byte)fps, (uint)mbps * 1000);
            if (closeAfter > 0)
            {
                var timer = new System.Windows.Forms.Timer { Interval = closeAfter * 1000 };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    form.Close();
                };
                timer.Start();
            }

            Application.Run(form);
            endReason = form.EndReason;
            drawn = form.PicturesDrawn;
        })
        {
            Name = "Porthole window",
        };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await Task.Run(ui.Join);

        if (clipboardSync is not null)
        {
            await clipboardSync.DisposeAsync();
        }

        clipboard?.Dispose();

        Console.WriteLine($"Disconnected. {drawn} pictures were shown.");
        if (endReason is not null)
        {
            Console.Error.WriteLine(endReason);
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Receives and decodes the host's screen without showing it, and prints measurements.
    /// A way to test the whole path, network included, by numbers alone.
    /// </summary>
    private static async Task<int> WatchAsync(CommandLine options)
    {
        if (options.Positionals.Count != 1)
        {
            throw new UsageException("watch needs the host's name. See \"porthole-viewer list\".");
        }

        var seconds = options.IntValue("seconds", 5, 1, 3600);
        var fps = options.IntValue("fps", 60, 5, 60);
        var mbps = options.IntValue("mbps", 8, 1, 50);
        var stress = options.Has("stress");

        var directory = AppPaths.DataDirectory("viewer");
        var host = OpenHosts(directory).FindByName(options.Positionals[0]);
        if (host is null)
        {
            return Fail($"No paired host is called \"{options.Positionals[0]}\". See \"porthole-viewer list\".");
        }

        using var identity = DeviceIdentity.LoadOrCreate(directory, "viewer");
        using var receiver = new VideoReceiver();
        var size = "unknown size";
        var ended = "still connected";
        receiver.SizeChanged += (width, height) => size = $"{width}x{height}";
        receiver.Disconnected += reason => ended = reason;

        // Build a real Windows pointer from each shape the host sends, to prove that path works too.
        int pointersReceived = 0, pointersUsable = 0;
        var lastPointer = "none";
        receiver.CursorChanged += shape =>
        {
            pointersReceived++;
            lastPointer = $"{shape.Width}x{shape.Height}";
            using var built = RemoteCursor.Create(shape);
            pointersUsable += built is null ? 0 : 1;
        };

        await using var session = await ViewerClient.ConnectAsync(identity, host, DeviceNames.Local, receiver);
        receiver.Attach(session);
        session.StartKeepAlive(TimeSpan.FromSeconds(2));

        var firstPicture = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        receiver.PictureReady += () => firstPicture.TrySetResult(System.Diagnostics.Stopwatch.GetElapsedTime(started));

        Console.WriteLine($"Connected to \"{session.HostName}\". Receiving its screen for {seconds} s without displaying it.");
        session.StartVideo((byte)fps, (uint)mbps * 1000);

        using var stressTimer = stress
            ? new System.Threading.Timer(_ => session.RequestKeyframe(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(1000.0 / fps))
            : null;

        var totalPictures = 0;
        long totalBytes = 0;
        for (var second = 1; second <= seconds && !session.Completion.IsCompleted; second++)
        {
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(1)), session.Completion);
            var taken = receiver.Stats.Take();
            totalPictures += taken.Pictures;
            totalBytes += taken.Bytes;
            var ping = session.LastRoundTrip is { } rt ? $"{rt.TotalMilliseconds:F1} ms" : "n/a";
            Console.WriteLine(taken.Pictures == 0
                ? $"  {second,3} s: no pictures (screen did not change), ping {ping}"
                : $"  {second,3} s: {taken.Pictures,3} pictures ({taken.Keyframes} key), {taken.Bytes * 8 / 1000.0,7:F0} kbit/s, " +
                  $"host {taken.HostMs / taken.Pictures,5:F1} ms, decode {taken.DecodeMs / taken.Pictures,5:F1} ms, ping {ping}");
        }

        var first = firstPicture.Task.IsCompletedSuccessfully ? $"{firstPicture.Task.Result.TotalMilliseconds:F0} ms" : "never";
        Console.WriteLine($"Screen size {size}. First picture after {first}. {totalPictures} pictures, {totalBytes / 1024.0:F0} KB in total.");
        Console.WriteLine($"Pointer shapes: {pointersReceived} received, {pointersUsable} usable, latest {lastPointer}.");
        if (session.Completion.IsCompleted)
        {
            Console.WriteLine($"Connection ended early: {ended}");
            return 1;
        }

        return totalPictures > 0 ? 0 : 1;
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
