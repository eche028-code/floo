using Floo.Core.Net;

namespace Floo.Core.Security;

/// <summary>
/// The service's side of the admin panel: answers <see cref="AccessRequest"/>s against the
/// <see cref="AccessStore"/>. Requests are answered one at a time. A wrong password costs a
/// pause, and several in a row lock the panel for a minute, so guessing is slow.
/// </summary>
public sealed class AccessDesk(AccessStore store, Action<string> log)
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private int _wrongInARow;
    private DateTime _lockedUntil;

    public TimeSpan WrongPasswordDelay { get; init; } = TimeSpan.FromSeconds(1);

    public int WrongBeforeLockout { get; init; } = 5;

    public TimeSpan Lockout { get; init; } = TimeSpan.FromMinutes(1);

    /// <param name="callerIsAdministrator">Asked only for a password reset: whether whoever sent the request is an administrator with full rights.</param>
    public async Task<AccessReply> AnswerAsync(AccessRequest request, Func<bool> callerIsAdministrator, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return request.Op switch
            {
                AccessRequest.Get => Current(),
                AccessRequest.Unlock => await UnlockAsync(request.Password, cancellationToken).ConfigureAwait(false),
                AccessRequest.Save => await SaveAsync(request, cancellationToken).ConfigureAwait(false),
                AccessRequest.SetPassword => await SetPasswordAsync(request, cancellationToken).ConfigureAwait(false),
                AccessRequest.ResetPassword => Reset(callerIsAdministrator),
                _ => Fail("Floo's service does not know that request."),
            };
        }
        catch (InvalidDataException e)
        {
            return Fail(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"access settings could not be saved: {e.Message}");
            return Fail($"The settings could not be saved: {e.Message}");
        }
        finally
        {
            _one.Release();
        }
    }

    private AccessReply Current() => new() { Ok = true, Settings = store.Settings, PasswordSet = store.PasswordIsSet };

    private async Task<AccessReply> UnlockAsync(string? password, CancellationToken cancellationToken) =>
        !store.PasswordIsSet
            ? Fail("No admin password has been set on this PC yet.")
            : await CheckAsync(password, cancellationToken).ConfigureAwait(false) ?? Current();

    private async Task<AccessReply> SaveAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        if (!store.PasswordIsSet)
        {
            return Fail("Set an admin password first.");
        }

        if (await CheckAsync(request.Password, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (request.Settings is not { } settings)
        {
            return Fail("No settings were sent.");
        }

        store.SaveSettings(settings);
        var saved = store.Settings;
        log($"access settings changed: {Describe(saved)}");
        return Current();
    }

    private async Task<AccessReply> SetPasswordAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        if (AdminPassword.Problem(request.NewPassword) is { } problem)
        {
            return Fail(problem);
        }

        var replacing = store.PasswordIsSet;
        if (replacing && await CheckAsync(request.Password, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        store.SetPassword(request.NewPassword);
        log(replacing ? "admin password changed" : "admin password set");
        return Current();
    }

    private AccessReply Reset(Func<bool> callerIsAdministrator)
    {
        if (!callerIsAdministrator())
        {
            return Fail("Only an administrator of this PC, running with full rights, can reset the admin password.");
        }

        store.SetPassword(null);
        _wrongInARow = 0;
        _lockedUntil = default;
        log("admin password removed by an administrator; the next person to open the admin panel sets a new one");
        return Current();
    }

    /// <summary>Null when the password is right; otherwise the refusal to send back.</summary>
    private async Task<AccessReply?> CheckAsync(string? password, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        if (now < _lockedUntil)
        {
            return Fail($"Too many wrong passwords. Try again in {Math.Ceiling((_lockedUntil - now).TotalSeconds):0} seconds.");
        }

        if (password is not null && store.CheckPassword(password))
        {
            _wrongInARow = 0;
            return null;
        }

        _wrongInARow++;
        log($"wrong admin password ({_wrongInARow} in a row)");
        if (_wrongInARow >= WrongBeforeLockout)
        {
            _wrongInARow = 0;
            _lockedUntil = DateTime.UtcNow + Lockout;
            log($"admin panel locked for {Lockout.TotalSeconds:0} seconds after repeated wrong passwords");
        }

        await Task.Delay(WrongPasswordDelay, cancellationToken).ConfigureAwait(false);
        return Fail("That is not the admin password.");
    }

    public static string Describe(AccessSettings settings) =>
        (settings.IncomingFromAll ? "every network PC may connect in" : $"{settings.IncomingAllowed.Count} PC(s) may connect in") +
        ", " +
        (settings.OutgoingToAll ? "this PC may connect to every network PC" : $"this PC may connect to {settings.OutgoingAllowed.Count} PC(s)");

    private static AccessReply Fail(string why) => new() { Ok = false, Error = why };
}
