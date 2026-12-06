using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Floo.Core.Net;

namespace Floo.Core.Security;

/// <summary>A PC picked by name in the admin panel, kept by Tailscale's stable ID for it.</summary>
public sealed record AllowedPc(string Id, string Name);

/// <summary>
/// Who may connect to this PC, and which PCs this one may connect to. Set in the admin panel.
/// Out of the box every Windows PC on the person's Tailscale network may do both.
/// </summary>
public sealed record AccessSettings
{
    /// <summary>True to let every Windows PC on the Tailscale network connect to this one.</summary>
    public bool IncomingFromAll { get; init; } = true;

    /// <summary>When <see cref="IncomingFromAll"/> is false, the PCs that may connect.</summary>
    public IReadOnlyList<AllowedPc> IncomingAllowed { get; init; } = [];

    /// <summary>True to let this PC connect to every Windows PC on the Tailscale network.</summary>
    public bool OutgoingToAll { get; init; } = true;

    /// <summary>When <see cref="OutgoingToAll"/> is false, the PCs this one may connect to.</summary>
    public IReadOnlyList<AllowedPc> OutgoingAllowed { get; init; } = [];

    /// <summary>Most PCs either list may hold; a Tailscale network of one person is far smaller.</summary>
    public const int MaxListed = 500;

    public bool AllowsIn(TailnetDevice device) =>
        IncomingFromAll || IncomingAllowed.Any(pc => Matches(pc, device));

    public bool AllowsOut(TailnetDevice device) =>
        OutgoingToAll || OutgoingAllowed.Any(pc => Matches(pc, device));

    /// <summary>Lists trimmed to size, names tidied, duplicates and blank IDs dropped.</summary>
    public AccessSettings Tidy() => this with
    {
        IncomingAllowed = TidyList(IncomingAllowed),
        OutgoingAllowed = TidyList(OutgoingAllowed),
    };

    private static bool Matches(AllowedPc pc, TailnetDevice device) =>
        pc.Id.Length > 0 && string.Equals(pc.Id, device.Id, StringComparison.Ordinal);

    private static AllowedPc[] TidyList(IReadOnlyList<AllowedPc>? list) =>
        (list ?? [])
            .Where(pc => !string.IsNullOrWhiteSpace(pc.Id) && pc.Id.Length <= 64)
            .DistinctBy(pc => pc.Id, StringComparer.Ordinal)
            .Take(MaxListed)
            .Select(pc => new AllowedPc(pc.Id.Trim(), Wire.DeviceNames.Clean(pc.Name ?? string.Empty)))
            .ToArray();
}

/// <summary>A salted PBKDF2-SHA256 hash of the admin password. The password itself is never stored.</summary>
public sealed record PasswordHash(string Salt, string Hash, int Iterations);

/// <summary>The admin panel's password: rules for choosing one, hashing and checking.</summary>
public static class AdminPassword
{
    public const int MinLength = 6;
    public const int MaxLength = 128;

    /// <summary>Slow on purpose: about a quarter of a second per guess on a typical PC.</summary>
    public const int Iterations = 600_000;

    /// <summary>Why <paramref name="password"/> cannot be used, or null if it can.</summary>
    public static string? Problem(string? password) => password switch
    {
        null or { Length: 0 } => "Type a password.",
        { Length: < MinLength } => $"Use at least {MinLength} characters.",
        { Length: > MaxLength } => $"Use at most {MaxLength} characters.",
        _ when password.Any(char.IsControl) => "Use letters, digits, spaces and punctuation only.",
        _ => null,
    };

    public static PasswordHash Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return new PasswordHash(Convert.ToBase64String(salt), Convert.ToBase64String(Derive(password, salt, Iterations)), Iterations);
    }

    public static bool Verify(string? password, PasswordHash? stored)
    {
        if (password is null || stored is null || stored.Iterations is < 1 or > 10_000_000)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(stored.Salt);
            var expected = Convert.FromBase64String(stored.Hash);
            return expected.Length == 32 &&
                   CryptographicOperations.FixedTimeEquals(Derive(password, salt, stored.Iterations), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
}

internal sealed class AccessFile
{
    public int Version { get; set; } = 1;

    public AccessSettings Settings { get; set; } = new();

    public PasswordHash? Password { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AccessFile))]
[JsonSerializable(typeof(AccessRequest))]
[JsonSerializable(typeof(AccessReply))]
internal sealed partial class AccessJsonContext : JsonSerializerContext;

/// <summary>
/// The admin panel's settings and password hash, in a small JSON file in the host's own data
/// folder. For the installed service that is in the SYSTEM profile, which ordinary users can
/// neither read nor change: the settings change only through the service, with the password.
/// </summary>
public sealed class AccessStore
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private AccessFile _file = new();
    private (DateTime Written, long Length) _stamp = (default, -2);

    private AccessStore(string path) => _path = path;

    public string Path => _path;

    /// <summary>Opens the store kept in <paramref name="directory"/>. Nothing is read or written yet.</summary>
    public static AccessStore Open(string directory) => new(System.IO.Path.Combine(System.IO.Path.GetFullPath(directory), "access.json"));

    /// <summary>
    /// The current settings, read again whenever the file has changed. Throws
    /// <see cref="InvalidDataException"/> when the file is damaged: callers refuse connections
    /// rather than guess who is allowed.
    /// </summary>
    public AccessSettings Settings
    {
        get
        {
            lock (_gate)
            {
                RefreshIfChanged();
                return _file.Settings;
            }
        }
    }

    public bool PasswordIsSet
    {
        get
        {
            lock (_gate)
            {
                RefreshIfChanged();
                return _file.Password is not null;
            }
        }
    }

    public bool CheckPassword(string password)
    {
        PasswordHash? stored;
        lock (_gate)
        {
            RefreshIfChanged();
            stored = _file.Password;
        }

        return AdminPassword.Verify(password, stored);
    }

    public void SaveSettings(AccessSettings settings)
    {
        lock (_gate)
        {
            RefreshIfChanged();
            _file.Settings = settings.Tidy();
            Save();
        }
    }

    /// <summary>Sets a new password, or with null removes it so that the next person to open the panel chooses one.</summary>
    public void SetPassword(string? password)
    {
        var hash = password is null ? null : AdminPassword.Create(password);
        lock (_gate)
        {
            RefreshIfChanged();
            _file.Password = hash;
            Save();
        }
    }

    private (DateTime Written, long Length) ReadStamp()
    {
        var info = new FileInfo(_path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, -1);
    }

    private void RefreshIfChanged()
    {
        var stamp = ReadStamp();
        if (stamp == _stamp)
        {
            return;
        }

        if (stamp.Length < 0)
        {
            _file = new AccessFile();
            _stamp = stamp;
            return;
        }

        try
        {
            var file = JsonSerializer.Deserialize(File.ReadAllBytes(_path), AccessJsonContext.Default.AccessFile)
                       ?? throw new JsonException("The file is empty.");
            file.Settings = (file.Settings ?? new AccessSettings()).Tidy();
            _file = file;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Floo's access settings at {_path} are damaged: {e.Message}", e);
        }

        _stamp = stamp;
    }

    private void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var temp = $"{_path}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_file, AccessJsonContext.Default.AccessFile));
        File.Move(temp, _path, overwrite: true);
        _stamp = ReadStamp();
    }
}
