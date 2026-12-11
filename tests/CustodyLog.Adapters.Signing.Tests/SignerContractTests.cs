using System.Security.Cryptography;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using CustodyLog.Core.Checkpoints;

namespace CustodyLog.Adapters.Signing.Tests;

public sealed class LocalEcdsaSignerContractTests : ChainSignerContract, IDisposable
{
    private readonly LocalEcdsaSigner _signer = LocalEcdsaSigner.Generate(KeyId);

    protected override (IChainSigner Signer, string PublicKeyPem) CreateSigner() =>
        (_signer, _signer.PublicKeyPem);

    public void Dispose() => _signer.Dispose();
}

public sealed class ManagedKeyChainSignerContractTests : ChainSignerContract, IDisposable
{
    private readonly FakeKeyStoreClient _client = new();

    protected override (IChainSigner Signer, string PublicKeyPem) CreateSigner() =>
        (new ManagedKeyChainSigner(_client, KeyId), _client.PublicKeyPem);

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// In-memory stand-in for the key store's cryptography client: it receives what the real service receives
/// (SignDataAsync hashes locally, the service signs the SHA-256 digest) and answers in the service's format.
/// </summary>
internal sealed class FakeKeyStoreClient : CryptographyClient, IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();

    public int Calls { get; private set; }

    /// <summary>Overrides what the fake returns (wrong algorithm, wrong length).</summary>
    public Func<byte[], SignResult>? Answer { get; set; }

    public override Task<SignResult> SignDataAsync(
        SignatureAlgorithm algorithm,
        byte[] data,
        CancellationToken cancellationToken = default
    )
    {
        Calls++;
        Assert.Equal(SignatureAlgorithm.ES256, algorithm);
        var digest = SHA256.HashData(data);
        var signature = _key.SignHash(digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Task.FromResult(
            Answer?.Invoke(signature)
                ?? CryptographyModelFactory.SignResult(
                    "https://keys.example.invalid/keys/checkpoint/1",
                    signature,
                    SignatureAlgorithm.ES256
                )
        );
    }

    public void Dispose() => _key.Dispose();
}
