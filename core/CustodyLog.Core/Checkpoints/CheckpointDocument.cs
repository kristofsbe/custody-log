using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CustodyLog.Core.Ledger;

namespace CustodyLog.Core.Checkpoints;

/// <summary>A checkpoint as read from or written to storage: the signed fields and the 64-byte signature.</summary>
public sealed record SignedCheckpoint(CheckpointFields Fields, ReadOnlyMemory<byte> Signature);

/// <summary>
/// The checkpoint document and its blob name (docs/ledger-encoding.md section 8):
/// <c>checkpoints/{seq:D20}.json</c> holding
/// <c>{"formatVersion":1,"seq":…,"headHash":"…","keyId":"…","signedAt":"…","alg":"ES256","signature":"…"}</c>.
/// </summary>
public static class CheckpointDocument
{
    /// <summary>Length of an IEEE P1363 ES256 signature (<c>r || s</c>, 32 bytes each).</summary>
    public const int SignatureLength = 64;

    private const string Prefix = "checkpoints/";
    private const string Suffix = ".json";
    private const int SeqDigits = 20;

    /// <summary><c>checkpoints/{seq:D20}.json</c>.</summary>
    public static string BlobName(ulong seq) =>
        Prefix + seq.ToString("D20", CultureInfo.InvariantCulture) + Suffix;

    /// <summary>
    /// Reads the seq from a blob name of the exact form <c>checkpoints/{20 digits}.json</c>. Returns false
    /// for any other name, including a 20-digit number above the u64 range.
    /// </summary>
    public static bool TryParseBlobName(string? name, out ulong seq)
    {
        seq = 0;
        if (
            name is null
            || name.Length != Prefix.Length + SeqDigits + Suffix.Length
            || !name.StartsWith(Prefix, StringComparison.Ordinal)
            || !name.EndsWith(Suffix, StringComparison.Ordinal)
        )
        {
            return false;
        }

        var digits = name.AsSpan(Prefix.Length, SeqDigits);
        foreach (var c in digits)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    /// <summary>Writes the document: members in spec order, no whitespace.</summary>
    /// <exception cref="ArgumentException">The signature is not 64 bytes or the key id cannot be written.</exception>
    public static string Serialize(SignedCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.Signature.Length != SignatureLength)
        {
            throw new ArgumentException("An ES256 signature is 64 bytes.", nameof(checkpoint));
        }

        var fields = checkpoint.Fields;
        var json = new StringBuilder();
        json.Append(
            CultureInfo.InvariantCulture,
            $"{{\"formatVersion\":{CheckpointFields.FormatVersion},\"seq\":{fields.Seq},\"headHash\":\"{fields.HeadHash}\",\"keyId\":"
        );
        if (!CanonicalPayloadJson.TryWriteString(json, fields.KeyId))
        {
            throw new ArgumentException(
                "The key id contains a lone surrogate.",
                nameof(checkpoint)
            );
        }

        json.Append(
            CultureInfo.InvariantCulture,
            $",\"signedAt\":\"{fields.SignedAt}\",\"alg\":\"{CheckpointFields.Algorithm}\",\"signature\":\"{Base64Url.EncodeToString(checkpoint.Signature.Span)}\"}}"
        );
        return json.ToString();
    }

    /// <summary>
    /// Parses a document. Member order does not matter; unknown members are ignored. Fails, with a reason,
    /// when the text is not one JSON object with unique members, a member is missing or has the wrong type,
    /// <c>formatVersion</c> is not 1, <c>alg</c> is not <c>ES256</c>, <c>headHash</c> is not 64 lowercase hex,
    /// <c>signedAt</c> is not canonical timestamp text, the key id breaks its limits, or the signature is not
    /// unpadded base64url of 64 bytes. Signature validity is checked by <see cref="CheckpointValidator"/>.
    /// </summary>
    public static bool TryParse(
        string json,
        [NotNullWhen(true)] out SignedCheckpoint? checkpoint,
        [NotNullWhen(false)] out string? reason
    )
    {
        ArgumentNullException.ThrowIfNull(json);
        checkpoint = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions { AllowDuplicateProperties = false }
            );
        }
        catch (JsonException ex)
        {
            reason = "not valid JSON: " + ex.Message;
            return false;
        }
        catch (ArgumentException ex)
        {
            // The text is not well-formed UTF-16 (a lone surrogate), so it is not JSON text either.
            reason = "not valid JSON: " + ex.Message;
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                reason = "not a JSON object";
                return false;
            }

            if (
                !root.TryGetProperty("formatVersion", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionNumber)
                || versionNumber != CheckpointFields.FormatVersion
            )
            {
                reason = "formatVersion is missing or not 1";
                return false;
            }

            if (
                !root.TryGetProperty("seq", out var seqElement)
                || seqElement.ValueKind != JsonValueKind.Number
                || !seqElement.TryGetUInt64(out var seq)
            )
            {
                reason = "seq is missing or not an unsigned integer";
                return false;
            }

            if (
                !TryGetString(root, "headHash", out var headHashText)
                || !Hash32.TryParse(headHashText, out var headHash)
            )
            {
                reason = "headHash is missing or not 64 lowercase hex characters";
                return false;
            }

            if (!TryGetString(root, "keyId", out var keyId))
            {
                reason = "keyId is missing or not a string";
                return false;
            }

            if (
                !TryGetString(root, "signedAt", out var signedAtText)
                || !Timestamp.TryParse(signedAtText, out var signedAt)
            )
            {
                reason = "signedAt is missing or not canonical timestamp text";
                return false;
            }

            if (
                !TryGetString(root, "alg", out var alg)
                || !string.Equals(alg, CheckpointFields.Algorithm, StringComparison.Ordinal)
            )
            {
                reason = "alg is missing or not ES256";
                return false;
            }

            if (
                !TryGetString(root, "signature", out var signatureText)
                || !TryDecodeSignature(signatureText, out var signature)
            )
            {
                reason = "signature is missing or not unpadded base64url of 64 bytes";
                return false;
            }

            var fields = new CheckpointFields(seq, headHash, keyId, signedAt);
            if (fields.SignedBytes() is CodecFailed<byte[]> failed)
            {
                reason = "signed bytes cannot be built: " + failed.Error;
                return false;
            }

            checkpoint = new SignedCheckpoint(fields, signature);
            reason = null;
            return true;
        }
    }

    private static bool TryGetString(
        JsonElement root,
        string name,
        [NotNullWhen(true)] out string? value
    )
    {
        value = null;
        if (
            !root.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.String
        )
        {
            return false;
        }

        try
        {
            value = element.GetString();
        }
        catch (InvalidOperationException)
        {
            // An escaped lone surrogate (for example "\ud800") has no string value: not a valid member.
            return false;
        }

        return value is not null;
    }

    private static bool TryDecodeSignature(string text, out byte[] signature)
    {
        signature = [];
        if (text.Length != Base64Url.GetEncodedLength(SignatureLength))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (
                c
                is not (
                    (>= 'A' and <= 'Z')
                    or (>= 'a' and <= 'z')
                    or (>= '0' and <= '9')
                    or '-'
                    or '_'
                )
            )
            {
                return false;
            }
        }

        var bytes = new byte[SignatureLength];
        if (
            Base64Url.DecodeFromChars(text, bytes, out _, out var written)
                != System.Buffers.OperationStatus.Done
            || written != SignatureLength
            || !string.Equals(Base64Url.EncodeToString(bytes), text, StringComparison.Ordinal)
        )
        {
            return false;
        }

        signature = bytes;
        return true;
    }
}
