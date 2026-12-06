using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Floo.Core.Update;

public enum UpdateState
{
    /// <summary>A newer release was found; the service is downloading it.</summary>
    Started,

    /// <summary>The download checked out and the installer is running. The service is about to be replaced.</summary>
    Installing,

    /// <summary>This PC already runs the newest release (or a later one).</summary>
    UpToDate,

    /// <summary>An update was already under way when this one was asked for.</summary>
    AlreadyUpdating,

    /// <summary>Checking, downloading or starting the installer failed; see the detail.</summary>
    Failed,

    /// <summary>No service is running on this PC to install updates.</summary>
    Unavailable,
}

/// <param name="From">The version this PC runs.</param>
/// <param name="To">The version being installed, when there is one.</param>
/// <param name="Detail">Why it failed, for <see cref="UpdateState.Failed"/> and <see cref="UpdateState.Unavailable"/>.</param>
public sealed record UpdateAnswer(UpdateState State, string From = "", string To = "", string Detail = "")
{
    public static UpdateAnswer Fail(string detail) => new(UpdateState.Failed, Detail: detail);
}

/// <summary>
/// The pipe the installed service listens on for update requests. Anyone signed in at the PC
/// may ask, as may the host's own agent on behalf of a PC it lets in: all they can get is the
/// newest release that carries Floo's signature, never a file of their choosing.
///
/// One line each way at first, fields separated by tabs:
///   UPDATE &lt;who&gt;   ->  STARTED &lt;from&gt; &lt;to&gt; | CURRENT &lt;version&gt; | BUSY &lt;to&gt; | ERR &lt;why&gt;
///                    after STARTED: PROGRESS &lt;percent&gt; lines, then INSTALLING or ERR &lt;why&gt;
///   VERSION        ->  OK &lt;version&gt;
///   LAST           ->  OK &lt;what the last update did&gt; | NONE
/// </summary>
public static class LocalUpdate
{
    public const string PipeName = "floo-update";

    /// <summary>Longest line either side sends; longer ones are refused.</summary>
    public const int MaxLine = 1024;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static NamedPipeServerStream CreateServer(bool first)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));

        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, options, 1024, 1024, security);
    }

    /// <summary>
    /// Asks the service to update Floo on this PC. Without <paramref name="progress"/> it returns
    /// the first answer and lets go; the service carries on regardless. With it, it stays to the
    /// end and reports each step, then returns <see cref="UpdateState.Installing"/> or a failure.
    /// </summary>
    /// <param name="requestedBy">Who asked, for the service's log.</param>
    public static async Task<UpdateAnswer> RequestAsync(string requestedBy, Action<UpdateAnswer, int?>? progress, CancellationToken cancellationToken)
    {
        await using var pipe = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (pipe is null)
        {
            return new UpdateAnswer(
                UpdateState.Unavailable,
                Detail: "The Floo service is not running on this PC, so it cannot install updates. Run FlooInstall.exe from GitHub instead.");
        }

        try
        {
            await WriteLineAsync(pipe, $"UPDATE\t{Clean(requestedBy)}", cancellationToken).ConfigureAwait(false);
            var first = Parse(await ReadLineAsync(pipe, cancellationToken).ConfigureAwait(false));
            if (progress is null || first.State != UpdateState.Started)
            {
                return first;
            }

            progress(first, null);
            while (await ReadLineAsync(pipe, cancellationToken).ConfigureAwait(false) is { } line)
            {
                var fields = line.Split('\t');
                switch (fields[0])
                {
                    case "PROGRESS" when fields.Length >= 2 && int.TryParse(fields[1], out var percent):
                        progress(first, Math.Clamp(percent, 0, 100));
                        break;
                    case "INSTALLING":
                        return first with { State = UpdateState.Installing };
                    case "ERR":
                        return first with { State = UpdateState.Failed, Detail = fields.Length >= 2 ? fields[1] : "The update failed." };
                }
            }

            return first with { State = UpdateState.Failed, Detail = "The Floo service stopped answering during the update." };
        }
        catch (IOException e)
        {
            return UpdateAnswer.Fail($"Lost touch with the Floo service ({e.Message.TrimEnd('.')}).");
        }
    }

    /// <summary>The version the service runs, or null if it cannot be reached.</summary>
    public static async Task<string?> ServiceVersionAsync(CancellationToken cancellationToken)
    {
        var reply = await AskAsync("VERSION", cancellationToken).ConfigureAwait(false);
        return reply is ["OK", var version, ..] ? version : null;
    }

    /// <summary>What the last update on this PC did, in a sentence, or null if there was none or the service cannot be reached.</summary>
    public static async Task<string?> LastResultAsync(CancellationToken cancellationToken)
    {
        var reply = await AskAsync("LAST", cancellationToken).ConfigureAwait(false);
        return reply is ["OK", var text, ..] ? text : null;
    }

    /// <summary>Reads the service's first answer to UPDATE.</summary>
    public static UpdateAnswer Parse(string? line)
    {
        var fields = line?.Split('\t') ?? [];
        return fields switch
        {
            ["STARTED", var from, var to, ..] => new UpdateAnswer(UpdateState.Started, from, to),
            ["CURRENT", var version, ..] => new UpdateAnswer(UpdateState.UpToDate, version, version),
            ["BUSY", var to, ..] => new UpdateAnswer(UpdateState.AlreadyUpdating, To: to),
            ["ERR", var why, ..] => UpdateAnswer.Fail(why),
            [] => UpdateAnswer.Fail("The Floo service closed the connection without answering."),
            _ => UpdateAnswer.Fail($"The Floo service gave an answer this version does not understand ({fields[0]})."),
        };
    }

    /// <summary>Makes text safe to send as one tab-separated field.</summary>
    public static string Clean(string text)
    {
        var cleaned = new StringBuilder(Math.Min(text.Length, 300));
        foreach (var c in text)
        {
            if (cleaned.Length >= 300)
            {
                break;
            }

            cleaned.Append(char.IsControl(c) ? ' ' : c);
        }

        return cleaned.ToString().Trim();
    }

    /// <summary>Reads one line of at most <see cref="MaxLine"/> bytes. Null when the other side has closed.</summary>
    public static async Task<string?> ReadLineAsync(Stream pipe, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(128);
        var one = new byte[1];
        while (true)
        {
            if (await pipe.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
            {
                return bytes.Count == 0 ? null : Utf8.GetString(bytes.ToArray());
            }

            if (one[0] == (byte)'\n')
            {
                return Utf8.GetString(bytes.ToArray()).TrimEnd('\r');
            }

            if (bytes.Count >= MaxLine)
            {
                throw new IOException("The line was too long.");
            }

            bytes.Add(one[0]);
        }
    }

    public static async Task WriteLineAsync(Stream pipe, string line, CancellationToken cancellationToken)
    {
        await pipe.WriteAsync(Utf8.GetBytes(line + "\n"), cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string[]?> AskAsync(string command, CancellationToken cancellationToken)
    {
        await using var pipe = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (pipe is null)
        {
            return null;
        }

        try
        {
            await WriteLineAsync(pipe, command, cancellationToken).ConfigureAwait(false);
            return (await ReadLineAsync(pipe, cancellationToken).ConfigureAwait(false))?.Split('\t');
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<NamedPipeClientStream?> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(1500, cancellationToken).ConfigureAwait(false);
            return pipe;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }
}
