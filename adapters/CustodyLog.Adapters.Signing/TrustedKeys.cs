using System.Security.Cryptography;
using CustodyLog.Core.Checkpoints;

namespace CustodyLog.Adapters.Signing;

/// <summary>A trusted public key for the verifier: key id and PEM <c>PUBLIC KEY</c> text.</summary>
public sealed record TrustedKey(string KeyId, string PublicKeyPem);

/// <summary>Builds core's <see cref="Es256SignatureVerifier"/> from PEM public keys.</summary>
public static class TrustedKeys
{
    private const string PublicKeyLabel = "PUBLIC KEY";

    /// <summary>
    /// A verifier that trusts each key. Only PEM <c>PUBLIC KEY</c> blocks are accepted (a private key file
    /// is rejected, so a verifier never needs signing material).
    /// </summary>
    /// <exception cref="ArgumentException">A key id is invalid or repeated, or a text is not one P-256 public key.</exception>
    public static Es256SignatureVerifier CreateVerifier(IEnumerable<TrustedKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var spkis = new List<KeyValuePair<string, ReadOnlyMemory<byte>>>();
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key, nameof(keys));
            KeyIds.Require(key.KeyId, nameof(keys));
            spkis.Add(new(key.KeyId, SubjectPublicKeyInfo(key.KeyId, key.PublicKeyPem)));
        }

        return Es256SignatureVerifier.FromSubjectPublicKeyInfo(spkis);
    }

    /// <summary>
    /// The trusted keys of the checkpoint job: <paramref name="configured"/> plus, for a
    /// <see cref="LocalEcdsaSigner"/>, the signer's own public key (derived, so it needs no configuration).
    /// A managed signer has no local public key, so its key must be in <paramref name="configured"/>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// No key is trusted, a configured key with the local signer's key id is a different key, or a key is
    /// invalid (see <see cref="CreateVerifier"/>).
    /// </exception>
    public static Es256SignatureVerifier ForCheckpointJob(
        IChainSigner signer,
        IEnumerable<TrustedKey> configured
    )
    {
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(configured);
        var keys = configured.ToList();
        if (signer is LocalEcdsaSigner local)
        {
            var same = keys.FirstOrDefault(k => k?.KeyId == local.KeyId);
            if (same is null)
            {
                keys.Add(new TrustedKey(local.KeyId, local.PublicKeyPem));
            }
            else if (
                !SubjectPublicKeyInfo(same.KeyId, same.PublicKeyPem)
                    .AsSpan()
                    .SequenceEqual(SubjectPublicKeyInfo(local.KeyId, local.PublicKeyPem))
            )
            {
                throw new ArgumentException(
                    $"Trusted key '{same.KeyId}' is not the public key of the signing key with that id.",
                    nameof(configured)
                );
            }
        }

        if (keys.Count == 0)
        {
            throw new ArgumentException(
                $"No trusted public key for signing key '{signer.KeyId}': configure its public key (and any earlier keys).",
                nameof(configured)
            );
        }

        return CreateVerifier(keys);
    }

    /// <summary>The DER SubjectPublicKeyInfo inside one PEM <c>PUBLIC KEY</c> block.</summary>
    /// <exception cref="ArgumentException">The text is not exactly one <c>PUBLIC KEY</c> block.</exception>
    public static byte[] SubjectPublicKeyInfo(string keyId, string pem)
    {
        ArgumentNullException.ThrowIfNull(pem);
        if (!PemEncoding.TryFind(pem, out var fields))
        {
            throw new ArgumentException($"Key '{keyId}' is not PEM text.", nameof(pem));
        }

        if (!pem.AsSpan()[fields.Label].SequenceEqual(PublicKeyLabel))
        {
            throw new ArgumentException(
                $"Key '{keyId}' is not a PEM PUBLIC KEY block (a verifier needs the public key only).",
                nameof(pem)
            );
        }

        if (PemEncoding.TryFind(pem.AsSpan()[fields.Location.End..], out _))
        {
            throw new ArgumentException(
                $"Key '{keyId}' holds more than one PEM block.",
                nameof(pem)
            );
        }

        return Convert.FromBase64String(pem[fields.Base64Data]);
    }
}
