using System.Security.Cryptography;
using CustodyLog.Core.Checkpoints;

namespace CustodyLog.Adapters.Signing;

/// <summary>
/// ES256 signer over a local P-256 private key (development and tests). The private key never leaves the
/// process and is never logged; <see cref="PublicKeyPem"/> is what verifiers trust.
/// </summary>
public sealed class LocalEcdsaSigner : IChainSigner, IDisposable
{
    private readonly ECDsa _key;

    private LocalEcdsaSigner(ECDsa key, string keyId)
    {
        _key = key;
        KeyId = keyId;
        PublicKeyPem = key.ExportSubjectPublicKeyInfoPem();
    }

    /// <inheritdoc />
    public string KeyId { get; }

    /// <summary>The public key as a PEM <c>PUBLIC KEY</c> (SubjectPublicKeyInfo) block.</summary>
    public string PublicKeyPem { get; }

    /// <summary>A signer over a new random key (tests).</summary>
    public static LocalEcdsaSigner Generate(string keyId) =>
        new(ECDsa.Create(ECCurve.NamedCurves.nistP256), KeyIds.Require(keyId, nameof(keyId)));

    /// <summary>A signer over a P-256 private key in PEM (PKCS#8 <c>PRIVATE KEY</c> or SEC1 <c>EC PRIVATE KEY</c>).</summary>
    /// <exception cref="ArgumentException">The text holds no P-256 private key, or the key id is invalid.</exception>
    public static LocalEcdsaSigner FromPem(string privateKeyPem, string keyId)
    {
        ArgumentNullException.ThrowIfNull(privateKeyPem);
        KeyIds.Require(keyId, nameof(keyId));
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(privateKeyPem);
            var parameters = key.ExportParameters(includePrivateParameters: true);
            if (!P256.Is(parameters.Curve))
            {
                throw new ArgumentException("The key is not a P-256 key.", nameof(privateKeyPem));
            }
        }
        catch (CryptographicException ex)
        {
            key.Dispose();
            throw new ArgumentException(
                "The text does not hold a P-256 private key.",
                nameof(privateKeyPem),
                ex
            );
        }
        catch
        {
            key.Dispose();
            throw;
        }

        return new LocalEcdsaSigner(key, keyId);
    }

    /// <summary>A signer over the private key in a PEM file.</summary>
    /// <exception cref="ArgumentException">The file holds no P-256 private key, or the key id is invalid.</exception>
    public static async Task<LocalEcdsaSigner> FromPemFileAsync(
        string path,
        string keyId,
        CancellationToken cancellationToken
    ) => FromPem(await File.ReadAllTextAsync(path, cancellationToken), keyId);

    /// <inheritdoc />
    public Task<byte[]> SignAsync(
        ReadOnlyMemory<byte> signedBytes,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult(
            _key.SignData(
                signedBytes.Span,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation
            )
        );

    /// <summary>Never shows key material.</summary>
    public override string ToString() => $"LocalEcdsaSigner({KeyId})";

    public void Dispose() => _key.Dispose();
}
