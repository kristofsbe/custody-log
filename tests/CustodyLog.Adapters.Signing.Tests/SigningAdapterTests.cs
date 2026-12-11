using System.Security.Cryptography;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace CustodyLog.Adapters.Signing.Tests;

public sealed class SigningAdapterTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "custody-signing-" + Guid.NewGuid().ToString("N")
    );

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task KeygenWritesAPairTheSignerAndVerifierUse()
    {
        var paths = await LocalKeyFiles.GenerateAsync(_dir, "local-dev-1", Ct);
        Assert.Equal(Path.Combine(_dir, "local-dev-1.key.pem"), paths.PrivateKeyPath);
        Assert.Equal(Path.Combine(_dir, "local-dev-1.pub.pem"), paths.PublicKeyPath);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(paths.PrivateKeyPath)
            );
        }

        using var signer = await LocalEcdsaSigner.FromPemFileAsync(
            paths.PrivateKeyPath,
            "local-dev-1",
            Ct
        );
        var publicPem = await File.ReadAllTextAsync(paths.PublicKeyPath, Ct);
        Assert.Equal(signer.PublicKeyPem.Trim(), publicPem.Trim());
        using var verifier = TrustedKeys.CreateVerifier([new TrustedKey("local-dev-1", publicPem)]);
        var signature = await signer.SignAsync("bytes"u8.ToArray(), Ct);
        Assert.True(verifier.Verify("local-dev-1", "bytes"u8, signature));
    }

    [Fact]
    public async Task KeygenNeverOverwrites()
    {
        var first = await LocalKeyFiles.GenerateAsync(_dir, "k1", Ct);
        var before = await File.ReadAllTextAsync(first.PrivateKeyPath, Ct);
        await Assert.ThrowsAsync<IOException>(() => LocalKeyFiles.GenerateAsync(_dir, "k1", Ct));
        Assert.Equal(before, await File.ReadAllTextAsync(first.PrivateKeyPath, Ct));
    }

    [Fact]
    public void SignerNeverShowsKeyMaterial()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportPkcs8PrivateKeyPem();
        using var signer = LocalEcdsaSigner.FromPem(pem, "k1");
        Assert.Equal("LocalEcdsaSigner(k1)", signer.ToString());
        Assert.DoesNotContain("PRIVATE", signer.PublicKeyPem, StringComparison.Ordinal);
    }

    [Fact]
    public void SignerRejectsOtherCurvesAndPublicKeys()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() =>
            LocalEcdsaSigner.FromPem(p384.ExportPkcs8PrivateKeyPem(), "k1")
        );
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<ArgumentException>(() =>
            LocalEcdsaSigner.FromPem(p256.ExportSubjectPublicKeyInfoPem(), "k1")
        );
    }

    [Fact]
    public void VerifierRejectsPrivateKeysAndOtherCurves()
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<ArgumentException>(() =>
            TrustedKeys.CreateVerifier([new TrustedKey("k1", p256.ExportPkcs8PrivateKeyPem())])
        );
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() =>
            TrustedKeys.CreateVerifier([new TrustedKey("k1", p384.ExportSubjectPublicKeyInfoPem())])
        );
        Assert.Throws<ArgumentException>(() =>
            TrustedKeys.CreateVerifier([new TrustedKey("k1", "not pem")])
        );
    }

    [Theory]
    [InlineData("local-dev-1", true)]
    [InlineData("Officer-Ana.2", true)]
    [InlineData("", false)]
    [InlineData("-leading-dash", false)]
    [InlineData("https://keys.example.invalid/keys/k1", false)]
    [InlineData("has space", false)]
    public void KeyIdsAreOpaqueNamesNotUrls(string keyId, bool valid) =>
        Assert.Equal(valid, KeyIds.IsValid(keyId));

    [Theory]
    [InlineData("/keys/local-dev-1.pub.pem", "local-dev-1")]
    [InlineData("/keys/local-dev-1.key.pem", "local-dev-1")]
    [InlineData("/keys/prod-2.pem", "prod-2")]
    [InlineData("/keys/bad name.pem", null)]
    public void KeyIdFromFileName(string path, string? keyId) =>
        Assert.Equal(keyId, KeyIds.FromFileName(path));

    [Fact]
    public void ManagedSignerRejectsAUrlAsKeyId()
    {
        using var client = new FakeKeyStoreClient();
        Assert.Throws<ArgumentException>(() =>
            new ManagedKeyChainSigner(client, "https://keys.example.invalid/keys/k1")
        );
    }

    [Fact]
    public async Task ManagedSignerRejectsAnswersThatAreNotEs256P1363()
    {
        using var client = new FakeKeyStoreClient();
        var signer = new ManagedKeyChainSigner(client, "k1");

        client.Answer = signature =>
            CryptographyModelFactory.SignResult("kid", signature[..63], SignatureAlgorithm.ES256);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            signer.SignAsync("bytes"u8.ToArray(), Ct)
        );

        client.Answer = signature =>
            CryptographyModelFactory.SignResult("kid", signature, SignatureAlgorithm.ES384);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            signer.SignAsync("bytes"u8.ToArray(), Ct)
        );
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public void PublicKeyPemFromAStoredKeyMatchesTheKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var jwk = new JsonWebKey(key, includePrivateParameters: false);
        Assert.Equal(key.ExportSubjectPublicKeyInfoPem(), ManagedKeyChainSigner.PublicKeyPem(jwk));
    }
}
