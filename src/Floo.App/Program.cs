using System.Diagnostics;
using System.Runtime.InteropServices;
using Floo.Core;
using Floo.Core.Net;

namespace Floo.App;

/// <summary>
/// Floo.exe: opens the address book. Only one address book runs per signed-in user; starting
/// Floo again brings the open one to the front, also from the notification area.
/// </summary>
internal static partial class Program
{
    /// <summary>Removes a forgotten admin password, then exits. The password window starts Floo this way, as administrator.</summary>
    public const string ResetPasswordArgument = "--reset-admin-password";

    /// <summary>Given, with the old version, to the new Floo.exe that an update opens.</summary>
    private const string AfterUpdateArgument = "--after-update";

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args is [ResetPasswordArgument])
        {
            var reply = LocalAccess.ResetPasswordAsync().GetAwaiter().GetResult();
            MessageBox.Show(
                reply.Ok
                    ? "The admin password is removed. Open the admin panel again to choose a new one."
                    : reply.Error ?? "The password could not be removed.",
                "Floo",
                MessageBoxButtons.OK,
                reply.Ok ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            return reply.Ok ? 0 : 1;
        }

        string? updatedFrom = null;
        if (args is [AfterUpdateArgument, var from])
        {
            updatedFrom = from;
            args = [];
        }

        if (args.Length > 0)
        {
            MessageBox.Show(
                "Floo.exe opens the list of your PCs and takes no options. For commands, use floo-host.",
                "Floo",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 2;
        }

        var restartFrom = RunAddressBook(updatedFrom);
        if (restartFrom is not null)
        {
            OpenNewVersion(restartFrom);
        }

        return 0;
    }

    /// <summary>Runs the address book until it exits. Returns the old version if it closed for an update.</summary>
    private static string? RunAddressBook(string? updatedFrom)
    {
        using var instance = new Mutex(initiallyOwned: true, @"Local\Floo.AddressBook", out var first);
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, AddressBookSignals.Show);
        if (!first)
        {
            // Let the open address book come to the front, which Windows only allows when asked.
            AllowSetForegroundWindow(-1);
            showRequest.Set();
            return null;
        }

        using var exitRequest = AddressBookSignals.CreateExit();
        using var form = new AddressBookForm(Tailnet.ReadAsync) { UpdatedFrom = updatedFrom };
        var showWait = OnRequest(showRequest, form, form.Open);
        var exitWait = OnRequest(exitRequest, form, form.ExitNow);
        try
        {
            Application.Run(form);
        }
        finally
        {
            showWait.Unregister(null);
            exitWait.Unregister(null);
        }

        // Let go before the new version starts, so that it is the one address book.
        instance.ReleaseMutex();
        return form.RestartAfterUpdateFrom;
    }

    /// <summary>Runs <paramref name="action"/> on the form's thread each time another program sets <paramref name="request"/>.</summary>
    private static RegisteredWaitHandle OnRequest(EventWaitHandle request, AddressBookForm form, Action action) =>
        ThreadPool.RegisterWaitForSingleObject(
            request,
            (_, _) =>
            {
                if (form.IsHandleCreated && !form.IsDisposed)
                {
                    form.BeginInvoke(action);
                }
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

    /// <summary>Starts the newly installed Floo.exe, which says it has been updated.</summary>
    private static void OpenNewVersion(string from)
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Floo", "Floo.exe");
        var program = File.Exists(installed) ? installed : Environment.ProcessPath ?? Application.ExecutablePath;
        try
        {
            Process.Start(new ProcessStartInfo(program) { ArgumentList = { AfterUpdateArgument, from }, UseShellExecute = false })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            MessageBox.Show($"Floo was updated, but the new version could not be opened ({e.Message}). Open Floo from the Start Menu.", "Floo");
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
