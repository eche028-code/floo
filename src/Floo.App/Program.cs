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

        if (args.Length > 0)
        {
            MessageBox.Show(
                "Floo.exe opens the list of your PCs and takes no options. For commands, use floo-viewer and floo-host.",
                "Floo",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 2;
        }

        using var instance = new Mutex(initiallyOwned: true, @"Local\Floo.AddressBook", out var first);
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Floo.AddressBook.Show");
        if (!first)
        {
            // Let the open address book come to the front, which Windows only allows when asked.
            AllowSetForegroundWindow(-1);
            showRequest.Set();
            return 0;
        }

        TrustStore hosts;
        try
        {
            hosts = TrustStore.Open(Path.Combine(AppPaths.DataDirectory("viewer"), "hosts.json"));
        }
        catch (InvalidDataException e)
        {
            MessageBox.Show(e.Message, "Floo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        using var form = new AddressBookForm(hosts, Tailnet.ReadAsync);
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

        return 0;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
