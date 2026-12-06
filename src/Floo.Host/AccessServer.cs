using System.IO.Pipes;
using System.Security.Principal;
using Floo.Core.Net;
using Floo.Core.Security;

namespace Floo.Host;

/// <summary>
/// The service's admin-panel desk, on the <see cref="LocalAccess.PipeName"/> pipe. The settings
/// live in the service's own data folder; the agent reads them from there for every connection.
/// </summary>
internal sealed class AccessServer(AccessStore store, FileLog log)
{
    private readonly AccessDesk _desk = new(store, log.Write);

    public async Task RunAsync(CancellationToken stop)
    {
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = LocalAccess.CreateServer(first);
                first = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Write($"the admin panel is unavailable: could not open its pipe ({e.Message})");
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
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    line = await LocalAccess.ReadLineAsync(pipe, deadline.Token).ConfigureAwait(false);
                }

                var request = LocalAccess.DecodeRequest(line);
                if (request is null)
                {
                    return;
                }

                var reply = await _desk.AnswerAsync(request, () => CallerIsAdministrator(pipe), stop).ConfigureAwait(false);
                await LocalAccess.WriteLineAsync(pipe, LocalAccess.Encode(reply), stop).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The admin panel went away mid-request.
            }
        }
    }

    /// <summary>
    /// Whether the program at the other end of the pipe runs as an administrator with full
    /// rights. An administrator's ordinary, non-elevated window does not count.
    /// </summary>
    private static bool CallerIsAdministrator(NamedPipeServerStream pipe)
    {
        var administrator = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                administrator = new WindowsPrincipal(caller).IsInRole(WindowsBuiltInRole.Administrator);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }

        return administrator;
    }
}
