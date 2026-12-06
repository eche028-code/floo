using System.Runtime.InteropServices;
using Porthole.Core.Wire;

namespace Porthole.Viewer;

/// <summary>
/// Sees every key press before Windows acts on it, so combinations like Alt+Tab and the
/// Windows key can go to the remote PC instead of this one. Installed only while the viewer
/// window is in front, and removed the moment it is not.
/// Ctrl+Alt+Del and Win+L cannot be intercepted by any program; Windows keeps those.
/// </summary>
internal sealed unsafe partial class KeyboardHook : IDisposable
{
    private const int LowLevelKeyboard = 13;
    private const uint FlagExtended = 0x01;
    private const uint FlagInjected = 0x10;
    private const uint FlagUp = 0x80;

    private readonly HookProc _callback; // held in a field so the garbage collector cannot free it while Windows uses it
    private readonly Func<KeyEvent, bool> _onKey;
    private nint _handle;

    /// <param name="onKey">Called for each real key event. Return true to keep the key away from this PC.</param>
    public KeyboardHook(Func<KeyEvent, bool> onKey)
    {
        _onKey = onKey;
        _callback = Callback;
        _handle = SetWindowsHookExW(
            LowLevelKeyboard, Marshal.GetFunctionPointerForDelegate(_callback), GetModuleHandleW(null), 0);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint HookProc(int code, nint wParam, nint lParam);

    public bool Installed => _handle != 0;

    public void Dispose()
    {
        if (_handle != 0)
        {
            UnhookWindowsHookEx(_handle);
            _handle = 0;
        }
    }

    private nint Callback(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var info = (KBDLLHOOKSTRUCT*)lParam;

            // Skip keys that software typed, including a Porthole host on this same PC.
            // Forwarding those would send them round in a circle.
            if ((info->Flags & FlagInjected) == 0)
            {
                var key = new KeyEvent(
                    (ushort)info->ScanCode,
                    (info->Flags & FlagExtended) != 0,
                    (info->Flags & FlagUp) != 0,
                    (ushort)info->VirtualKey);

                if (_onKey(key))
                {
                    return 1;
                }
            }
        }

        return CallNextHookEx(0, code, wParam, lParam);
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWindowsHookExW(int hookId, nint callback, nint module, uint threadId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hook);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
