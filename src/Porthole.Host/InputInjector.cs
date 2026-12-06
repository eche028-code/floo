using System.Runtime.InteropServices;
using Porthole.Core.Wire;

namespace Porthole.Host;

/// <summary>
/// Applies a viewer's mouse and keyboard to this PC with the Windows SendInput call.
/// Remembers what is held down so that everything can be released when the viewer goes
/// away; otherwise a dropped connection could leave Shift or a mouse button stuck.
///
/// While the host runs as an ordinary app, Windows will not let it type into windows that
/// run as administrator or into UAC prompts. The always-on service in Phase 3 removes that limit.
/// </summary>
internal sealed unsafe partial class InputInjector
{
    /// <summary>Marks events as coming from Porthole, so a viewer on the same PC can tell them apart.</summary>
    public const nuint Signature = 0x504F5254; // "PORT"

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseMoveFlag = 0x0001;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseWheelFlag = 0x0800;
    private const uint MouseHWheelFlag = 0x1000;

    private const uint KeyExtended = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint KeyScanCode = 0x0008;

    private readonly Lock _gate = new();
    private readonly HashSet<KeyEvent> _keysDown = [];
    private readonly HashSet<MouseButton> _buttonsDown = [];

    public void Apply(MouseMove move) => SendMouse(move.X, move.Y, MouseMoveFlag | MouseAbsolute, 0);

    public void Apply(MouseButtonEvent button)
    {
        lock (_gate)
        {
            if (button.Pressed)
            {
                _buttonsDown.Add(button.Button);
            }
            else
            {
                _buttonsDown.Remove(button.Button);
            }
        }

        var (flag, data) = ButtonFlag(button.Button, button.Pressed);
        SendMouse(button.X, button.Y, MouseMoveFlag | MouseAbsolute | flag, data);
    }

    public void Apply(MouseWheel wheel) => SendMouse(
        wheel.X,
        wheel.Y,
        MouseMoveFlag | MouseAbsolute | (wheel.Horizontal ? MouseHWheelFlag : MouseWheelFlag),
        unchecked((uint)(int)wheel.Delta));

    public void Apply(KeyEvent key)
    {
        if (key.ScanCode == 0 && key.VirtualKey == 0)
        {
            return;
        }

        lock (_gate)
        {
            var pressed = key with { Released = false };
            if (key.Released)
            {
                _keysDown.Remove(pressed);
            }
            else
            {
                _keysDown.Add(pressed);
            }
        }

        SendKey(key);
    }

    /// <summary>Lets go of every key and button the viewer was holding.</summary>
    public void ReleaseAll()
    {
        KeyEvent[] keys;
        MouseButton[] buttons;
        lock (_gate)
        {
            keys = [.. _keysDown];
            buttons = [.. _buttonsDown];
            _keysDown.Clear();
            _buttonsDown.Clear();
        }

        foreach (var key in keys)
        {
            SendKey(key with { Released = true });
        }

        foreach (var button in buttons)
        {
            // No position: release wherever the pointer is now.
            var (flag, data) = ButtonFlag(button, pressed: false);
            Send(new INPUT { Type = InputMouse, Data = { Mouse = { Flags = flag, MouseData = data, ExtraInfo = Signature } } });
        }
    }

    private static (uint Flag, uint Data) ButtonFlag(MouseButton button, bool pressed) => button switch
    {
        MouseButton.Left => (pressed ? 0x0002u : 0x0004u, 0u),
        MouseButton.Right => (pressed ? 0x0008u : 0x0010u, 0u),
        MouseButton.Middle => (pressed ? 0x0020u : 0x0040u, 0u),
        MouseButton.X1 => (pressed ? 0x0080u : 0x0100u, 1u),
        MouseButton.X2 => (pressed ? 0x0080u : 0x0100u, 2u),
        _ => (0u, 0u),
    };

    private static void SendMouse(ushort x, ushort y, uint flags, uint data) => Send(new INPUT
    {
        Type = InputMouse,
        Data = { Mouse = { Dx = x, Dy = y, Flags = flags, MouseData = data, ExtraInfo = Signature } },
    });

    private static void SendKey(KeyEvent key)
    {
        var flags = key.Released ? KeyUp : 0;
        var input = new INPUT { Type = InputKeyboard };
        if (key.ScanCode != 0)
        {
            flags |= KeyScanCode | (key.Extended ? KeyExtended : 0);
            input.Data.Keyboard.Scan = key.ScanCode;
        }
        else
        {
            input.Data.Keyboard.Vk = key.VirtualKey;
        }

        input.Data.Keyboard.Flags = flags;
        input.Data.Keyboard.ExtraInfo = Signature;
        Send(input);
    }

    private static void Send(INPUT input) => SendInput(1, &input, sizeof(INPUT));

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint count, INPUT* inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;

        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
