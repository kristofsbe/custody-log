using System.Text.RegularExpressions;

namespace CustodyLog.Adapters.Signing;

/// <summary>
/// Key ids used by the signers and the verifier: an opaque name (docs/ledger-encoding.md section 8), never a
/// URL. Restricted to a file-name-safe pattern so a local key pair can be named after its key id.
/// Key ids are compared ordinal and case-sensitive (core's verifier uses <see cref="StringComparer.Ordinal"/>).
/// </summary>
public static partial class KeyIds
{
    /// <summary>Default key id of the local development key.</summary>
    public const string LocalDefault = "local-dev-1";

    /// <summary>File name suffix of a private key written by <see cref="LocalKeyFiles"/>.</summary>
    public const string PrivateKeySuffix = ".key.pem";

    /// <summary>File name suffix of a public key written by <see cref="LocalKeyFiles"/>.</summary>
    public const string PublicKeySuffix = ".pub.pem";

    /// <summary>True for 1..128 characters of <c>A-Z a-z 0-9 . _ -</c>, starting with a letter or digit.</summary>
    public static bool IsValid(string? keyId) => keyId is not null && Pattern().IsMatch(keyId);

    /// <summary>Returns <paramref name="keyId"/> when <see cref="IsValid"/>, else throws.</summary>
    /// <exception cref="ArgumentException">The key id breaks the pattern.</exception>
    public static string Require(string? keyId, string parameterName) =>
        keyId is not null && IsValid(keyId)
            ? keyId
            : throw new ArgumentException(
                "A key id is 1..128 characters of A-Z a-z 0-9 . _ - and starts with a letter or digit.",
                parameterName
            );

    /// <summary>
    /// The key id implied by a key file name: the file name without <c>.key.pem</c>, <c>.pub.pem</c> or
    /// <c>.pem</c>. Null when the rest is not a valid key id.
    /// </summary>
    public static string? FromFileName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = Path.GetFileName(path);
        foreach (var suffix in (string[])[PrivateKeySuffix, PublicKeySuffix, ".pem"])
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                name = name[..^suffix.Length];
                break;
            }
        }

        return IsValid(name) ? name : null;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
