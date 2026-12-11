using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace CustodyLog.Core.Ledger;

/// <summary>
/// The stored text form of a payload (docs/ledger-encoding.md section 6): one JSON object, string values,
/// members in ascending UTF-8 byte order of their keys, no whitespace, and only <c>"</c>, <c>\</c> and
/// U+0000..U+001F escaped (control characters as <c>\u00xx</c> with lowercase hex). No built-in serializer
/// produces this form, so both directions are written by hand.
/// </summary>
public static class CanonicalPayloadJson
{
    /// <summary>Writes the canonical form. Returns false when a key or value contains a lone surrogate.</summary>
    public static bool TryWrite(Payload payload, [NotNullWhen(true)] out string? json)
    {
        ArgumentNullException.ThrowIfNull(payload);
        json = null;
        var text = new StringBuilder("{");
        var first = true;
        foreach (var (key, value) in payload.Pairs)
        {
            if (!first)
            {
                text.Append(',');
            }

            first = false;
            if (!TryWriteString(text, key))
            {
                return false;
            }

            text.Append(':');
            if (!TryWriteString(text, value))
            {
                return false;
            }
        }

        json = text.Append('}').ToString();
        return true;
    }

    /// <summary>Writes the canonical form.</summary>
    /// <exception cref="ArgumentException">A key or value contains a lone surrogate.</exception>
    public static string Write(Payload payload) =>
        TryWrite(payload, out var json)
            ? json
            : throw new ArgumentException(
                "A payload string contains a lone surrogate.",
                nameof(payload)
            );

    /// <summary>
    /// True when <paramref name="text"/> is the canonical form of some payload: it parses as a JSON object
    /// with unique keys and string values, and writing that object back gives exactly <paramref name="text"/>.
    /// </summary>
    public static bool TryParseCanonical(string text, [NotNullWhen(true)] out Payload? payload)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (
            TryParse(text, out var parsed)
            && TryWrite(parsed, out var written)
            && string.Equals(written, text, StringComparison.Ordinal)
        )
        {
            payload = parsed;
            return true;
        }

        payload = null;
        return false;
    }

    /// <summary>
    /// Strict RFC 8259 parse of a JSON object whose member values are all strings, with unique keys. Accepts
    /// any valid spelling (whitespace, any member order, any escapes); use <see cref="TryParseCanonical"/> to
    /// accept only the canonical one. Returns false for anything else, including non-string values,
    /// duplicate keys and trailing content.
    /// </summary>
    public static bool TryParse(string text, [NotNullWhen(true)] out Payload? payload)
    {
        ArgumentNullException.ThrowIfNull(text);
        payload = null;
        var position = 0;
        var pairs = new List<KeyValuePair<string, string>>();

        SkipWhitespace(text, ref position);
        if (!TryConsume(text, ref position, '{'))
        {
            return false;
        }

        SkipWhitespace(text, ref position);
        if (!TryConsume(text, ref position, '}'))
        {
            while (true)
            {
                SkipWhitespace(text, ref position);
                if (!TryReadString(text, ref position, out var key))
                {
                    return false;
                }

                SkipWhitespace(text, ref position);
                if (!TryConsume(text, ref position, ':'))
                {
                    return false;
                }

                SkipWhitespace(text, ref position);
                if (!TryReadString(text, ref position, out var value))
                {
                    return false;
                }

                pairs.Add(new KeyValuePair<string, string>(key, value));
                SkipWhitespace(text, ref position);
                if (TryConsume(text, ref position, '}'))
                {
                    break;
                }

                if (!TryConsume(text, ref position, ','))
                {
                    return false;
                }
            }
        }

        SkipWhitespace(text, ref position);
        return position == text.Length && Payload.TryCreate(pairs, out payload);
    }

    /// <summary>Writes a JSON string with the canonical escaping. False for a lone surrogate.</summary>
    internal static bool TryWriteString(StringBuilder output, string value)
    {
        output.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsSurrogate(c))
            {
                if (
                    !char.IsHighSurrogate(c)
                    || i + 1 >= value.Length
                    || !char.IsLowSurrogate(value[i + 1])
                )
                {
                    return false;
                }

                output.Append(c).Append(value[++i]);
            }
            else if (c == '"')
            {
                output.Append("\\\"");
            }
            else if (c == '\\')
            {
                output.Append("\\\\");
            }
            else if (c <= '\u001f')
            {
                output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                output.Append(c);
            }
        }

        output.Append('"');
        return true;
    }

    private static void SkipWhitespace(string text, ref int position)
    {
        while (position < text.Length && text[position] is ' ' or '\t' or '\n' or '\r')
        {
            position++;
        }
    }

    private static bool TryConsume(string text, ref int position, char expected)
    {
        if (position < text.Length && text[position] == expected)
        {
            position++;
            return true;
        }

        return false;
    }

    private static bool TryReadString(
        string text,
        ref int position,
        [NotNullWhen(true)] out string? value
    )
    {
        value = null;
        if (!TryConsume(text, ref position, '"'))
        {
            return false;
        }

        var output = new StringBuilder();
        while (position < text.Length)
        {
            var c = text[position++];
            if (c == '"')
            {
                value = output.ToString();
                return true;
            }

            if (c < ' ')
            {
                return false;
            }

            if (c != '\\')
            {
                output.Append(c);
                continue;
            }

            if (position >= text.Length)
            {
                return false;
            }

            var escape = text[position++];
            switch (escape)
            {
                case '"':
                case '\\':
                case '/':
                    output.Append(escape);
                    break;
                case 'b':
                    output.Append('\b');
                    break;
                case 'f':
                    output.Append('\f');
                    break;
                case 'n':
                    output.Append('\n');
                    break;
                case 'r':
                    output.Append('\r');
                    break;
                case 't':
                    output.Append('\t');
                    break;
                case 'u':
                    if (
                        position + 4 > text.Length
                        || !int.TryParse(
                            text.AsSpan(position, 4),
                            NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture,
                            out var code
                        )
                    )
                    {
                        return false;
                    }

                    output.Append((char)code);
                    position += 4;
                    break;
                default:
                    return false;
            }
        }

        return false;
    }
}
