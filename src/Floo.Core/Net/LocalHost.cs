namespace Floo.Core.Net;

public enum LocalHostState
{
    /// <summary>A host runs on this PC and this program may give it commands.</summary>
    Reachable,

    /// <summary>The installed service runs here; only an administrator may give it commands.</summary>
    NeedsAdministrator,

    /// <summary>No host runs on this PC.</summary>
    NotRunning,

    /// <summary>Something else went wrong; see the message.</summary>
    Problem,
}

/// <summary>The host on this PC could not do what was asked.</summary>
public sealed class LocalHostException(LocalHostState state, string message) : Exception(message)
{
    public LocalHostState State { get; } = state;
}

/// <summary>An open pairing window on this PC's host: what the other PC needs to type.</summary>
public sealed record PairingOffer(string Address, int Port, string Code, DateTimeOffset ExpiresAt);

/// <summary>
/// The address book's way of talking to the host on the same PC, over its local control pipe.
/// Used to let another PC pair with this one.
/// </summary>
public static class LocalHost
{
    /// <summary>Checks whether a host runs on this PC and whether this program may talk to it.</summary>
    public static LocalHostState Probe(out string? problem)
    {
        using var pipe = ControlPipe.Connect(ControlPipe.Agent, out problem);
        return Classify(pipe is not null, problem);
    }

    /// <summary>
    /// Opens pairing on this PC's host and waits until it closes: when another PC has paired,
    /// when the code expires, or when <paramref name="cancellationToken"/> is cancelled, which
    /// closes pairing straight away.
    /// </summary>
    /// <param name="opened">Called once pairing is open, with the code to show.</param>
    /// <returns>The name of the PC that paired, or null if none did.</returns>
    public static async Task<string?> PairAsync(Action<PairingOffer> opened, CancellationToken cancellationToken = default)
    {
        string? problem = null;
        var pipe = await Task.Run(() => ControlPipe.Connect(ControlPipe.Agent, out problem), cancellationToken)
            .ConfigureAwait(false);
        if (pipe is null)
        {
            throw new LocalHostException(Classify(false, problem), Explain(Classify(false, problem), problem));
        }

        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                ControlPipe.WriteLine(pipe, "PAIR");
                using var reader = ControlPipe.Reader(pipe);

                var first = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
                            ?? throw new LocalHostException(LocalHostState.Problem, "The host closed the connection without answering.");
                var fields = first.Split('\t');
                if (fields[0] != "OK" || fields.Length < 5 || !int.TryParse(fields[2], out var port) || !int.TryParse(fields[4], out var minutes))
                {
                    throw new LocalHostException(
                        LocalHostState.Problem,
                        $"The host could not open pairing: {string.Join(' ', fields.Skip(1))}.");
                }

                opened(new PairingOffer(fields[1], port, fields[3], DateTimeOffset.Now.AddMinutes(minutes)));

                var done = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                var result = done?.Split('\t');
                return result is ["DONE", { Length: > 0 } name] ? name : null;
            }
            catch (IOException e)
            {
                throw new LocalHostException(LocalHostState.Problem, $"Lost touch with the host: {e.Message}");
            }
        }
    }

    public static string Explain(LocalHostState state, string? problem) => state switch
    {
        LocalHostState.NotRunning =>
            "Floo is not set up to be connected to on this PC. Run FlooInstall.exe on it first.",
        LocalHostState.NeedsAdministrator =>
            "Only an administrator of this PC can let another PC connect to it.",
        _ => $"Could not talk to Floo's host on this PC: {problem}.",
    };

    private static LocalHostState Classify(bool connected, string? problem) => connected
        ? LocalHostState.Reachable
        : problem switch
        {
            "not running" => LocalHostState.NotRunning,
            "access denied" => LocalHostState.NeedsAdministrator,
            _ => LocalHostState.Problem,
        };
}
