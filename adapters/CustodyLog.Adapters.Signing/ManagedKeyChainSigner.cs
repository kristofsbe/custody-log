using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using CustodyLog.Core.Checkpoints;

namespace CustodyLog.Adapters.Signing;

/// <summary>
/// ES256 signer over a non-exportable P-256 key in a managed key store, through the store's cryptography
/// client. The private key never leaves the store; the process only needs the "sign" permission on it.
/// </summary>
/// <remarks>
/// <c>SignDataAsync</c> hashes the signed bytes locally with SHA-256 and sends only the digest, as
/// docs/ledger-encoding.md section 8 requires for signers that take a digest. The store returns the
/// signature as <c>r || s</c> (IEEE P1363).
/// </remarks>
public sealed class ManagedKeyChainSigner : IChainSigner
{
    private readonly CryptographyClient _client;

    /// <param name="client">Client bound to one key (version) in the store.</param>
    /// <param name="keyId">
    /// The opaque key id written into checkpoints: a name, not the key URL (docs/ledger-encoding.md
    /// section 8). Verifiers map it to the key's public PEM.
    /// </param>
    public ManagedKeyChainSigner(CryptographyClient client, string keyId)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        KeyId = KeyIds.Require(keyId, nameof(keyId));
    }

    /// <inheritdoc />
    public string KeyId { get; }

    /// <summary>
    /// A signer for the key at <paramref name="keyUri"/>. With <paramref name="managedIdentityClientId"/> the
    /// process signs in with that user-assigned managed identity; otherwise with the default credential chain
    /// (managed identity in the cloud, a developer sign-in locally).
    /// </summary>
    public static ManagedKeyChainSigner Create(
        Uri keyUri,
        string keyId,
        string? managedIdentityClientId = null
    )
    {
        ArgumentNullException.ThrowIfNull(keyUri);
        return new ManagedKeyChainSigner(
            new CryptographyClient(keyUri, AzureCredentials.Create(managedIdentityClientId)),
            keyId
        );
    }

    /// <summary>
    /// The key URI <c>{vault}/keys/{name}</c>, or <c>{vault}/keys/{name}/{version}</c> with a version. Without a
    /// version the store signs with the current version of the key.
    /// </summary>
    /// <exception cref="ArgumentException">The vault URI is not an absolute https URI, or the name or version is not a key vault name.</exception>
    public static Uri KeyUri(Uri vaultUri, string keyName, string? keyVersion = null)
    {
        ArgumentNullException.ThrowIfNull(vaultUri);
        if (!vaultUri.IsAbsoluteUri || vaultUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException(
                "The vault URI must be an absolute https URI.",
                nameof(vaultUri)
            );
        }

        RequireVaultName(keyName, nameof(keyName));
        var path = "keys/" + keyName;
        if (!string.IsNullOrEmpty(keyVersion))
        {
            RequireVaultName(keyVersion, nameof(keyVersion));
            path += "/" + keyVersion;
        }

        return new Uri(new Uri(vaultUri.GetLeftPart(UriPartial.Authority) + "/"), path);
    }

    // Key vault object names: 1-127 letters, digits and dashes.
    private static void RequireVaultName(string? value, string parameterName)
    {
        if (
            string.IsNullOrEmpty(value)
            || value.Length > 127
            || !value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
        )
        {
            throw new ArgumentException(
                "Not a key vault name (1-127 letters, digits, dashes).",
                parameterName
            );
        }
    }

    /// <summary>The PEM <c>PUBLIC KEY</c> of a P-256 key read from the store, for the verifier's configuration.</summary>
    /// <exception cref="ArgumentException">The key is not a P-256 key.</exception>
    public static string PublicKeyPem(JsonWebKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.KeyType != KeyType.Ec && key.KeyType != KeyType.EcHsm)
        {
            throw new ArgumentException("The key is not an EC key.", nameof(key));
        }

        using var ecdsa = key.ToECDsa(includePrivateParameters: false);
        if (!P256.Is(ecdsa.ExportParameters(false).Curve))
        {
            throw new ArgumentException("The key is not a P-256 key.", nameof(key));
        }

        return ecdsa.ExportSubjectPublicKeyInfoPem();
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The store answered with another algorithm or a signature that is not 64 bytes.</exception>
    public async Task<byte[]> SignAsync(
        ReadOnlyMemory<byte> signedBytes,
        CancellationToken cancellationToken
    )
    {
        var signed = await _client.SignDataAsync(
            SignatureAlgorithm.ES256,
            signedBytes.ToArray(),
            cancellationToken
        );
        if (
            signed.Algorithm != SignatureAlgorithm.ES256
            || signed.Signature is not { Length: CheckpointDocument.SignatureLength }
        )
        {
            throw new InvalidOperationException(
                "The key store did not return a 64-byte ES256 signature."
            );
        }

        return signed.Signature;
    }

    public override string ToString() => $"ManagedKeyChainSigner({KeyId})";
}
