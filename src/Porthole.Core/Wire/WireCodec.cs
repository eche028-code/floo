using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Porthole.Core.Wire;

/// <summary>Builds a message payload field by field.</summary>
public sealed class WireWriter
{
    private readonly ArrayBufferWriter<byte> _buffer = new();

    public WireWriter WriteByte(byte value)
    {
        _buffer.GetSpan(1)[0] = value;
        _buffer.Advance(1);
        return this;
    }

    public WireWriter WriteUInt16(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.GetSpan(2), value);
        _buffer.Advance(2);
        return this;
    }

    public WireWriter WriteUInt64(ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.GetSpan(8), value);
        _buffer.Advance(8);
        return this;
    }

    public WireWriter WriteUInt32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.GetSpan(4), value);
        _buffer.Advance(4);
        return this;
    }

    public WireWriter WriteInt16(short value) => WriteUInt16(unchecked((ushort)value));

    public WireWriter WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public WireWriter WriteBytes(ReadOnlySpan<byte> value)
    {
        if (value.Length > ushort.MaxValue)
        {
            throw new ArgumentException("Blob too long for a 16-bit length prefix.", nameof(value));
        }

        WriteUInt16((ushort)value.Length);
        value.CopyTo(_buffer.GetSpan(value.Length));
        _buffer.Advance(value.Length);
        return this;
    }

    public WireWriter WriteString(string value) => WriteBytes(Encoding.UTF8.GetBytes(value));

    public byte[] ToArray() => _buffer.WrittenSpan.ToArray();
}

/// <summary>Reads a message payload field by field, refusing anything malformed.</summary>
public ref struct WireReader(ReadOnlySpan<byte> data)
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private ReadOnlySpan<byte> _rest = data;

    public byte ReadByte()
    {
        var value = Take(1)[0];
        return value;
    }

    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public short ReadInt16() => unchecked((short)ReadUInt16());

    public bool ReadBool() => ReadByte() switch
    {
        0 => false,
        1 => true,
        var other => throw new ProtocolException($"Expected 0 or 1 for a flag, got {other}."),
    };

    /// <summary>Everything not yet read. Use for a message whose tail is raw data.</summary>
    public ReadOnlySpan<byte> ReadRest()
    {
        var rest = _rest;
        _rest = default;
        return rest;
    }

    public ReadOnlySpan<byte> ReadBytes(int maxLength)
    {
        int length = ReadUInt16();
        if (length > maxLength)
        {
            throw new ProtocolException($"Field of {length} bytes exceeds the {maxLength}-byte limit.");
        }

        return Take(length);
    }

    public string ReadString(int maxBytes)
    {
        var bytes = ReadBytes(maxBytes);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ProtocolException("Text field is not valid UTF-8.");
        }
    }

    /// <summary>Call after the last field: a well-formed message has nothing left over.</summary>
    public readonly void End()
    {
        if (!_rest.IsEmpty)
        {
            throw new ProtocolException("Unexpected bytes after the end of the message.");
        }
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (_rest.Length < count)
        {
            throw new ProtocolException("Message is shorter than its fields require.");
        }

        var taken = _rest[..count];
        _rest = _rest[count..];
        return taken;
    }
}
