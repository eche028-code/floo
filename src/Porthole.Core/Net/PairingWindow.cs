using System.Security.Cryptography;
using Porthole.Core.Security;

namespace Porthole.Core.Net;

internal enum RedeemResult
{
    Accepted,
    WrongCode,
    Closed,
}

/// <summary>
/// A short period during which the host will accept one new viewer that knows the code.
/// It closes on the first success, after too many wrong guesses, or when its time runs out.
/// </summary>
public sealed class PairingWindow
{
    private readonly Lock _gate = new();
    private readonly PairingCode _code;
    private readonly int _maxAttempts;
    private readonly Timer _expiry;
    private readonly TaskCompletionSource<PeerRecord?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _open = true;
    private bool _redeemed;
    private int _failedAttempts;

    internal PairingWindow(PairingCode code, TimeSpan lifetime, int maxAttempts)
    {
        _code = code;
        _maxAttempts = maxAttempts;
        ExpiresAt = DateTimeOffset.UtcNow + lifetime;
        _expiry = new Timer(_ => Close(), null, lifetime, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The code to show the person at the host, formatted for reading aloud or typing.</summary>
    public string Code => _code.ToString();

    public DateTimeOffset ExpiresAt { get; }

    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _open;
            }
        }
    }

    public int FailedAttempts
    {
        get
        {
            lock (_gate)
            {
                return _failedAttempts;
            }
        }
    }

    /// <summary>Completes with the newly paired viewer, or with null if the window closed unused.</summary>
    public Task<PeerRecord?> Completion => _completion.Task;

    /// <summary>Closes the window. Has no effect on a pairing that has already been accepted.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _open = false;
            if (_redeemed)
            {
                return;
            }
        }

        _expiry.Dispose();
        _completion.TrySetResult(null);
    }

    internal RedeemResult Redeem(ReadOnlySpan<byte> secret)
    {
        var exhausted = false;
        lock (_gate)
        {
            if (!_open)
            {
                return RedeemResult.Closed;
            }

            if (CryptographicOperations.FixedTimeEquals(secret, _code.Secret))
            {
                _open = false;
                _redeemed = true;
                return RedeemResult.Accepted;
            }

            _failedAttempts++;
            exhausted = _failedAttempts >= _maxAttempts;
        }

        if (exhausted)
        {
            Close();
        }

        return RedeemResult.WrongCode;
    }

    /// <summary>Called by the host once an accepted pairing has been stored, or has failed to store.</summary>
    internal void Complete(PeerRecord? viewer)
    {
        _expiry.Dispose();
        _completion.TrySetResult(viewer);
    }
}
