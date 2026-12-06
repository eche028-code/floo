namespace Floo.Core.Net;

/// <summary>
/// Floo connects this PC to one other PC at a time. Whatever opens a session (the address
/// book, or a "floo-viewer connect" command) holds this for as long as the session lasts.
///
/// It is a named Windows semaphore, so it works across programs and is let go automatically
/// if the program holding it ends without tidying up.
/// </summary>
public sealed class OutgoingSessionLock : IDisposable
{
    public const string DefaultName = @"Global\Floo.OutgoingSession";

    private Semaphore? _semaphore;

    private OutgoingSessionLock(Semaphore semaphore) => _semaphore = semaphore;

    /// <summary>Takes the lock, or returns null when another session already holds it.</summary>
    public static OutgoingSessionLock? TryTake(string name = DefaultName)
    {
        Semaphore semaphore;
        try
        {
            semaphore = new Semaphore(1, 1, name);
        }
        catch (UnauthorizedAccessException)
        {
            // Another Windows user on this PC holds it.
            return null;
        }

        if (!semaphore.WaitOne(0))
        {
            semaphore.Dispose();
            return null;
        }

        return new OutgoingSessionLock(semaphore);
    }

    public void Dispose()
    {
        var semaphore = Interlocked.Exchange(ref _semaphore, null);
        if (semaphore is null)
        {
            return;
        }

        semaphore.Release();
        semaphore.Dispose();
    }
}
