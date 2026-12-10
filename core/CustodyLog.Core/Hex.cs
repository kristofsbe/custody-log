namespace CustodyLog.Core;

/// <summary>Lowercase hexadecimal text, the form used for hashes in the ledger and its reports.</summary>
public static class Hex
{
    /// <summary>Encodes bytes as lowercase hex, two characters per byte.</summary>
    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    /// <summary>Decodes lowercase hex. Returns false for odd length, uppercase or non-hex characters.</summary>
    public static bool TryDecode(string text, out byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        bytes = [];
        if (text.Length % 2 != 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        bytes = Convert.FromHexString(text);
        return true;
    }
}
