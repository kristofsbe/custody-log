using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Unicode;

namespace CustodyLog.Core;

/// <summary>
/// Strict UTF-8 conversion and the ledger's string order: ascending by UTF-8 bytes (docs/ledger-encoding.md
/// section 3). That is Unicode code point order, which differs from <see cref="string.CompareOrdinal(string, string)"/>
/// (UTF-16 code unit order) for characters above U+FFFF.
/// </summary>
public sealed class Utf8Ordinal : IComparer<string>
{
    private Utf8Ordinal() { }

    /// <summary>Compares strings by their UTF-8 bytes.</summary>
    public static Utf8Ordinal Comparer { get; } = new();

    /// <inheritdoc />
    /// <remarks>
    /// A lone surrogate compares as its own code unit value, which is where it would sort if it were encoded
    /// (between U+D7FF and U+E000), so the order stays total for strings the encoder will reject anyway.
    /// </remarks>
    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        int i = 0,
            j = 0;
        while (i < x.Length && j < y.Length)
        {
            var a = CodePointAt(x, ref i);
            var b = CodePointAt(y, ref j);
            if (a != b)
            {
                return a < b ? -1 : 1;
            }
        }

        return (x.Length - i).CompareTo(y.Length - j);
    }

    /// <summary>
    /// Encodes <paramref name="text"/> as UTF-8. Returns false when it contains a lone surrogate, which has no
    /// well-formed UTF-8 encoding.
    /// </summary>
    public static bool TryGetBytes(string text, [NotNullWhen(true)] out byte[]? bytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        bytes = null;
        var buffer = new byte[Encoding.UTF8.GetMaxByteCount(text.Length)];
        if (
            Utf8.FromUtf16(text, buffer, out _, out var written, replaceInvalidSequences: false)
            != System.Buffers.OperationStatus.Done
        )
        {
            return false;
        }

        bytes = buffer[..written];
        return true;
    }

    /// <summary>
    /// Decodes well-formed UTF-8 (RFC 3629: no overlong forms, no encoded surrogates, nothing above U+10FFFF).
    /// Returns false for anything else.
    /// </summary>
    public static bool TryGetString(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out string? text)
    {
        text = Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : null;
        return text is not null;
    }

    private static int CodePointAt(string s, ref int index)
    {
        var c = s[index];
        if (char.IsHighSurrogate(c) && index + 1 < s.Length && char.IsLowSurrogate(s[index + 1]))
        {
            var codePoint = char.ConvertToUtf32(c, s[index + 1]);
            index += 2;
            return codePoint;
        }

        index++;
        return c;
    }
}
