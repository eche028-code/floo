using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Floo.Core.Security;

namespace Floo.Core.Net;

/// <summary>One request to the service's access desk. Which fields matter depends on <see cref="Op"/>.</summary>
public sealed record AccessRequest
{
    public const string Get = "get";
    public const string Unlock = "unlock";
    public const string Save = "save";
    public const string SetPassword = "setPassword";
    public const string ResetPassword = "resetPassword";

    public string Op { get; init; } = string.Empty;

    public string? Password { get; init; }

    public string? NewPassword { get; init; }

    public AccessSettings? Settings { get; init; }
}

/// <summary>The service's answer.</summary>
public sealed record AccessReply
{
    public bool Ok { get; init; }

    /// <summary>Why it was refused, in a sentence fit to show.</summary>
    public string? Error { get; init; }

    public AccessSettings? Settings { get; init; }

    public bool PasswordSet { get; init; }
}

/// <summary>What the admin panel and the address book read: the settings, and whether a password guards them.</summary>
public sealed record AccessView(AccessSettings Settings, bool PasswordSet);

/// <summary>
/// The pipe the installed service listens on for the admin panel. Anyone signed in at the PC
/// may read the settings; changing them needs the admin password, which only the service
/// checks. Clearing a forgotten password needs an administrator.
///
/// One line of JSON each way: an <see cref="AccessRequest"/>, then an <see cref="AccessReply"/>.
/// </summary>
public static class LocalAccess
{
    public const string PipeName = "floo-access";

    /// <summary>Longest line either side sends.</summary>
    public const int MaxLine = 256 * 1024;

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
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, options, 4096, 4096, security);
    }

    /// <summary>The settings, or null when the Floo service is not running on this PC.</summary>
    public static async Task<AccessView?> GetAsync(CancellationToken cancellationToken = default)
    {
        var reply = await AskAsync(new AccessRequest { Op = AccessRequest.Get }, cancellationToken).ConfigureAwait(false);
        return reply is { Ok: true, Settings: { } settings } ? new AccessView(settings, reply.PasswordSet) : null;
    }

    /// <summary>Checks the admin password. The service slows down and then locks out repeated wrong guesses.</summary>
    public static Task<AccessReply> UnlockAsync(string password, CancellationToken cancellationToken = default) =>
        AskOrExplainAsync(new AccessRequest { Op = AccessRequest.Unlock, Password = password }, cancellationToken);

    public static Task<AccessReply> SaveAsync(string password, AccessSettings settings, CancellationToken cancellationToken = default) =>
        AskOrExplainAsync(new AccessRequest { Op = AccessRequest.Save, Password = password, Settings = settings }, cancellationToken);

    /// <summary>Sets the admin password. <paramref name="current"/> is empty when none has been set yet.</summary>
    public static Task<AccessReply> SetPasswordAsync(string current, string next, CancellationToken cancellationToken = default) =>
        AskOrExplainAsync(new AccessRequest { Op = AccessRequest.SetPassword, Password = current, NewPassword = next }, cancellationToken);

    /// <summary>Removes a forgotten password. The service does it only for an administrator running with full rights.</summary>
    public static Task<AccessReply> ResetPasswordAsync(CancellationToken cancellationToken = default) =>
        AskOrExplainAsync(new AccessRequest { Op = AccessRequest.ResetPassword }, cancellationToken);

    public static string Encode(AccessRequest request) =>
        JsonSerializer.Serialize(request, AccessJsonContext.Default.AccessRequest).ReplaceLineEndings(string.Empty);

    public static string Encode(AccessReply reply) =>
        JsonSerializer.Serialize(reply, AccessJsonContext.Default.AccessReply).ReplaceLineEndings(string.Empty);

    /// <summary>Reads a request; null when it is not one.</summary>
    public static AccessRequest? DecodeRequest(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(line, AccessJsonContext.Default.AccessRequest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static async Task<string?> ReadLineAsync(Stream pipe, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(256);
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

    private static async Task<AccessReply> AskOrExplainAsync(AccessRequest request, CancellationToken cancellationToken) =>
        await AskAsync(request, cancellationToken).ConfigureAwait(false)
        ?? new AccessReply { Ok = false, Error = NotRunning };

    public const string NotRunning =
        "The Floo service is not running on this PC, so its settings cannot be changed. Install Floo on it with FlooInstall.exe.";

    private static async Task<AccessReply?> AskAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        // Identification lets the service see who is asking, for the administrator-only reset; it cannot act as us.
        var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                await pipe.ConnectAsync(1500, cancellationToken).ConfigureAwait(false);
                await WriteLineAsync(pipe, Encode(request), cancellationToken).ConfigureAwait(false);
                var line = await ReadLineAsync(pipe, cancellationToken).ConfigureAwait(false);
                return line is null ? null : JsonSerializer.Deserialize(line, AccessJsonContext.Default.AccessReply);
            }
            catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }
}
