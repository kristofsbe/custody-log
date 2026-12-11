using System.Security.Cryptography;

namespace CustodyLog.Core.Checkpoints;

/// <summary>
/// <see cref="ICheckpointSignatureVerifier"/> over trusted P-256 public keys, using only the base class
/// library. Unknown key ids never verify.
/// </summary>
public sealed class Es256SignatureVerifier : ICheckpointSignatureVerifier, IDisposable
{
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private readonly Dictionary<string, ECDsa> _keys;

    private Es256SignatureVerifier(Dictionary<string, ECDsa> keys) => _keys = keys;

    /// <summary>Number of trusted keys. The verifier CLI cannot run with none.</summary>
    public int TrustedKeyCount => _keys.Count;

    /// <summary>
    /// Trusts each key id with a P-256 public key given as DER SubjectPublicKeyInfo.
    /// </summary>
    /// <exception cref="ArgumentException">A key id is empty or repeated, or a key is not a P-256 public key.</exception>
    public static Es256SignatureVerifier FromSubjectPublicKeyInfo(
        IEnumerable<KeyValuePair<string, ReadOnlyMemory<byte>>> trustedKeys
    )
    {
        ArgumentNullException.ThrowIfNull(trustedKeys);
        var keys = new Dictionary<string, ECDsa>(StringComparer.Ordinal);
        try
        {
            foreach (var (keyId, spki) in trustedKeys)
            {
                ArgumentException.ThrowIfNullOrEmpty(keyId, nameof(trustedKeys));
                if (keys.ContainsKey(keyId))
                {
                    throw new ArgumentException(
                        $"Key id '{keyId}' is repeated.",
                        nameof(trustedKeys)
                    );
                }

                var key = ECDsa.Create();
                keys.Add(keyId, key);
                key.ImportSubjectPublicKeyInfo(spki.Span, out var read);
                if (
                    read != spki.Length
                    || !string.Equals(
                        key.ExportParameters(false).Curve.Oid.Value,
                        P256Oid,
                        StringComparison.Ordinal
                    )
                )
                {
                    throw new ArgumentException(
                        $"Key '{keyId}' is not a P-256 public key.",
                        nameof(trustedKeys)
                    );
                }
            }
        }
        catch
        {
            foreach (var key in keys.Values)
            {
                key.Dispose();
            }

            throw;
        }

        return new Es256SignatureVerifier(keys);
    }

    /// <inheritdoc />
    public bool Verify(string keyId, ReadOnlySpan<byte> signedBytes, ReadOnlySpan<byte> signature)
    {
        ArgumentNullException.ThrowIfNull(keyId);
        return signature.Length == CheckpointDocument.SignatureLength
            && _keys.TryGetValue(keyId, out var key)
            && key.VerifyData(
                signedBytes,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation
            );
    }

    public void Dispose()
    {
        foreach (var key in _keys.Values)
        {
            key.Dispose();
        }

        _keys.Clear();
    }
}
