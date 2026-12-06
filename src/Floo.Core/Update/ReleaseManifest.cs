using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Floo.Core.Update;

/// <summary>An update could not be checked, downloaded or trusted, for a reason worth showing as is.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// What a published release says about itself: its version and the exact installer that
/// belongs to it. It is only ever believed after its signature checks out (see
/// <see cref="ReleaseSignature"/>), and the installer is only ever run after its size and
/// SHA-256 match what it says here.
/// </summary>
public sealed partial record ReleaseManifest(
    string Version,
    string Installer,
    long Size,
    string Sha256,
    DateTimeOffset Published,
    string Notes)
{
    public const string Product = "Floo";
    public const int Format = 1;

    /// <summary>No real installer comes close; anything bigger is refused before it fills a disk.</summary>
    public const long MaxInstallerBytes = 512L * 1024 * 1024;

    public byte[] ToJson()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("product", Product);
            json.WriteNumber("format", Format);
            json.WriteString("version", Version);
            json.WriteString("installer", Installer);
            json.WriteNumber("size", Size);
            json.WriteString("sha256", Sha256);
            json.WriteString("published", Published.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            json.WriteString("notes", Notes);
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Reads and checks a manifest. Throws <see cref="UpdateException"/> for anything out of place.</summary>
    public static ReleaseManifest Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;

            if (Text(root, "product") != Product)
            {
                throw new UpdateException("The release is not a Floo release.");
            }

            if (!root.TryGetProperty("format", out var format) || format.GetInt32() != Format)
            {
                throw new UpdateException("The release is in a newer format than this Floo understands. Update by running FlooInstall.exe from GitHub.");
            }

            var version = Text(root, "version");
            if (FlooVersion.Parse(version) is null)
            {
                throw new UpdateException($"The release has an unreadable version \"{version}\".");
            }

            var installer = Text(root, "installer");
            if (!FileName().IsMatch(installer))
            {
                throw new UpdateException($"The release names an unexpected installer file \"{installer}\".");
            }

            var size = root.GetProperty("size").GetInt64();
            if (size is <= 0 or > MaxInstallerBytes)
            {
                throw new UpdateException($"The release gives an impossible installer size ({size} bytes).");
            }

            var sha256 = Text(root, "sha256").ToLowerInvariant();
            if (!Sha256Hex().IsMatch(sha256))
            {
                throw new UpdateException("The release gives no proper SHA-256 for its installer.");
            }

            var published = DateTimeOffset.Parse(Text(root, "published"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            var notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
            return new ReleaseManifest(version, installer, size, sha256, published, notes);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new UpdateException("The release description is damaged.", e);
        }
    }

    private static string Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : throw new KeyNotFoundException(name);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\\.exe$")]
    private static partial Regex FileName();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();
}

/// <summary>Floo's versions: three numbers, as in 0.5.0. Anything after a '+' or '-' is ignored.</summary>
public static class FlooVersion
{
    public static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var core = text.Trim().Split('+', '-')[0];
        return Version.TryParse(core, out var version) && version.Major >= 0 && version.Minor >= 0 && version.Build >= 0 && version.Revision < 0
            ? version
            : null;
    }

    /// <summary>True only when both read as versions and <paramref name="candidate"/> is the later one.</summary>
    public static bool IsNewer(string? candidate, string? current) =>
        Parse(candidate) is { } a && Parse(current) is { } b && a > b;
}
