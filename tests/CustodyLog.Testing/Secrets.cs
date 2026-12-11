using System.Security.Cryptography;

namespace CustodyLog.Testing;

/// <summary>Random per-run credentials for test containers. Never printed or logged.</summary>
public static class Secrets
{
    /// <summary>
    /// A password that meets the database password policy (at least 8 characters from 3 of 4 classes):
    /// a fixed upper/lower/digit/symbol prefix and 32 random hex characters.
    /// </summary>
    public static string NewPassword() =>
        "Aa1!" + RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>A short random lowercase suffix for database and login names.</summary>
    public static string NewSuffix() => RandomNumberGenerator.GetHexString(12, lowercase: true);
}
