using System.ComponentModel;
using System.ServiceProcess;
using Floo.Core.Net;

namespace Floo.Host;

/// <summary>
/// Run by Floo's service: looks at Tailscale's service every 15 seconds and starts it again
/// when <see cref="TailscaleKeeper"/> says so. Each change it sees and each start it makes
/// goes in the service log.
/// </summary>
internal sealed class TailscaleService(FileLog log)
{
    public const string ServiceId = "Tailscale";

    /// <summary>Held by Windows while any installer runs, Tailscale's own updates included.</summary>
    private const string InstallerRunning = @"Global\_MSIExecute";

    private const int AlreadyRunning = 1056;
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    public async Task RunAsync(CancellationToken stop)
    {
        var keeper = new TailscaleKeeper();
        TailscaleServiceState? seen = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var state = Read();
                if (state != seen)
                {
                    log.Write(Describe(state));
                    seen = state;
                }

                if (keeper.ShouldStart(state, InstallerBusy(), DateTime.UtcNow))
                {
                    log.Write("Tailscale's service has been stopped for a minute; starting it");
                    if (Start() is { } problem)
                    {
                        keeper.Failed(DateTime.UtcNow);
                        log.Write($"could not start Tailscale's service: {problem}. Trying again in {keeper.RetryIn.TotalMinutes:F0} min");
                    }
                    else
                    {
                        keeper.Started();
                    }
                }

                await Task.Delay(CheckEvery, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public static TailscaleServiceState Read()
    {
        using var service = new ServiceController(ServiceId);
        try
        {
            if (service.StartType == ServiceStartMode.Disabled)
            {
                return TailscaleServiceState.Disabled;
            }

            return service.Status switch
            {
                ServiceControllerStatus.Running => TailscaleServiceState.Running,
                ServiceControllerStatus.Stopped => TailscaleServiceState.Stopped,
                _ => TailscaleServiceState.Changing,
            };
        }
        catch (InvalidOperationException)
        {
            return TailscaleServiceState.Missing;
        }
    }

    private static string Describe(TailscaleServiceState state) => state switch
    {
        TailscaleServiceState.Running => "Tailscale's service is running",
        TailscaleServiceState.Stopped => "Tailscale's service is stopped; Floo starts it again if it stays stopped for a minute",
        TailscaleServiceState.Changing => "Tailscale's service is starting or stopping",
        TailscaleServiceState.Disabled => "Tailscale's service is disabled in Services; Floo leaves it alone",
        _ => "Tailscale's service is not installed; nothing can connect to this PC until it is",
    };

    /// <summary>Starts Tailscale's service and waits for it. Returns what went wrong, or null.</summary>
    private static string? Start()
    {
        using var service = new ServiceController(ServiceId);
        try
        {
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, StartTimeout);
            return null;
        }
        catch (InvalidOperationException e) when (e.InnerException is Win32Exception { NativeErrorCode: AlreadyRunning })
        {
            // Windows or someone else started it in the meantime.
            return null;
        }
        catch (InvalidOperationException e)
        {
            return (e.InnerException ?? e).Message;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return $"it did not report running within {StartTimeout.TotalSeconds:F0} seconds";
        }
    }

    private static bool InstallerBusy()
    {
        try
        {
            if (!Mutex.TryOpenExisting(InstallerRunning, out var mutex))
            {
                return false;
            }

            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // It exists; only opening it was refused.
            return true;
        }
    }
}
