using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Floo.Core.Update;

return Release.Run(args);

/// <summary>
/// floo-release: makes and keeps the key that signs Floo releases, and signs them.
///
/// The private key is stored encrypted for this Windows user (DPAPI) in
/// %USERPROFILE%\.floo-release. Every installed Floo trusts only the public keys listed in
/// src\Floo.Core\Update\ReleaseKeys.cs, so a release signed with anything else is refused.
/// </summary>
internal static class Release
{
    private const string Usage = """
        floo-release new-key                Make the release signing key. Once only.
        floo-release public-key             Print the public key, as ReleaseKeys.cs lists it.
        floo-release export-key <file>      Write the key unencrypted, for a backup kept offline.
        floo-release import-key <file>      Restore the key from such a backup.
        floo-release sign <FlooInstall.exe> [--notes <text>] [--out <file>]
                                            Write the signed floo-update.json for that installer.
        floo-release verify <floo-update.json> [<FlooInstall.exe>]
                                            Check a release the way an installed Floo would.
        """;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Floo release signing key v1");

    private static string KeyFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".floo-release", "signing-key.bin");

    public static int Run(string[] args)
    {
        try
        {
            return args switch
            {
                ["new-key"] => NewKey(),
                ["public-key"] => PublicKey(),
                ["export-key", var file] => ExportKey(file),
                ["import-key", var file] => ImportKey(file),
                ["sign", var installer, .. var rest] => Sign(installer, rest),
                ["verify", var manifest] => Verify(manifest, null),
                ["verify", var manifest, var installer] => Verify(manifest, installer),
                _ => Fail(Usage),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or UpdateException)
        {
            return Fail(e.Message);
        }
    }

    private static int NewKey()
    {
        if (File.Exists(KeyFile))
        {
            return Fail($"A key already exists at {KeyFile}. Every installed Floo trusts it; making another would not replace it.");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Save(key);
        Console.WriteLine($"Made a new release key and stored it, encrypted for this Windows user, at {KeyFile}.");
        Console.WriteLine();
        Console.WriteLine("Put this public key in src\\Floo.Core\\Update\\ReleaseKeys.cs:");
        Console.WriteLine();
        Console.WriteLine($"    \"{Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())}\",");
        Console.WriteLine();
        Console.WriteLine("Then back the key up (floo-release export-key) somewhere offline. Without it, no new release");
        Console.WriteLine("can reach installed copies of Floo; each would need FlooInstall.exe run on it by hand.");
        return 0;
    }

    private static int PublicKey()
    {
        using var key = Load();
        var spki = key.ExportSubjectPublicKeyInfo();
        Console.WriteLine(Convert.ToBase64String(spki));
        Console.WriteLine($"key id {ReleaseSignature.KeyId(spki)}, {(ReleaseKeys.Trusted.Contains(Convert.ToBase64String(spki)) ? "trusted by this build of Floo" : "NOT in ReleaseKeys.cs")}");
        return 0;
    }

    private static int ExportKey(string file)
    {
        using var key = Load();
        File.WriteAllText(file, key.ExportPkcs8PrivateKeyPem());
        Console.WriteLine($"Wrote the release key, unencrypted, to {file}. Keep it offline, and delete this copy once it is safe.");
        return 0;
    }

    private static int ImportKey(string file)
    {
        if (File.Exists(KeyFile))
        {
            return Fail($"A key already exists at {KeyFile}. Move it away first if you really mean to replace it.");
        }

        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(file));
        Save(key);
        Console.WriteLine($"Restored the release key to {KeyFile}. You can delete {file} now.");
        return PublicKey();
    }

    private static int Sign(string installer, string[] rest)
    {
        string notes = string.Empty;
        var output = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(installer))!, ReleaseFiles.Manifest);
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--notes" when i + 1 < rest.Length:
                    notes = rest[++i];
                    break;
                case "--out" when i + 1 < rest.Length:
                    output = rest[++i];
                    break;
                default:
                    return Fail(Usage);
            }
        }

        var stamped = FileVersionInfo.GetVersionInfo(installer).ProductVersion;
        var version = FlooVersion.Parse(stamped)?.ToString(3)
                      ?? throw new UpdateException($"{installer} has no readable version ({stamped}).");
        var bytes = File.ReadAllBytes(installer);
        var manifest = new ReleaseManifest(
            version,
            Path.GetFileName(installer),
            bytes.LongLength,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            DateTimeOffset.UtcNow,
            notes.Replace("\\n", "\n", StringComparison.Ordinal));

        using var key = Load();
        var envelope = ReleaseSignature.Sign(manifest, key);

        // Read it back as an installed Floo would, so a key this build does not trust is caught here.
        var check = ReleaseSignature.Verify(envelope, ReleaseKeys.Trusted);
        if (check != manifest with { Published = check.Published })
        {
            return Fail("The signed release did not read back the same. Nothing was written.");
        }

        File.WriteAllBytes(output, envelope);
        Console.WriteLine($"Signed Floo {version}: {manifest.Installer}, {manifest.Size:N0} bytes, SHA-256 {manifest.Sha256}");
        Console.WriteLine($"Wrote {output}");
        return 0;
    }

    private static int Verify(string manifestFile, string? installer)
    {
        var manifest = ReleaseSignature.Verify(File.ReadAllBytes(manifestFile), ReleaseKeys.Trusted);
        Console.WriteLine($"Signature good. Floo {manifest.Version}, {manifest.Installer}, {manifest.Size:N0} bytes, published {manifest.Published:u}.");
        if (installer is not null)
        {
            var bytes = File.ReadAllBytes(installer);
            var matches = bytes.LongLength == manifest.Size && Convert.ToHexStringLower(SHA256.HashData(bytes)) == manifest.Sha256;
            Console.WriteLine(matches ? "The installer matches." : "The installer does NOT match.");
            return matches ? 0 : 1;
        }

        return 0;
    }

    private static void Save(ECDsa key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        var sealedKey = ProtectedData.Protect(key.ExportPkcs8PrivateKey(), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(KeyFile, sealedKey);
    }

    private static ECDsa Load()
    {
        if (!File.Exists(KeyFile))
        {
            throw new IOException($"No release key at {KeyFile}. Make one with \"floo-release new-key\", or restore a backup with \"import-key\".");
        }

        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), Entropy, DataProtectionScope.CurrentUser), out _);
        return key;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
