using System.Diagnostics;
using System.Runtime.InteropServices;
using Floo.Core;
using Floo.Core.Net;
using Floo.Core.Security;

namespace Floo.App;

/// <summary>
/// Floo.exe: opens the address book. Only one address book runs per signed-in user; starting
/// Floo again brings the open one to the front.
/// </summary>
internal static partial class Program
{
    /// <summary>Opens only the pairing-code window. The address book starts Floo this way, as administrator.</summary>
    public const string PairingCodeArgument = "--pairing-code";

    /// <summary>Given, with the old version, to the new Floo.exe that an update opens.</summary>
    private const string AfterUpdateArgument = "--after-update";

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args is [PairingCodeArgument])
        {
            using var pairing = new PairingCodeForm { StartPosition = FormStartPosition.CenterScreen };
            Application.Run(pairing);
            return 0;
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
                "Floo.exe opens the list of your PCs and takes no options. For commands, use floo-viewer and floo-host.",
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

    /// <summary>Runs the address book until it closes. Returns the old version if it closed for an update.</summary>
    private static string? RunAddressBook(string? updatedFrom)
    {
        using var instance = new Mutex(initiallyOwned: true, @"Local\Floo.AddressBook", out var first);
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Floo.AddressBook.Show");
        if (!first)
        {
            // Let the open address book come to the front, which Windows only allows when asked.
            AllowSetForegroundWindow(-1);
            showRequest.Set();
            return null;
        }

        TrustStore hosts;
        try
        {
            hosts = TrustStore.Open(Path.Combine(AppPaths.DataDirectory("viewer"), "hosts.json"));
        }
        catch (InvalidDataException e)
        {
            MessageBox.Show(e.Message, "Floo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }

        using var form = new AddressBookForm(hosts, Tailnet.ReadAsync) { UpdatedFrom = updatedFrom };
        var waiting = ThreadPool.RegisterWaitForSingleObject(
            showRequest,
            (_, _) =>
            {
                if (form.IsHandleCreated && !form.IsDisposed)
                {
                    form.BeginInvoke(form.BringForward);
                }
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
        try
        {
            Application.Run(form);
        }
        finally
        {
            waiting.Unregister(null);
        }

        // Let go before the new version starts, so that it is the one address book.
        instance.ReleaseMutex();
        return form.RestartAfterUpdateFrom;
    }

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
