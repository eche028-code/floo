using System.Security.Cryptography;
using System.Text.Json;

namespace Floo.Core.Update;

/// <summary>
/// The signed file published with every release (<see cref="ReleaseFiles.Manifest"/>):
///
///   { "format": 1, "key": "&lt;key id&gt;", "manifest": "&lt;base64 manifest JSON&gt;", "signature": "&lt;base64&gt;" }
///
/// The signature is ECDSA P-256 over the exact manifest bytes, with SHA-256. The private key
/// lives only on the PC that builds releases, so neither GitHub nor anyone who gets into the
/// GitHub account can hand Floo a build it will install.
/// </summary>
public static class ReleaseSignature
{
    private const int MaxEnvelopeBytes = 64 * 1024;

    public static byte[] Sign(ReleaseManifest manifest, ECDsa key)
    {
        var payload = manifest.ToJson();
        var signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteNumber("format", ReleaseManifest.Format);
            json.WriteString("key", KeyId(key.ExportSubjectPublicKeyInfo()));
            json.WriteString("manifest", Convert.ToBase64String(payload));
            json.WriteString("signature", Convert.ToBase64String(signature));
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Returns the manifest if one of <paramref name="trustedKeys"/> (base64 SubjectPublicKeyInfo)
    /// signed it. Throws <see cref="UpdateException"/> otherwise.
    /// </summary>
    public static ReleaseManifest Verify(ReadOnlySpan<byte> envelope, IReadOnlyList<string> trustedKeys)
    {
        if (envelope.Length > MaxEnvelopeBytes)
        {
            throw new UpdateException("The release description is far too large to be genuine.");
        }

        byte[] payload;
        byte[] signature;
        try
        {
            var reader = new Utf8JsonReader(envelope);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            payload = Convert.FromBase64String(root.GetProperty("manifest").GetString() ?? string.Empty);
            signature = Convert.FromBase64String(root.GetProperty("signature").GetString() ?? string.Empty);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new UpdateException("The release description is damaged.", e);
        }

        foreach (var trusted in trustedKeys)
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(trusted), out _);
            if (key.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return ReleaseManifest.Parse(payload);
            }
        }

        throw new UpdateException(
            "The release on GitHub is not signed with Floo's release key, so it was not installed. " +
            "If you did not publish it yourself, someone else may have.");
    }

    /// <summary>A short name for a public key: the first 16 hex digits of its SHA-256.</summary>
    public static string KeyId(byte[] subjectPublicKeyInfo) =>
        Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo))[..16];
}

/// <summary>The names of the files every release carries.</summary>
public static class ReleaseFiles
{
    public const string Manifest = "floo-update.json";
}

/// <summary>Where releases are published.</summary>
public sealed record UpdateSource(Uri Releases)
{
    /// <summary>The releases of Floo's GitHub repository. Needs no sign-in: the repository is public.</summary>
    public static UpdateSource GitHub { get; } = new(new Uri("https://github.com/eche028-code/floo/releases/"));

    /// <summary>The signed description of the newest release. GitHub redirects this to the file itself.</summary>
    public Uri Latest => new(Releases, $"latest/download/{ReleaseFiles.Manifest}");

    public Uri InstallerOf(ReleaseManifest release) => new(Releases, $"download/v{release.Version}/{release.Installer}");
}
