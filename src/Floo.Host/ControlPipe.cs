using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Floo.Host;

/// <summary>
/// Local channels between the pieces of the host on one PC. They are Windows named pipes,
/// which never leave the machine.
///
/// - The control pipe is served by whichever process is listening for viewers. Commands such
///   as "pair" and "revoke" reach a running host through it. When the host runs as the
///   installed service, only administrators can open it: adding a device that can control
///   this PC is an administrator's decision.
/// - The service pipe is served by the service itself and accepts only SYSTEM. The agent uses
///   it for the one thing only the service is allowed to do: press Ctrl+Alt+Del.
///
/// Messages are single lines of text with fields separated by tabs.
/// </summary>
internal static class ControlPipe
{
    public const string Agent = "floo-host-control";
    public const string Service = "floo-service-control";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <param name="name">Pipe name.</param>
    /// <param name="systemOnly">True to refuse everyone but SYSTEM.</param>
    /// <param name="first">True for the first instance: creation then fails if another process already owns the name.</param>
    public static NamedPipeServerStream CreateServer(string name, bool systemOnly, bool first)
    {
        var security = new PipeSecurity();
        using var me = WindowsIdentity.GetCurrent();
        if (me.IsSystem)
        {
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            if (!systemOnly)
            {
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow));
            }
        }
        else
        {
            // Running as an ordinary app: the same person who started it may talk to it.
            security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(
            name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, options, 4096, 4096, security);
    }

    public static StreamReader Reader(Stream pipe) => new(pipe, Utf8, false, 1024, leaveOpen: true);

    /// <summary>Sends one line immediately.</summary>
    public static void WriteLine(Stream pipe, string line) => pipe.Write(Utf8.GetBytes(line + "\n"));

    public static StreamWriter Writer(Stream pipe) => new(pipe, Utf8, 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

    /// <summary>
    /// Opens a pipe as a client. Returns null with a readable reason when nobody is serving it
    /// or this user may not use it.
    /// </summary>
    public static NamedPipeClientStream? Connect(string name, out string? problem)
    {
        problem = null;
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            pipe.Connect(1500);
            return pipe;
        }
        catch (TimeoutException)
        {
            problem = "not running";
        }
        catch (UnauthorizedAccessException)
        {
            problem = "access denied";
        }
        catch (IOException e)
        {
            problem = e.Message;
        }

        pipe.Dispose();
        return null;
    }
}

/// <summary>What a command-line tool gets back from a running host.</summary>
internal sealed record ControlReply(bool Ok, string[] Fields, List<string> Lines);

/// <summary>The command-line side of the control pipe.</summary>
internal static class ControlClient
{
    /// <summary>True when a host on this PC is serving the control pipe (whether or not we may use it).</summary>
    public static bool HostIsRunning(out bool accessDenied)
    {
        using var pipe = ControlPipe.Connect(ControlPipe.Agent, out var problem);
        accessDenied = problem == "access denied";
        return pipe is not null || accessDenied;
    }

    /// <summary>
    /// Sends one command and reads the reply: a first line of fields, then any further lines
    /// until the host closes the pipe. With <paramref name="onLine"/>, each line is handed over
    /// as it arrives instead of being collected, for commands whose answer comes in stages.
    /// </summary>
    public static ControlReply? Send(string command, out string? problem, Action<string[]>? onLine = null)
    {
        using var pipe = ControlPipe.Connect(ControlPipe.Agent, out problem);
        if (pipe is null)
        {
            return null;
        }

        try
        {
            // Written straight to the pipe, with no buffering writer to close afterwards: once the
            // host has answered and hung up, closing a writer would fail and mask a good answer.
            ControlPipe.WriteLine(pipe, command);
            using var reader = ControlPipe.Reader(pipe);

            var first = reader.ReadLine();
            if (first is null)
            {
                problem = "the host closed the connection without answering";
                return null;
            }

            var fields = first.Split('\t');
            var reply = new ControlReply(fields[0] == "OK", fields[1..], []);
            if (onLine is not null && reply.Ok)
            {
                onLine(fields);
            }

            while (reader.ReadLine() is { } more)
            {
                if (onLine is not null)
                {
                    onLine(more.Split('\t'));
                }
                else
                {
                    reply.Lines.Add(more);
                }
            }

            return reply;
        }
        catch (IOException e)
        {
            problem = e.Message;
            return null;
        }
    }
}
