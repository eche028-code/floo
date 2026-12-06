using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using Floo.Core.Net;
using Floo.Core.Security;

namespace Floo.Tests;

public class SecurityTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(32)]
    public void Base32_RoundTrips(int length)
    {
        var data = RandomNumberGenerator.GetBytes(length);
        var decoded = new byte[length];

        Assert.True(Base32.TryDecode(Base32.Encode(data), decoded));
        Assert.Equal(data, decoded);
    }

    [Fact]
    public void Base32_ReadsLookAlikeLettersAsDigits()
    {
        var expected = new byte[5];
        var actual = new byte[5];
        Assert.True(Base32.TryDecode("01101101", expected));

        Assert.True(Base32.TryDecode("oIlOiLo1", actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("0000000")]    // too short
    [InlineData("000000000")]  // too long
    [InlineData("0000000U")]   // U is not in the alphabet
    [InlineData("0000000!")]
    public void Base32_RejectsMalformedText(string text)
    {
        Assert.False(Base32.TryDecode(text, new byte[5]));
    }

    [Theory]
    [InlineData(SslProtocols.Tls13, TlsCipherSuite.TLS_AES_256_GCM_SHA384, true)]
    [InlineData(SslProtocols.Tls13, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256, true)]
    [InlineData(SslProtocols.Tls12, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, true)]
    [InlineData(SslProtocols.Tls12, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, true)]
    [InlineData(SslProtocols.Tls12, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA384, false)] // no authenticated encryption
    [InlineData(SslProtocols.Tls12, TlsCipherSuite.TLS_RSA_WITH_AES_256_GCM_SHA384, false)]         // no forward secrecy
    [InlineData(SslProtocols.Tls12, TlsCipherSuite.TLS_ECDH_ECDSA_WITH_AES_256_GCM_SHA384, false)]  // static ECDH: no forward secrecy
#pragma warning disable SYSLIB0039 // TLS 1.0 and 1.1 are obsolete: that is the point of the case
    [InlineData(SslProtocols.Tls11, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA, false)]
#pragma warning restore SYSLIB0039
    public void SecureTransport_AcceptsTls13_AndTls12OnlyWithForwardSecrecyAndAesGcm(
        SslProtocols protocol, TlsCipherSuite suite, bool accepted)
    {
        Assert.Equal(accepted, SecureTransport.IsStrongEnough(protocol, suite));
    }

    [Fact]
    public void PairingCode_PrintsAsSixGroupsOfFour_AndParsesBack()
    {
        var keyHash = RandomNumberGenerator.GetBytes(32);
        var code = PairingCode.Create(keyHash);
        var text = code.ToString();

        Assert.Matches("^([0-9A-Z]{4}-){5}[0-9A-Z]{4}$", text);
        Assert.True(PairingCode.TryParse(text, out var parsed));
        Assert.Equal(code.HostFingerprint, parsed.HostFingerprint);
        Assert.Equal(code.Secret, parsed.Secret);
        Assert.True(parsed.MatchesHost(keyHash));
    }

    [Fact]
    public void PairingCode_ParsesHoweverItWasTyped()
    {
        var code = PairingCode.Create(RandomNumberGenerator.GetBytes(32));
        var sloppy = " " + code.ToString().ToLowerInvariant().Replace("-", " ") + " ";

        Assert.True(PairingCode.TryParse(sloppy, out var parsed));
        Assert.Equal(code.Secret, parsed.Secret);
    }

    [Fact]
    public void PairingCode_DoesNotMatchAnotherHost()
    {
        var code = PairingCode.Create(RandomNumberGenerator.GetBytes(32));

        Assert.False(code.MatchesHost(RandomNumberGenerator.GetBytes(32)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD-EFGH")]
    [InlineData("not a code at all, sorry")]
    public void PairingCode_RejectsAnythingElse(string? text)
    {
        Assert.False(PairingCode.TryParse(text, out _));
    }

    [Fact]
    public void PairingCode_SecretsAreNotReused()
    {
        var keyHash = RandomNumberGenerator.GetBytes(32);

        Assert.NotEqual(PairingCode.Create(keyHash).Secret, PairingCode.Create(keyHash).Secret);
    }

    [Fact]
    public void DeviceIdentity_SurvivesAReload()
    {
        using var temp = new TempDirectory();
        string first;
        using (var created = DeviceIdentity.LoadOrCreate(temp.Path, "host"))
        {
            first = created.KeyHashHex;
            Assert.True(created.Certificate.HasPrivateKey);
        }

        using var reloaded = DeviceIdentity.LoadOrCreate(temp.Path, "host");

        Assert.Equal(first, reloaded.KeyHashHex);
        Assert.True(reloaded.Certificate.HasPrivateKey);
    }

    [Fact]
    public void DeviceIdentity_IsDifferentOnEveryDevice()
    {
        using var a = new TempDirectory();
        using var b = new TempDirectory();
        using var first = DeviceIdentity.LoadOrCreate(a.Path, "host");
        using var second = DeviceIdentity.LoadOrCreate(b.Path, "host");

        Assert.NotEqual(first.KeyHashHex, second.KeyHashHex);
    }

    [Fact]
    public void DeviceIdentity_IsNotStoredAsAPlainKeyFile()
    {
        using var temp = new TempDirectory();
        using var identity = DeviceIdentity.LoadOrCreate(temp.Path, "host");
        var onDisk = File.ReadAllBytes(Path.Combine(temp.Path, "identity.bin"));

        Assert.ThrowsAny<CryptographicException>(
            () => System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(onDisk, null));
    }

    [Fact]
    public void TrustStore_RemembersPeersAcrossInstances()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "peers.json");
        var key = RandomNumberGenerator.GetBytes(32);

        TrustStore.Open(path).Add(Peer("Laptop", key), replaceSameName: false);
        var reopened = TrustStore.Open(path);

        Assert.Equal("Laptop", reopened.FindByKey(key)?.Name);
        Assert.Equal(Convert.ToHexString(key), reopened.FindByName("laptop")?.KeyHash);
        Assert.Null(reopened.FindByKey(RandomNumberGenerator.GetBytes(32)));
    }

    [Fact]
    public void TrustStore_SeesChangesMadeByAnotherInstance()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "peers.json");
        var key = RandomNumberGenerator.GetBytes(32);
        var running = TrustStore.Open(path);
        var other = TrustStore.Open(path);

        other.Add(Peer("Laptop", key), replaceSameName: false);
        Assert.NotNull(running.FindByKey(key));

        Assert.True(other.Remove("Laptop"));
        Assert.Null(running.FindByKey(key));
    }

    [Fact]
    public void TrustStore_SameKeyReplacesTheOldRecord()
    {
        using var temp = new TempDirectory();
        var store = TrustStore.Open(Path.Combine(temp.Path, "peers.json"));
        var key = RandomNumberGenerator.GetBytes(32);

        store.Add(Peer("Old name", key), replaceSameName: false);
        store.Add(Peer("New name", key), replaceSameName: false);

        Assert.Equal("New name", Assert.Single(store.Peers).Name);
    }

    [Fact]
    public void TrustStore_NameClash_KeepsBothOrReplaces()
    {
        using var temp = new TempDirectory();
        var store = TrustStore.Open(Path.Combine(temp.Path, "peers.json"));
        var first = RandomNumberGenerator.GetBytes(32);
        var second = RandomNumberGenerator.GetBytes(32);
        var third = RandomNumberGenerator.GetBytes(32);

        store.Add(Peer("Laptop", first), replaceSameName: false);
        var kept = store.Add(Peer("Laptop", second), replaceSameName: false);
        Assert.Equal("Laptop-2", kept.Name);
        Assert.Equal(2, store.Peers.Count);

        store.Add(Peer("Laptop", third), replaceSameName: true);
        Assert.Equal(Convert.ToHexString(third), store.FindByName("Laptop")?.KeyHash);
        Assert.Null(store.FindByKey(first));
        Assert.NotNull(store.FindByKey(second));
    }

    [Fact]
    public void TrustStore_RefusesADamagedFile()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "peers.json");
        File.WriteAllText(path, "{ this is not json");

        Assert.Throws<InvalidDataException>(() => TrustStore.Open(path));
    }

    private static PeerRecord Peer(string name, byte[] key) => new()
    {
        Name = name,
        KeyHash = Convert.ToHexString(key),
        PairedAt = DateTimeOffset.UtcNow,
    };
}

/// <summary>A scratch folder that is deleted when the test ends.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "floo-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
