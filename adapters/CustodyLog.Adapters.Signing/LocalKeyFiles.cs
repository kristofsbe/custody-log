using System.Security.Cryptography;

namespace CustodyLog.Adapters.Signing;

/// <summary>The two files of a local development key pair.</summary>
public sealed record LocalKeyPairPaths(string KeyId, string PrivateKeyPath, string PublicKeyPath);

/// <summary>Writes a local P-256 key pair for development: <c>{keyId}.key.pem</c> and <c>{keyId}.pub.pem</c>.</summary>
public static class LocalKeyFiles
{
    /// <summary>
    /// Generates a key pair into <paramref name="directory"/> (created if missing). The private key file is
    /// PKCS#8 PEM, readable by the owner only on Unix; existing files are never overwritten.
    /// </summary>
    /// <exception cref="IOException">One of the files already exists.</exception>
    public static async Task<LocalKeyPairPaths> GenerateAsync(
        string directory,
        string keyId,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        KeyIds.Require(keyId, nameof(keyId));
        Directory.CreateDirectory(directory);
        var paths = new LocalKeyPairPaths(
            keyId,
            Path.Combine(directory, keyId + KeyIds.PrivateKeySuffix),
            Path.Combine(directory, keyId + KeyIds.PublicKeySuffix)
        );
        if (File.Exists(paths.PrivateKeyPath) || File.Exists(paths.PublicKeyPath))
        {
            throw new IOException($"A key pair named '{keyId}' already exists in {directory}.");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await WriteNewAsync(
            paths.PrivateKeyPath,
            key.ExportPkcs8PrivateKeyPem(),
            ownerOnly: true,
            cancellationToken
        );
        await WriteNewAsync(
            paths.PublicKeyPath,
            key.ExportSubjectPublicKeyInfoPem(),
            ownerOnly: false,
            cancellationToken
        );
        return paths;
    }

    private static async Task WriteNewAsync(
        string path,
        string text,
        bool ownerOnly,
        CancellationToken cancellationToken
    )
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (ownerOnly && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(path, options);
        await using (stream)
        {
            var writer = new StreamWriter(stream);
            await using (writer)
            {
                await writer.WriteAsync((text + "\n").AsMemory(), cancellationToken);
            }
        }
    }
}
