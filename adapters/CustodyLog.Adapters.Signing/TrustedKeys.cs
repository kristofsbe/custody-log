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
