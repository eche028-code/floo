using System.Text.Json;
using System.Text.Json.Serialization;

namespace Porthole.Core.Security;

/// <summary>A device this PC has paired with.</summary>
public sealed record PeerRecord
{
    public required string Name { get; init; }

    /// <summary>Hex SHA-256 of the peer's public key. This is what gets checked on every connection.</summary>
    public required string KeyHash { get; init; }

    public DateTimeOffset PairedAt { get; init; }

    /// <summary>Where to reach the peer. Set on the viewer's list of hosts; empty on the host's list of viewers.</summary>
    public string? Address { get; init; }

    public int? Port { get; init; }
}

internal sealed class TrustFile
{
    public int Version { get; set; } = 1;

    public List<PeerRecord> Peers { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TrustFile))]
internal sealed partial class TrustJsonContext : JsonSerializerContext;

/// <summary>
/// The list of paired devices, kept in a small JSON file. Every lookup first checks whether
/// another process has rewritten the file, so revoking a device from a second command
/// takes effect on a host that is already running.
/// </summary>
public sealed class TrustStore
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private List<PeerRecord> _peers = [];
    private (DateTime Written, long Length) _stamp;

    private TrustStore(string path) => _path = path;

    public static TrustStore Open(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var store = new TrustStore(full);
        lock (store._gate)
        {
            store.Reload();
        }

        return store;
    }

    public IReadOnlyList<PeerRecord> Peers
    {
        get
        {
            lock (_gate)
            {
                RefreshIfChanged();
                return _peers.ToArray();
            }
        }
    }

    public PeerRecord? FindByKey(ReadOnlySpan<byte> keyHash)
    {
        var hex = Convert.ToHexString(keyHash);
        lock (_gate)
        {
            RefreshIfChanged();
            return _peers.FirstOrDefault(p => SameKey(p.KeyHash, hex));
        }
    }

    public PeerRecord? FindByName(string name)
    {
        lock (_gate)
        {
            RefreshIfChanged();
            return _peers.FirstOrDefault(p => SameName(p.Name, name));
        }
    }

    /// <summary>
    /// Stores a peer and returns the record as saved. A peer with the same key is replaced.
    /// When another peer already has the name, it is either replaced too
    /// (<paramref name="replaceSameName"/>) or the new one is given a numbered name.
    /// </summary>
    public PeerRecord Add(PeerRecord peer, bool replaceSameName)
    {
        lock (_gate)
        {
            RefreshIfChanged();
            _peers.RemoveAll(p => SameKey(p.KeyHash, peer.KeyHash));

            var name = peer.Name;
            if (replaceSameName)
            {
                _peers.RemoveAll(p => SameName(p.Name, name));
            }
            else
            {
                for (var suffix = 2; _peers.Any(p => SameName(p.Name, name)); suffix++)
                {
                    name = $"{peer.Name}-{suffix}";
                }
            }

            var stored = peer with { Name = name };
            _peers.Add(stored);
            Save();
            return stored;
        }
    }

    public bool Remove(string name)
    {
        lock (_gate)
        {
            RefreshIfChanged();
            if (_peers.RemoveAll(p => SameName(p.Name, name)) == 0)
            {
                return false;
            }

            Save();
            return true;
        }
    }

    private static bool SameKey(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private (DateTime Written, long Length) ReadStamp()
    {
        var info = new FileInfo(_path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, -1);
    }

    private void RefreshIfChanged()
    {
        if (ReadStamp() != _stamp)
        {
            Reload();
        }
    }

    private void Reload()
    {
        var stamp = ReadStamp();
        if (stamp.Length < 0)
        {
            _peers = [];
            _stamp = stamp;
            return;
        }

        try
        {
            var file = JsonSerializer.Deserialize(File.ReadAllBytes(_path), TrustJsonContext.Default.TrustFile);
            _peers = file?.Peers ?? [];
        }
        catch (JsonException e)
        {
            // Refuse to run rather than quietly forget who is trusted.
            throw new InvalidDataException($"The paired-device list at {_path} is damaged: {e.Message}", e);
        }

        _stamp = stamp;
    }

    private void Save()
    {
        var temp = $"{_path}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(
            temp,
            JsonSerializer.SerializeToUtf8Bytes(new TrustFile { Peers = _peers }, TrustJsonContext.Default.TrustFile));
        File.Move(temp, _path, overwrite: true);
        _stamp = ReadStamp();
    }
}
