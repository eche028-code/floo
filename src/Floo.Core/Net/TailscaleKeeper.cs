namespace Floo.Core.Net;

/// <summary>What Windows reports about Tailscale's own service.</summary>
public enum TailscaleServiceState
{
    /// <summary>Tailscale is not installed.</summary>
    Missing,

    /// <summary>Set to Disabled in Services: someone turned it off on purpose.</summary>
    Disabled,

    Stopped,
    Running,

    /// <summary>Starting, stopping or paused: Windows is already doing something with it.</summary>
    Changing,
}

/// <summary>
/// Decides when Floo's service starts Tailscale's service again. Floo can be reached only
/// through Tailscale. Tailscale restarts itself after a crash, but not after a clean stop, a
/// start that failed at boot, or once its own restart attempts have run out.
///
/// It starts Tailscale only once it has been seen stopped for <see cref="Grace"/>, so that
/// Windows, Tailscale's own restart and a quick stop-and-start by hand all get their turn
/// first; never while a Windows installer is running, which is how Tailscale updates itself;
/// and never when its service is disabled or missing. A start that fails is tried again after
/// <see cref="FirstRetry"/>, then after twice as long each time, up to <see cref="LongestRetry"/>.
///
/// It holds no clock and touches no service; the caller reports what it sees and does the starting.
/// </summary>
public sealed class TailscaleKeeper
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(10);

    private DateTime? _stoppedSince;
    private DateTime _nextTry = DateTime.MinValue;
    private TimeSpan _retry = FirstRetry;

    /// <summary>The wait before the next try, after a failed start.</summary>
    public TimeSpan RetryIn { get; private set; }

    /// <summary>
    /// Called at every check with what Windows reports. True when it is time to start it.
    /// <paramref name="installerBusy"/> is true while any Windows installer is running.
    /// </summary>
    public bool ShouldStart(TailscaleServiceState state, bool installerBusy, DateTime now)
    {
        if (state == TailscaleServiceState.Running)
        {
            _stoppedSince = null;
            _nextTry = DateTime.MinValue;
            _retry = FirstRetry;
            return false;
        }

        if (state != TailscaleServiceState.Stopped || installerBusy)
        {
            // The minute of grace starts again once it is plainly stopped with nothing else going on.
            _stoppedSince = null;
            return false;
        }

        _stoppedSince ??= now;
        return now - _stoppedSince >= Grace && now >= _nextTry;
    }

    /// <summary>The start just tried worked.</summary>
    public void Started()
    {
        _stoppedSince = null;
        _nextTry = DateTime.MinValue;
        _retry = FirstRetry;
    }

    /// <summary>The start just tried failed: wait longer before the next one.</summary>
    public void Failed(DateTime now)
    {
        RetryIn = _retry;
        _nextTry = now + _retry;
        _retry = _retry * 2 < LongestRetry ? _retry * 2 : LongestRetry;
    }
}
