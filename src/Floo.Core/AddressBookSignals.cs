using System.Security.AccessControl;
using System.Security.Principal;

namespace Floo.Core;

/// <summary>
/// The named events by which other programs in the same Windows session reach an open Floo.exe,
/// also while its window is away in the notification area and there is no window to ask.
/// </summary>
public static class AddressBookSignals
{
    /// <summary>Set by a second Floo.exe: show the address book that is already open.</summary>
    public const string Show = @"Local\Floo.AddressBook.Show";

    /// <summary>Set by the uninstaller: close for good, without asking.</summary>
    public const string Exit = @"Local\Floo.AddressBook.Exit";

    /// <summary>
    /// Creates the exit event. Administrators may set it as well as the person who runs Floo,
    /// because someone else's administrator account may be the one uninstalling.
    /// </summary>
    public static EventWaitHandle CreateExit(string name = Exit)
    {
        using var user = WindowsIdentity.GetCurrent();
        var security = new EventWaitHandleSecurity();
        security.AddAccessRule(new EventWaitHandleAccessRule(
            user.User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
            AccessControlType.Allow));
        return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, security);
    }

    /// <summary>Asks the Floo.exe open in this session to exit. False if there is none, or one too old to listen.</summary>
    public static bool AskToExit(string name = Exit)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var exit))
            {
                return false;
            }

            using (exit)
            {
                return exit.Set();
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
