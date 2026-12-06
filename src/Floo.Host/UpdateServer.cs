using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using Floo.Core;
using Floo.Core.Update;

namespace Floo.Host;

/// <summary>
/// The service's update desk, on the <see cref="LocalUpdate.PipeName"/> pipe. Asked to update,
/// it looks up the newest release on GitHub, checks its signature, downloads the installer,
/// checks that against the signed size and SHA-256, and runs it. The installer then stops this
/// service, puts the new files in place and starts it again: a minute or so, with no Windows
/// prompt, because the service already runs as SYSTEM.
///
/// Everything happens in the SYSTEM profile's own folder, where nobody else can write, so a
/// checked installer cannot be swapped before it runs.
/// </summary>
internal sealed class UpdateServer(FileLog log)
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _updatingTo;

    /// <summary>The version being installed, while an update is under way.</summary>
    public string? UpdatingTo => Volatile.Read(ref _updatingTo);

    private static string Folder => Path.Combine(AppPaths.DataDirectory("host"), "updates");

    private static string InstallLog => Path.Combine(Folder, "install.log");

    public async Task RunAsync(CancellationToken stop)
    {
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = LocalUpdate.CreateServer(first);
                first = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Write($"updates are unavailable: could not open the update pipe ({e.Message})");
                return;
            }

            try
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleAsync(pipe, stop), CancellationToken.None);
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                string? line;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    line = await LocalUpdate.ReadLineAsync(pipe, deadline.Token).ConfigureAwait(false);
                }

                var fields = line?.Split('\t') ?? [];
                switch (fields)
                {
                    case ["UPDATE", var who, ..]:
                        await UpdateAsync(pipe, LocalUpdate.Clean(who), stop).ConfigureAwait(false);
                        break;
                    case ["VERSION", ..]:
                        await LocalUpdate.WriteLineAsync(pipe, $"OK\t{AppInfo.Version}", stop).ConfigureAwait(false);
                        break;
                    case ["LAST", ..]:
                        await LocalUpdate.WriteLineAsync(pipe, LastResult() is { } last ? $"OK\t{last}" : "NONE", stop).ConfigureAwait(false);
                        break;
                    case []:
                        break;
                    default:
                        await LocalUpdate.WriteLineAsync(pipe, "ERR\tunknown request", stop).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The asker went away. An update it started carries on without it.
            }
        }
    }

    private async Task UpdateAsync(Stream pipe, string who, CancellationToken stop)
    {
        if (!await _one.WaitAsync(0, stop).ConfigureAwait(false))
        {
            Tell($"BUSY\t{UpdatingTo}");
            return;
        }

        var handedOver = false;
        try
        {
            using var http = Updater.CreateHttpClient();
            var updater = Updater.ForGitHub(http);
            var release = await updater.GetLatestAsync(stop).ConfigureAwait(false);
            if (!FlooVersion.IsNewer(release.Version, AppInfo.Version))
            {
                Tell($"CURRENT\t{AppInfo.Version}");
                return;
            }

            Volatile.Write(ref _updatingTo, release.Version);
            log.Write($"update from {AppInfo.Version} to {release.Version} asked for by {who}");
            Tell($"STARTED\t{AppInfo.Version}\t{release.Version}");

            var folder = Folder;
            Directory.CreateDirectory(folder);
            foreach (var old in Directory.EnumerateFiles(folder, "*.exe"))
            {
                TryDelete(old);
            }

            var installer = Path.Combine(folder, $"FlooInstall-{release.Version}.exe");
            var lastSent = -1;
            await updater.DownloadAsync(
                release,
                installer,
                new InlineProgress(percent =>
                {
                    // Every tenth percent is plenty for a progress line, and keeps the pipe quiet.
                    if (percent / 10 != lastSent / 10)
                    {
                        lastSent = percent;
                        Tell($"PROGRESS\t{percent}");
                    }
                }),
                stop).ConfigureAwait(false);

            var stamped = FlooVersion.Parse(FileVersionInfo.GetVersionInfo(installer).ProductVersion);
            if (stamped != FlooVersion.Parse(release.Version))
            {
                TryDelete(installer);
                throw new UpdateException($"The downloaded installer is version {stamped}, not {release.Version}.");
            }

            log.Write($"downloaded and checked {Path.GetFileName(installer)}; starting it. This service will now be replaced.");
            File.WriteAllText(InstallLog, $"Update from {AppInfo.Version} to {release.Version} started {DateTimeOffset.Now:yyyy-MM-dd HH:mm}{Environment.NewLine}");
            Process.Start(new ProcessStartInfo(installer)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = folder,
                ArgumentList = { "--update", "--log", InstallLog },
            })?.Dispose();
            handedOver = true;
            Tell("INSTALLING");
        }
        catch (UpdateException e)
        {
            log.Write($"update failed: {e.Message}");
            Tell($"ERR\t{LocalUpdate.Clean(e.Message)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            log.Write($"update failed: {e}");
            Tell($"ERR\t{LocalUpdate.Clean($"The update could not be started: {e.Message}")}");
        }
        finally
        {
            if (handedOver)
            {
                // The installer is about to stop this service. Should it fail before doing so,
                // let a later request try again rather than answer "busy" for ever.
                _ = Task.Delay(TimeSpan.FromMinutes(10), CancellationToken.None).ContinueWith(_ => Release(), TaskScheduler.Default);
            }
            else
            {
                Release();
            }
        }

        // Written in order and without waiting on anything: the lines are a few bytes each.
        void Tell(string line)
        {
            lock (pipe)
            {
                try
                {
                    pipe.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
                    pipe.Flush();
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // Nobody is listening any more; the update does not depend on them.
                }
            }
        }
    }

    private void Release()
    {
        Volatile.Write(ref _updatingTo, null);
        _one.Release();
    }

    /// <summary>What the last update did: when it started and how the installer finished.</summary>
    private static string? LastResult()
    {
        try
        {
            if (!File.Exists(InstallLog))
            {
                return null;
            }

            var lines = File.ReadAllLines(InstallLog).Where(line => line.Trim().Length > 0).ToList();
            var started = lines.FirstOrDefault() ?? "An update was started";
            var result = lines.LastOrDefault(line => line.StartsWith("RESULT", StringComparison.Ordinal));
            var outcome = result?.Split('\t') switch
            {
                [_, "ok", ..] => "it finished.",
                [_, "failed", var why, ..] => $"it failed: {why}",
                _ => "the installer has not reported back.",
            };
            return LocalUpdate.Clean($"{started}; {outcome}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reports progress on the caller's thread, in order, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
