using System.Security.Cryptography;
using CustodyLog.Core.Checkpoints;

namespace CustodyLog.Core.Tests.Support;

/// <summary>An in-memory ES256 signer for tests. The production signers live in adapters.</summary>
internal sealed class TestSigner : IChainSigner, IDisposable
{
    private readonly ECDsa _key;

    public TestSigner(string keyId, ECCurve? curve = null)
    {
        KeyId = keyId;
        _key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
    }

    public string KeyId { get; }

    /// <summary>The public key as DER SubjectPublicKeyInfo, the form the verifier trusts.</summary>
    public ReadOnlyMemory<byte> PublicKey => _key.ExportSubjectPublicKeyInfo();

    public Task<byte[]> SignAsync(
        ReadOnlyMemory<byte> signedBytes,
        CancellationToken cancellationToken
    ) => Task.FromResult(Sign(signedBytes.Span));

    /// <summary>ES256 in IEEE P1363 form.</summary>
    public byte[] Sign(ReadOnlySpan<byte> signedBytes) =>
        _key.SignData(
            signedBytes,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation
        );

    /// <summary>A signed checkpoint document over <paramref name="fields"/> (fields.KeyId is used as given).</summary>
    public string Document(CheckpointFields fields) =>
        CheckpointDocument.Serialize(
            new SignedCheckpoint(fields, Sign(fields.SignedBytes().Value))
        );

    public Es256SignatureVerifier TrustingVerifier() =>
        Es256SignatureVerifier.FromSubjectPublicKeyInfo([new(KeyId, PublicKey)]);

    public void Dispose() => _key.Dispose();
}
