using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;
using Floo.Core;
using Floo.Core.Net;
using Floo.Core.Security;

namespace Floo.Host;

/// <summary>
/// The Windows service. It starts with Windows, before anyone signs in, and does these things.
///
/// 1. It keeps an "agent" running inside the session that owns the physical screen. Services
///    live in an isolated session with no screen, so the agent, a second copy of this program
///    started there as SYSTEM, is what captures the screen and types. If the agent stops, or
///    a different session takes over the screen (after a sign-out, say), the service starts
///    a new one in the right place.
/// 2. It presses Ctrl+Alt+Del when the agent asks. Windows accepts that only from a service.
/// 3. It installs updates when asked (see <see cref="UpdateServer"/>).
/// 4. It keeps the admin panel's settings: who may connect, and where this PC may connect to
///    (see <see cref="AccessServer"/>).
/// 5. It starts Tailscale's service again if that stays stopped, since nothing can reach this
///    PC without it (see <see cref="TailscaleService"/>).
/// </summary>
internal sealed partial class HostService : ServiceBase
{
    public const string ServiceId = "FlooHost";
    private const uint NoSession = 0xFFFFFFFF;

    private readonly string[] _agentArguments;
    private readonly FileLog _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private Task _supervising = Task.CompletedTask;
    private Task _answering = Task.CompletedTask;
    private Task _updating = Task.CompletedTask;
    private Task _access = Task.CompletedTask;
    private Task _tailscale = Task.CompletedTask;
    private readonly UpdateServer _updates;
    private readonly AccessServer _accessDesk;

    public HostService(string[] agentArguments)
    {
        _agentArguments = agentArguments;
        _log = new FileLog(Path.Combine(AppPaths.DataDirectory("host"), "logs", "service.log"));
        ServiceName = ServiceId;
        CanStop = true;
        CanShutdown = true;
        CanHandleSessionChangeEvent = true;
        _updates = new UpdateServer(_log);
        _accessDesk = new AccessServer(AccessStore.Open(AppPaths.DataDirectory("host")), _log);
    }

    protected override void OnStart(string[] args)
    {
        _log.Write($"service started (version {AppInfo.Version})");
        _supervising = Task.Run(SuperviseAsync);
        _answering = Task.Run(AnswerAgentAsync);
        _updating = Task.Run(() => _updates.RunAsync(_stop.Token));
        _access = Task.Run(() => _accessDesk.RunAsync(_stop.Token));
        _tailscale = Task.Run(() => new TailscaleService(_log).RunAsync(_stop.Token));
    }

    protected override void OnStop() => Shutdown("service stopping");

    protected override void OnShutdown() => Shutdown("Windows is shutting down");

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        // Someone signed in or out, or the screen moved to another session. Re-check at once.
        _wake.Release();
    }

    private void Shutdown(string reason)
    {
        _log.Write(reason);
        _stop.Cancel();
        try
        {
            Task.WaitAll([_supervising, _answering, _updating, _access, _tailscale], TimeSpan.FromSeconds(8));
        }
        catch (AggregateException)
        {
        }
    }

    private async Task SuperviseAsync()
    {
        var stop = _stop.Token;
        AgentProcess? agent = null;
        var agentSession = NoSession;
        var started = DateTime.UtcNow;
        var quickExits = 0;

        try
        {
            while (!stop.IsCancellationRequested)
            {
                var session = WTSGetActiveConsoleSessionId();

                if (agent is not null && agent.HasExited)
                {
                    var ran = DateTime.UtcNow - started;
                    _log.Write($"the agent in session {agentSession} ended with code {agent.ExitCode} after {ran.TotalSeconds:F0} s");
                    quickExits = ran < TimeSpan.FromSeconds(30) ? quickExits + 1 : 0;
                    agent.Dispose();
                    agent = null;
                }

                if (agent is not null && session != agentSession)
                {
                    _log.Write($"the screen moved from session {agentSession} to session {(session == NoSession ? "none" : session.ToString())}; moving the agent");
                    StopAgent(agent);
                    agent = null;
                    quickExits = 0;
                }

                if (agent is null && session != NoSession)
                {
                    if (quickExits > 0)
                    {
                        // An agent that keeps dying at once should not be restarted in a tight loop.
                        var pause = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(quickExits, 5)));
                        await Task.Delay(pause, stop).ConfigureAwait(false);
                    }

                    try
                    {
                        agent = AgentProcess.Start(session, _agentArguments);
                        agentSession = session;
                        started = DateTime.UtcNow;
                        _log.Write($"agent started in session {session} (process {agent.Id})");
                    }
                    catch (Win32Exception e)
                    {
                        _log.Write($"could not start the agent in session {session}: {e.Message} (Windows error {e.NativeErrorCode})");
                        quickExits++;
                    }
                }

                await _wake.WaitAsync(TimeSpan.FromSeconds(1), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (agent is not null)
            {
                StopAgent(agent);
            }
        }
    }

    /// <summary>Asks the agent to finish cleanly, so it can let go of any held keys, then makes sure it is gone.</summary>
    private void StopAgent(AgentProcess agent)
    {
        using (agent)
        {
            if (agent.HasExited)
            {
                return;
            }

            // During an update, whoever is connected is told why the screen went away.
            ControlClient.Send(
                _updates.UpdatingTo is { } version
                    ? $"STOP\tFloo on this PC is updating to {version}. Connect again in a minute."
                    : "STOP",
                out _);
            if (!agent.WaitForExit(3000))
            {
                _log.Write($"the agent (process {agent.Id}) did not stop when asked; ending it");
                agent.Kill();
                agent.WaitForExit(2000);
            }
        }
    }

    /// <summary>Serves the pipe the agent uses to ask for Ctrl+Alt+Del.</summary>
    private async Task AnswerAgentAsync()
    {
        var stop = _stop.Token;
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = ControlPipe.CreateServer(ControlPipe.Service, systemOnly: true, first);
                first = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Write($"Ctrl+Alt+Del is unavailable: could not open the service pipe ({e.Message})");
                return;
            }

            await using (pipe.ConfigureAwait(false))
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                    using var reader = ControlPipe.Reader(pipe);
                    await using var writer = ControlPipe.Writer(pipe);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));

                    var line = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                    await writer.WriteLineAsync(line == "SAS" ? PressCtrlAltDel() : "ERR\tunknown request").ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException)
                {
                }
            }
        }
    }

    private string PressCtrlAltDel()
    {
        // Windows ignores the request silently unless this policy allows services to make it.
        if ((SasPolicy.Read() & SasPolicy.Services) == 0)
        {
            _log.Write("Ctrl+Alt+Del requested, but Windows is not set to allow services to press it");
            return "ERR\tWindows is not set to allow it; run FlooInstall.exe again and let it allow Ctrl+Alt+Del";
        }

        try
        {
            SendSAS(false);
            _log.Write("Ctrl+Alt+Del pressed");
            return "OK";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return $"ERR\tthis edition of Windows cannot do it ({e.Message})";
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("sas.dll")]
    private static partial void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);
}

/// <summary>
/// The Windows setting that decides which programs may press Ctrl+Alt+Del by software
/// ("Disable or enable software Secure Attention Sequence"). 0 or absent: nobody.
/// 1: services. 2: accessibility programs. 3: both.
/// </summary>
internal static class SasPolicy
{
    public const int Services = 1;
    private const string KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string ValueName = "SoftwareSASGeneration";

    public static int Read()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        return key?.GetValue(ValueName) is int value ? value : 0;
    }

    /// <summary>Returns the previous value, or null if there was none.</summary>
    public static int? Write(int value)
    {
        using var key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true);
        var previous = key.GetValue(ValueName) as int?;
        key.SetValue(ValueName, value, RegistryValueKind.DWord);
        return previous;
    }

    public static void Restore(int? previous)
    {
        using var key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true);
        if (previous is { } value)
        {
            key.SetValue(ValueName, value, RegistryValueKind.DWord);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}

/// <summary>The agent's way to reach the service that started it.</summary>
internal static class ServiceLink
{
    public static (bool Ok, string Detail) PressCtrlAltDel()
    {
        using var pipe = ControlPipe.Connect(ControlPipe.Service, out var problem);
        if (pipe is null)
        {
            return (false, $"the service could not be reached ({problem})");
        }

        try
        {
            ControlPipe.WriteLine(pipe, "SAS");
            using var reader = ControlPipe.Reader(pipe);
            var reply = reader.ReadLine();
            return reply == "OK" ? (true, string.Empty) : (false, reply?.Replace("ERR\t", string.Empty) ?? "no answer");
        }
        catch (IOException e)
        {
            return (false, e.Message);
        }
    }
}

/// <summary>
/// A copy of this program started as SYSTEM inside a chosen session. This is the step that
/// gets the host out of the services' isolated session and in front of the real screen,
/// with the rights to capture the login screen and UAC prompts.
/// </summary>
internal sealed unsafe partial class AgentProcess : IDisposable
{
    private const uint TokenAllAccess = 0xF01FF;
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenSessionId = 12;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    private nint _handle;

    private AgentProcess(nint handle, int id)
    {
        _handle = handle;
        Id = id;
    }

    public int Id { get; }

    public bool HasExited => _handle == 0 || WaitForSingleObject(_handle, 0) == 0;

    public int ExitCode => _handle != 0 && GetExitCodeProcess(_handle, out var code) ? unchecked((int)code) : -1;

    public static AgentProcess Start(uint sessionId, string[] arguments)
    {
        var program = Environment.ProcessPath ?? throw new Win32Exception("Cannot find this program's own path.");
        var commandLine = $"\"{program}\" agent {string.Join(' ', arguments)}".TrimEnd();

        nint own = 0, token = 0;
        var desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
        try
        {
            // Start from this service's own SYSTEM token and point a copy of it at the target session.
            if (!OpenProcessToken(GetCurrentProcess(), TokenAllAccess, out own) ||
                !DuplicateTokenEx(own, MaximumAllowed, 0, SecurityImpersonation, TokenPrimary, out token) ||
                !SetTokenInformation(token, TokenSessionId, &sessionId, sizeof(uint)))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var startup = new STARTUPINFOW { Size = sizeof(STARTUPINFOW), Desktop = desktop };
            fixed (char* line = commandLine + '\0')
            {
                if (!CreateProcessAsUserW(
                        token, program, line, 0, 0, false, CreateNoWindow | CreateUnicodeEnvironment,
                        0, Path.GetDirectoryName(program), in startup, out var created))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                CloseHandle(created.Thread);
                return new AgentProcess(created.Process, created.ProcessId);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(desktop);
            if (token != 0)
            {
                CloseHandle(token);
            }

            if (own != 0)
            {
                CloseHandle(own);
            }
        }
    }

    public bool WaitForExit(int milliseconds) => _handle == 0 || WaitForSingleObject(_handle, (uint)milliseconds) == 0;

    public void Kill()
    {
        if (_handle != 0)
        {
            TerminateProcess(_handle, 1);
        }
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            CloseHandle(_handle);
            _handle = 0;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out uint code);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint code);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(nint token, uint access, nint attributes, int level, int type, out nint duplicate);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetTokenInformation(nint token, int kind, void* value, int length);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUserW(
        nint token,
        string? application,
        char* commandLine,
        nint processAttributes,
        nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags,
        nint environment,
        string? directory,
        in STARTUPINFOW startup,
        out PROCESS_INFORMATION information);

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public int Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public nint Reserved2;
        public nint StdInput;
        public nint StdOutput;
        public nint StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }
}
