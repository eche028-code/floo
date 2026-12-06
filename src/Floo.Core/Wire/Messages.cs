using System.Text;

namespace Floo.Core.Wire;

/// <summary>Message types on <see cref="Channel.Control"/>.</summary>
public enum ControlType : byte
{
    Hello = 1,
    HelloAck = 2,
    PairRequest = 3,
    PairResult = 4,
    Ping = 5,
    Pong = 6,
    Bye = 7,
}

public enum HelloMode : byte
{
    /// <summary>An already-paired viewer opening a normal session.</summary>
    Session = 1,

    /// <summary>A new viewer redeeming a pairing code.</summary>
    Pair = 2,

    /// <summary>
    /// A paired viewer asking the host to update Floo. Answered whatever protocol version the
    /// viewer speaks; see <see cref="UpdateRequest"/>.
    /// </summary>
    Update = 3,
}

/// <summary>What a session wants with the host's screen. The host shares its screen with one viewer at a time.</summary>
public enum ScreenClaim : byte
{
    /// <summary>Not the screen: pings and pairing. Never turned away for being busy.</summary>
    None = 0,

    /// <summary>The screen, if nobody else is using it.</summary>
    Ask = 1,

    /// <summary>The screen, even if another viewer is using it. That viewer is disconnected.</summary>
    TakeOver = 2,
}

public enum HelloStatus : byte
{
    Ok = 0,
    VersionMismatch = 1,
    NotPaired = 2,
    PairingClosed = 3,

    /// <summary>Another viewer is using the screen. The acknowledgement's detail names it.</summary>
    Busy = 4,
}

public enum PairStatus : byte
{
    Accepted = 0,
    WrongCode = 1,
    PairingClosed = 2,
}

/// <summary>First message on every connection, viewer to host. The version always comes first.</summary>
public sealed record Hello(ushort ProtocolVersion, HelloMode Mode, string DeviceName, string AppVersion, ScreenClaim Claim = ScreenClaim.None)
{
    public byte[] Encode() => new WireWriter()
        .WriteUInt16(ProtocolVersion)
        .WriteByte((byte)Mode)
        .WriteByte((byte)Claim)
        .WriteString(DeviceName)
        .WriteString(AppVersion)
        .ToArray();

    /// <summary>Reads only the version, so a newer layout can be refused without being parsed.</summary>
    public static ushort ReadVersion(ReadOnlySpan<byte> payload) => new WireReader(payload).ReadUInt16();

    public static Hello Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var version = reader.ReadUInt16();
        var mode = reader.ReadByte();
        if (mode is not ((byte)HelloMode.Session or (byte)HelloMode.Pair))
        {
            throw new ProtocolException($"Unknown hello mode {mode}.");
        }

        var claim = reader.ReadByte();
        if (claim > (byte)ScreenClaim.TakeOver || (mode == (byte)HelloMode.Pair && claim != (byte)ScreenClaim.None))
        {
            throw new ProtocolException($"Unknown screen claim {claim}.");
        }

        var name = DeviceNames.Clean(reader.ReadString(4 * Protocol.MaxDeviceNameLength));
        var appVersion = reader.ReadString(64);
        reader.End();
        return new Hello(version, (HelloMode)mode, name, appVersion, (ScreenClaim)claim);
    }
}

/// <summary>
/// A paired PC asking this one to update Floo to the newest release. Sent in place of a
/// <see cref="Hello"/>, laid out like one with mode <see cref="HelloMode.Update"/>: version,
/// mode, claim, name, app version.
///
/// Unlike every other message, this one and its <see cref="UpdateReply"/> keep their layout for
/// good, and a host answers them whatever protocol version the asker speaks. That is what lets
/// a PC that has moved to a newer Floo still bring an older one up to date. Hosts ignore
/// anything after the app version, so later versions may add fields at the end.
/// </summary>
/// <param name="TakeOver">Update even if another PC is using the screen; that PC is disconnected when Floo restarts.</param>
public sealed record UpdateRequest(ushort ProtocolVersion, string DeviceName, string AppVersion, bool TakeOver)
{
    public byte[] Encode() =>
        new Hello(ProtocolVersion, HelloMode.Update, DeviceName, AppVersion, TakeOver ? ScreenClaim.TakeOver : ScreenClaim.Ask).Encode();

    /// <summary>True when a first message is an update request rather than a hello.</summary>
    public static bool Is(ReadOnlySpan<byte> payload) => payload.Length >= 3 && payload[2] == (byte)HelloMode.Update;

    public static UpdateRequest Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var version = reader.ReadUInt16();
        if (reader.ReadByte() != (byte)HelloMode.Update)
        {
            throw new ProtocolException("Not an update request.");
        }

        var claim = reader.ReadByte();
        if (claim > (byte)ScreenClaim.TakeOver)
        {
            throw new ProtocolException($"Unknown screen claim {claim}.");
        }

        var name = DeviceNames.Clean(reader.ReadString(4 * Protocol.MaxDeviceNameLength));
        var appVersion = reader.ReadString(64);
        return new UpdateRequest(version, name, appVersion, claim == (byte)ScreenClaim.TakeOver);
    }
}

/// <summary>
/// How a host answered an <see cref="UpdateRequest"/>. The numbers match <see cref="HelloStatus"/>
/// where the meaning is the same, so that an older host's refusal still reads correctly.
/// </summary>
public enum UpdateReplyStatus : byte
{
    /// <summary>The host found a newer release and is installing it. The detail says which.</summary>
    Started = 0,

    /// <summary>The host runs a Floo too old to be updated from another PC.</summary>
    NotSupported = 1,

    NotPaired = 2,

    /// <summary>Another PC is using the host's screen. The detail names it.</summary>
    Busy = 4,

    /// <summary>The host already runs the newest release. The detail gives its version.</summary>
    UpToDate = 5,

    /// <summary>The host could not update. The detail says why.</summary>
    NotUpdated = 6,
}

/// <summary>The host's reply to an <see cref="UpdateRequest"/>. Its layout never changes; see there.</summary>
public sealed record UpdateReply(ushort ProtocolVersion, UpdateReplyStatus Status, string DeviceName, string Detail)
{
    /// <summary>Kept short so the whole reply fits <see cref="Protocol.PreAuthMaxPayload"/> even in three-byte characters.</summary>
    public const int MaxDetailLength = 200;

    public byte[] Encode() => new WireWriter()
        .WriteUInt16(ProtocolVersion)
        .WriteByte((byte)Status)
        .WriteString(DeviceName)
        .WriteString(CleanDetail(Detail))
        .ToArray();

    public static UpdateReply Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var version = reader.ReadUInt16();
        var raw = reader.ReadByte();
        var name = DeviceNames.Clean(reader.ReadString(4 * Protocol.MaxDeviceNameLength));
        var detail = CleanDetail(reader.ReadString(4 * MaxDetailLength));
        var status = raw switch
        {
            0 or 1 or 2 or 4 or 5 or 6 => (UpdateReplyStatus)raw,
            _ => UpdateReplyStatus.NotUpdated,
        };
        return new UpdateReply(version, status, name, detail);
    }

    private static string CleanDetail(string text)
    {
        var cleaned = new StringBuilder(Math.Min(text.Length, MaxDetailLength));
        foreach (var c in text)
        {
            if (cleaned.Length >= MaxDetailLength)
            {
                break;
            }

            if (!char.IsSurrogate(c))
            {
                cleaned.Append(char.IsControl(c) ? ' ' : c);
            }
        }

        return cleaned.ToString().Trim();
    }
}

/// <summary>The host's reply to <see cref="Hello"/>.</summary>
/// <param name="Detail">For <see cref="HelloStatus.Busy"/>, the name of the viewer using the screen. Otherwise empty.</param>
public sealed record HelloAck(ushort ProtocolVersion, HelloStatus Status, string DeviceName, string Detail = "")
{
    public byte[] Encode() => new WireWriter()
        .WriteUInt16(ProtocolVersion)
        .WriteByte((byte)Status)
        .WriteString(DeviceName)
        .WriteString(Detail)
        .ToArray();

    public static HelloAck Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var version = reader.ReadUInt16();
        if (version != Protocol.Version)
        {
            // A different version may lay the rest out differently, so stop here.
            return new HelloAck(version, HelloStatus.VersionMismatch, string.Empty);
        }

        var status = reader.ReadByte();
        if (status > (byte)HelloStatus.Busy)
        {
            throw new ProtocolException($"Unknown hello status {status}.");
        }

        var name = DeviceNames.Clean(reader.ReadString(4 * Protocol.MaxDeviceNameLength));
        var detailText = reader.ReadString(4 * Protocol.MaxDeviceNameLength);
        var detail = detailText.Length == 0 ? string.Empty : DeviceNames.Clean(detailText);
        reader.End();
        return new HelloAck(version, (HelloStatus)status, name, detail);
    }
}

/// <summary>Carries the one-time secret from a pairing code. Sent only after the host has proved its identity.</summary>
public sealed record PairRequest(byte[] Secret)
{
    public byte[] Encode() => new WireWriter().WriteBytes(Secret).ToArray();

    public static PairRequest Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var secret = reader.ReadBytes(64).ToArray();
        reader.End();
        return new PairRequest(secret);
    }
}

public sealed record PairResult(PairStatus Status)
{
    public byte[] Encode() => new WireWriter().WriteByte((byte)Status).ToArray();

    public static PairResult Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var status = reader.ReadByte();
        if (status > (byte)PairStatus.PairingClosed)
        {
            throw new ProtocolException($"Unknown pairing status {status}.");
        }

        reader.End();
        return new PairResult((PairStatus)status);
    }
}

/// <summary>Body of both Ping and Pong. The sender times the round trip by sequence number.</summary>
public sealed record PingMessage(ulong Sequence)
{
    public byte[] Encode() => new WireWriter().WriteUInt64(Sequence).ToArray();

    public static PingMessage Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var sequence = reader.ReadUInt64();
        reader.End();
        return new PingMessage(sequence);
    }
}

public sealed record Bye(string Reason)
{
    public byte[] Encode() => new WireWriter().WriteString(Reason).ToArray();

    public static Bye Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new WireReader(payload);
        var reason = reader.ReadString(256);
        reader.End();
        return new Bye(reason);
    }
}

/// <summary>Device names arrive from the network and end up on screen and in files, so they are cleaned first.</summary>
public static class DeviceNames
{
    public static string Local => Clean(Environment.MachineName);

    public static string Clean(string? raw)
    {
        if (raw is null)
        {
            return "unnamed";
        }

        var cleaned = new StringBuilder();
        foreach (var c in raw.Trim())
        {
            if (cleaned.Length >= Protocol.MaxDeviceNameLength)
            {
                break;
            }

            if (!char.IsControl(c) && !char.IsSurrogate(c))
            {
                cleaned.Append(c);
            }
        }

        return cleaned.Length == 0 ? "unnamed" : cleaned.ToString();
    }
}
