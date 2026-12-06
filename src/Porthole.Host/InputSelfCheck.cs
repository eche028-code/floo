using System.Diagnostics;
using System.Runtime.InteropServices;
using Porthole.Core.Wire;

namespace Porthole.Host;

/// <summary>
/// Confirms that this PC accepts injected keyboard and mouse input, without disturbing
/// whoever is using it. The keyboard test presses F24, a key no real keyboard has, and
/// catches it again before any program sees it. The mouse test moves the pointer to the
/// exact spot it is already on.
/// </summary>
internal static unsafe partial class InputSelfCheck
{
    private const int LowLevelKeyboard = 13;
    private const ushort F24ScanCode = 0x76;
    private const ushort F24VirtualKey = 0x87;
    private const uint FlagInjected = 0x10;
    private const uint FlagUp = 0x80;
    private const uint PmRemove = 1;

    [ThreadStatic]
    private static List<(uint Scan, uint Flags)>? _seen;

    public sealed record Result(bool Keyboard, bool Mouse, string KeyboardDetail, string MouseDetail);

    /// <summary>
    /// Makes this process see real screen pixels. Without it, Windows hands a program scaled
    /// coordinates on displays set to 125% or 150%, and pointer positions come out slightly off.
    /// Call once at start-up, before anything asks about the screen.
    /// </summary>
    public static void UseRealPixels() => SetProcessDpiAwarenessContext(-4); // per-monitor, version 2

    public static Result Run()
    {
        var injector = new InputInjector();
        var (keyboard, keyboardDetail) = CheckKeyboard(injector);
        var (mouse, mouseDetail) = CheckMouse(injector);
        return new Result(keyboard, mouse, keyboardDetail, mouseDetail);
    }

    private static (bool Ok, string Detail) CheckKeyboard(InputInjector injector)
    {
        _seen = [];
        HookProc callback = Callback;
        var hook = SetWindowsHookExW(
            LowLevelKeyboard, Marshal.GetFunctionPointerForDelegate(callback), GetModuleHandleW(null), 0);
        if (hook == 0)
        {
            return (false, "could not watch for the test key, so none was sent");
        }

        try
        {
            injector.Apply(new KeyEvent(F24ScanCode, Extended: false, Released: false, F24VirtualKey));
            injector.Apply(new KeyEvent(F24ScanCode, Extended: false, Released: true, F24VirtualKey));

            // Windows delivers hook calls through this thread's message queue.
            var started = Stopwatch.GetTimestamp();
            while (_seen.Count < 2 && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 1000)
            {
                while (PeekMessageW(out var message, 0, 0, 0, PmRemove))
                {
                    TranslateMessage(in message);
                    DispatchMessageW(in message);
                }

                Thread.Sleep(1);
            }
        }
        finally
        {
            UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
        }

        if (_seen.Count < 2)
        {
            return (false, $"sent a test key press and release but saw {_seen.Count} of 2 arrive");
        }

        var down = _seen[0];
        var up = _seen[1];
        var correct = down.Scan == F24ScanCode && up.Scan == F24ScanCode &&
                      (down.Flags & FlagUp) == 0 && (up.Flags & FlagUp) != 0 &&
                      (down.Flags & FlagInjected) != 0;
        return correct
            ? (true, "a test key press and release arrived intact and were kept away from your apps")
            : (false, $"the test key arrived altered (scan {down.Scan:X}/{up.Scan:X}, flags {down.Flags:X}/{up.Flags:X})");
    }

    private static (bool Ok, string Detail) CheckMouse(InputInjector injector)
    {
        var width = GetSystemMetrics(0);
        var height = GetSystemMetrics(1);
        if (width <= 0 || height <= 0)
        {
            return (false, "could not read the screen size");
        }

        // The test only means something while the mouse is at rest, so wait for a still moment.
        var misses = 0;
        var lastMiss = string.Empty;
        for (var attempt = 0; attempt < 20 && misses < 3; attempt++)
        {
            if (!GetCursorPos(out var earlier))
            {
                return (false, "could not read the pointer position");
            }

            Thread.Sleep(40);
            if (!GetCursorPos(out var before) || before.X != earlier.X || before.Y != earlier.Y)
            {
                Thread.Sleep(150); // the person is moving the mouse; try again shortly
                continue;
            }

            if (before.X < 0 || before.Y < 0 || before.X >= width || before.Y >= height)
            {
                return (true, "skipped: the pointer is on another display");
            }

            var x = (ushort)Math.Round((before.X + 0.5) / width * 65535);
            var y = (ushort)Math.Round((before.Y + 0.5) / height * 65535);
            injector.Apply(new MouseMove(x, y));
            Thread.Sleep(20);

            if (GetCursorPos(out var after) && after.X == before.X && after.Y == before.Y)
            {
                return (true, "the pointer was placed exactly where it already was");
            }

            misses++;
            lastMiss = $"sent to ({before.X}, {before.Y}) of {width}x{height}, landed on ({after.X}, {after.Y})";
            Thread.Sleep(100);
        }

        return misses == 0
            ? (true, "skipped: the mouse was moving the whole time, so there was no still moment to test in")
            : (false, $"the pointer did not land where it was sent: {lastMiss}");
    }

    private static nint Callback(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var info = (KBDLLHOOKSTRUCT*)lParam;
            if (info->ExtraInfo == InputInjector.Signature)
            {
                _seen?.Add((info->ScanCode, info->Flags));
                return 1; // ours: stop it here
            }
        }

        return CallNextHookEx(0, code, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint SetWindowsHookExW(int hookId, nint callback, nint module, uint threadId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hook);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessageW(out MSG message, nint window, uint min, uint max, uint remove);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(in MSG message);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(in MSG message);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT point);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint context);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public POINT Point;
        public uint Private;
    }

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
