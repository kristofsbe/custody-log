using System.Security.Cryptography;

namespace CustodyLog.Adapters.Signing;

internal static class P256
{
    private const string Oid = "1.2.840.10045.3.1.7";

    public static bool Is(ECCurve curve) =>
        curve.IsNamed && string.Equals(curve.Oid.Value, Oid, StringComparison.Ordinal);
}
