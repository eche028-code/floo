namespace Floo.Core.Wire;

/// <summary>
/// Message types on <see cref="Channel.Input"/>, all viewer to host.
/// Pointer positions are fractions of the shared display: 0 is the left or top edge and
/// 65535 the right or bottom edge, so they mean the same thing whatever size the viewer's window is.
/// </summary>
public enum InputType : byte
{
    MouseMove = 1,
    MouseButton = 2,
    MouseWheel = 3,
    Key = 4,

    /// <summary>
    /// Ask the host to press Ctrl+Alt+Del. Windows does not let those keys be typed by
    /// software like other keys, so they travel as a request of their own. No payload.
    /// </summary>
    SecureAttention = 5,
}

public enum MouseButton : byte
{
    Left = 1,
    Right = 2,
    Middle = 3,
    X1 = 4,
    X2 = 5,
}

public readonly record struct MouseMove(ushort X, ushort Y)
{
    public byte[] Encode() => new WireWriter().WriteUInt16(X).WriteUInt16(Y).ToArray();

    public static MouseMove Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var message = new MouseMove(reader.ReadUInt16(), reader.ReadUInt16());
        reader.End();
        return message;
    }
}

public readonly record struct MouseButtonEvent(MouseButton Button, bool Pressed, ushort X, ushort Y)
{
    public byte[] Encode() => new WireWriter()
        .WriteByte((byte)Button).WriteBool(Pressed).WriteUInt16(X).WriteUInt16(Y).ToArray();

    public static MouseButtonEvent Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var button = reader.ReadByte();
        if (button is < (byte)MouseButton.Left or > (byte)MouseButton.X2)
        {
            throw new ProtocolException($"Unknown mouse button {button}.");
        }

        var message = new MouseButtonEvent((MouseButton)button, reader.ReadBool(), reader.ReadUInt16(), reader.ReadUInt16());
        reader.End();
        return message;
    }
}

/// <param name="Delta">Wheel movement in Windows units: 120 is one notch away from the user.</param>
public readonly record struct MouseWheel(short Delta, bool Horizontal, ushort X, ushort Y)
{
    public byte[] Encode() => new WireWriter()
        .WriteInt16(Delta).WriteBool(Horizontal).WriteUInt16(X).WriteUInt16(Y).ToArray();

    public static MouseWheel Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var message = new MouseWheel(reader.ReadInt16(), reader.ReadBool(), reader.ReadUInt16(), reader.ReadUInt16());
        reader.End();
        return message;
    }
}

/// <summary>
/// A key going down or up, identified by its position on the keyboard (the scan code) so the
/// host's own keyboard layout decides which character it makes.
/// </summary>
/// <param name="ScanCode">Hardware scan code, without the E0 prefix.</param>
/// <param name="Extended">True for keys that carry the E0 prefix: arrows, right Ctrl and Alt, the Windows keys.</param>
/// <param name="Released">True for key up.</param>
/// <param name="VirtualKey">Windows virtual-key code, which the host types by only when the scan code is zero.</param>
public readonly record struct KeyEvent(ushort ScanCode, bool Extended, bool Released, ushort VirtualKey)
{
    private const ushort VkPause = 0x13;
    private const ushort VkNumLock = 0x90;
    private const ushort VkRightShift = 0xA1;

    /// <summary>
    /// Makes a key event from what a Windows keyboard hook reports. The hook's "extended" flag
    /// is not always the E0 prefix: Windows also sets it for right Shift and Num Lock, which
    /// have none. Typed on the host with the prefix, those two are no key at all, so right
    /// Shift+/ would make "/" instead of "?".
    /// </summary>
    public static KeyEvent FromHook(ushort scanCode, bool extended, bool released, ushort virtualKey) => virtualKey switch
    {
        VkRightShift or VkNumLock => new KeyEvent(scanCode, Extended: false, released, virtualKey),

        // Pause shares Num Lock's scan code, so only its virtual key tells the host which it is.
        VkPause => new KeyEvent(0, Extended: false, released, virtualKey),
        _ => new KeyEvent(scanCode, extended, released, virtualKey),
    };

    public byte[] Encode() => new WireWriter()
        .WriteUInt16(ScanCode).WriteBool(Extended).WriteBool(Released).WriteUInt16(VirtualKey).ToArray();

    public static KeyEvent Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var message = new KeyEvent(reader.ReadUInt16(), reader.ReadBool(), reader.ReadBool(), reader.ReadUInt16());
        reader.End();
        return message;
    }
}
