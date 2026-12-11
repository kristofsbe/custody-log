namespace CustodyLog.Core.Checkpoints;

/// <summary>
/// Signs checkpoint bytes with a key the database administrator does not control. Implementations live
/// in adapters (a local ECDSA key for development, a non-exportable cloud key in production).
/// </summary>
public interface IChainSigner
{
    /// <summary>Opaque name of the signing key; written into the checkpoint and the signed bytes.</summary>
    string KeyId { get; }

    /// <summary>
    /// ES256 over <paramref name="signedBytes"/> (ECDSA P-256 over <c>SHA-256(signedBytes)</c>). Returns the
    /// 64-byte IEEE P1363 form <c>r || s</c>.
    /// </summary>
    Task<byte[]> SignAsync(ReadOnlyMemory<byte> signedBytes, CancellationToken cancellationToken);
}

/// <summary>Checks a checkpoint signature against the verifier's trusted keys.</summary>
public interface ICheckpointSignatureVerifier
{
    /// <summary>
    /// True only when <paramref name="keyId"/> names a trusted key and <paramref name="signature"/> is a valid
    /// ES256 signature (IEEE P1363) of <paramref name="signedBytes"/> under that key.
    /// </summary>
    bool Verify(string keyId, ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature);
}
