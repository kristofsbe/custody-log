using CustodyLog.Core;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;

namespace CustodyLog.Adapters.Signing.Tests;

/// <summary>
/// One contract for every <see cref="IChainSigner"/>: signatures are 64-byte IEEE P1363 ES256 over the signed
/// bytes, verify under the signer's public key, and fail for tampered bytes or signatures; the key id is stable.
/// </summary>
public abstract class ChainSignerContract
{
    protected const string KeyId = "contract-key-1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A signer with key id <see cref="KeyId"/> and the PEM of its public key.</summary>
    protected abstract (IChainSigner Signer, string PublicKeyPem) CreateSigner();

    private static readonly byte[] SignedBytes = new CheckpointFields(
        7,
        Hash32.Sha256("head"u8),
        KeyId,
        Timestamp.FromMicros(1_773_484_920_000_000)
    )
        .SignedBytes()
        .Value;

    [Fact]
    public async Task SignatureVerifiesUnderThePublicKey()
    {
        var (signer, pem) = CreateSigner();
        using var verifier = Verifier(pem);
        var signature = await signer.SignAsync(SignedBytes, Ct);
        Assert.True(verifier.Verify(KeyId, SignedBytes, signature));
    }

    [Fact]
    public async Task SignatureIs64BytesP1363()
    {
        var (signer, _) = CreateSigner();
        var signature = await signer.SignAsync(SignedBytes, Ct);
        Assert.Equal(CheckpointDocument.SignatureLength, signature.Length);
    }

    [Fact]
    public async Task TamperedBytesDoNotVerify()
    {
        var (signer, pem) = CreateSigner();
        using var verifier = Verifier(pem);
        var signature = await signer.SignAsync(SignedBytes, Ct);
        for (var i = 0; i < SignedBytes.Length; i++)
        {
            var tampered = (byte[])SignedBytes.Clone();
            tampered[i] ^= 0x01;
            Assert.False(verifier.Verify(KeyId, tampered, signature), $"byte {i}");
        }
    }

    [Fact]
    public async Task TamperedSignatureDoesNotVerify()
    {
        var (signer, pem) = CreateSigner();
        using var verifier = Verifier(pem);
        var signature = await signer.SignAsync(SignedBytes, Ct);
        foreach (var i in (int[])[0, 31, 32, 63])
        {
            var tampered = (byte[])signature.Clone();
            tampered[i] ^= 0x80;
            Assert.False(verifier.Verify(KeyId, SignedBytes, tampered), $"byte {i}");
        }

        Assert.False(verifier.Verify(KeyId, SignedBytes, signature.AsSpan(0, 63)));
    }

    [Fact]
    public async Task KeyIdIsStableAndComparedOrdinally()
    {
        var (signer, pem) = CreateSigner();
        Assert.Equal(KeyId, signer.KeyId);
        var signature = await signer.SignAsync(SignedBytes, Ct);
        Assert.Equal(KeyId, signer.KeyId);
        using var verifier = Verifier(pem);
        Assert.False(verifier.Verify("Contract-Key-1", SignedBytes, signature));
        Assert.False(verifier.Verify("other-key", SignedBytes, signature));
    }

    [Fact]
    public async Task IssuedCheckpointIsValidAndAnEditedOneIsNot()
    {
        var (signer, pem) = CreateSigner();
        using var verifier = Verifier(pem);
        var issued = await CheckpointIssuer.IssueAsync(
            signer,
            new ChainHead(3, Hash32.Sha256("three"u8)),
            Timestamp.FromMicros(1_773_484_920_000_000),
            Ct
        );
        Assert.Equal("checkpoints/00000000000000000003.json", issued.BlobName);
        Assert.IsType<ValidCheckpoint>(CheckpointValidator.Validate(3, issued.Document, verifier));

        var edited = issued.Document.Replace("\"seq\":3", "\"seq\":4", StringComparison.Ordinal);
        Assert.IsType<InvalidCheckpoint>(CheckpointValidator.Validate(4, edited, verifier));
    }

    private static Es256SignatureVerifier Verifier(string pem) =>
        TrustedKeys.CreateVerifier([new TrustedKey(KeyId, pem)]);
}
