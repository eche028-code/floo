using System.Runtime.InteropServices;

namespace Floo.Host;

/// <summary>
/// Windows keeps the login screen, the lock screen and UAC prompts on a separate "desktop"
/// from the one programs normally run on, and only one desktop at a time receives the
/// keyboard and mouse and is shown on screen. A thread can capture or type on a desktop only
/// while it is attached to it.
///
/// This lets a thread attach itself to whichever desktop is live right now. It succeeds for
/// the protected desktops only when the process runs as SYSTEM, which is what the installed
/// service provides. As an ordinary app it simply stays on the normal desktop.
///
/// A thread can only move if it owns no windows, so capture and input each use a thread
/// that never creates any.
/// </summary>
internal static partial class InputDesktop
{
    private const uint Access = 0x0001 | 0x0002 | 0x0004 | 0x0008 | 0x0040 | 0x0080 | 0x0100 | 0x40000000;
    private const int NameIndex = 2;

    [ThreadStatic]
    private static nint _attached;

    [ThreadStatic]
    private static string? _attachedName;

    /// <summary>
    /// Attaches the calling thread to the desktop that currently has the screen. Returns its
    /// name ("Default", "Winlogon", ...), or null if it could not be opened or joined.
    /// </summary>
    public static string? Attach(out bool changed)
    {
        changed = false;
        var desktop = OpenInputDesktop(0, false, Access);
        if (desktop == 0)
        {
            return null;
        }

        var name = NameOf(desktop);
        if (name is not null && name == _attachedName)
        {
            CloseDesktop(desktop);
            return name;
        }

        if (!SetThreadDesktop(desktop))
        {
            CloseDesktop(desktop);
            return null;
        }

        if (_attached != 0)
        {
            CloseDesktop(_attached);
        }

        _attached = desktop;
        _attachedName = name;
        changed = true;
        return name;
    }

    /// <summary>The name of the desktop that has the screen now, without attaching to it. Null if it cannot be opened.</summary>
    public static string? CurrentName()
    {
        var desktop = OpenInputDesktop(0, false, Access);
        if (desktop == 0)
        {
            return null;
        }

        try
        {
            return NameOf(desktop);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private static unsafe string? NameOf(nint desktop)
    {
        var buffer = stackalloc char[256];
        return GetUserObjectInformationW(desktop, NameIndex, buffer, 256 * sizeof(char), out _)
            ? new string(buffer)
            : null;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadDesktop(nint desktop);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseDesktop(nint desktop);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetUserObjectInformationW(nint handle, int index, char* info, int length, out int needed);
}
