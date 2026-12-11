using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;

namespace CustodyLog.Core.Ledger;

/// <summary>
/// Entry encoding v1 (docs/ledger-encoding.md sections 3 and 5): magic <c>CLE1</c>, format version, seq,
/// prevHash, kind, itemId, actor, occurredAt, payload pairs. Strings are a u32 big-endian byte length
/// followed by UTF-8. The encoder and decoder run their checks in the spec order, so one fault gives the
/// same error code on both sides.
/// </summary>
public static class EntryCodec
{
    /// <summary>The only format version this codec reads and writes.</summary>
    public const byte FormatVersion = 1;

    /// <summary>Byte limits of section 2.</summary>
    public const int MaxKindBytes = 64;

    /// <inheritdoc cref="MaxKindBytes"/>
    public const int MaxItemIdBytes = 36;

    /// <inheritdoc cref="MaxKindBytes"/>
    public const int MaxActorBytes = 128;

    /// <inheritdoc cref="MaxKindBytes"/>
    public const int MaxKeyBytes = 64;

    /// <inheritdoc cref="MaxKindBytes"/>
    public const int MaxValueBytes = 1024;

    /// <summary>Maximum number of payload pairs.</summary>
    public const int MaxPairs = 64;

    /// <summary>ASCII <c>CLE1</c>.</summary>
    public static ReadOnlySpan<byte> Magic => "CLE1"u8;

    /// <summary>Encodes a valid entry. Cannot fail: a <see cref="LedgerEntry"/> is valid by construction.</summary>
    public static byte[] Encode(LedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Encode(entry.ToFields()).Value;
    }

    /// <summary>
    /// Encodes unchecked fields, rejecting any violation with the error code of the first failing check.
    /// Never truncates, normalizes or repairs input.
    /// </summary>
    public static CodecResult<byte[]> Encode(EntryFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(fields.Payload);
        if (fields.FormatVersion != FormatVersion)
        {
            return Fail(CodecErrorCode.UnknownVersion, Invariant($"{fields.FormatVersion}"));
        }

        if (fields.Seq == 0)
        {
            return Fail(CodecErrorCode.BadSeq, "0");
        }

        var output = new ArrayBufferWriter<byte>(256);
        output.Write(Magic);
        WriteByte(output, FormatVersion);
        WriteUInt64(output, fields.Seq);
        fields.PrevHash.CopyTo(output.GetSpan(Hash32.Length));
        output.Advance(Hash32.Length);

        if (TryWriteString(output, fields.Kind, MaxKindBytes, allowEmpty: false) is { } kindError)
        {
            return new CodecFailed<byte[]>(kindError);
        }

        if (!EntryKinds.TryParse(fields.Kind, out var kind))
        {
            return Fail(CodecErrorCode.UnknownKind, fields.Kind);
        }

        if (
            TryWriteString(output, fields.ItemId, MaxItemIdBytes, allowEmpty: false) is
            { } itemIdError
        )
        {
            return new CodecFailed<byte[]>(itemIdError);
        }

        if (!IsLowercaseUuid(fields.ItemId))
        {
            return Fail(CodecErrorCode.BadItemId, fields.ItemId);
        }

        if (
            TryWriteString(output, fields.Actor, MaxActorBytes, allowEmpty: false) is { } actorError
        )
        {
            return new CodecFailed<byte[]>(actorError);
        }

        if (!Timestamp.IsInRange(fields.OccurredAtMicros))
        {
            return Fail(CodecErrorCode.BadTimestamp, Invariant($"{fields.OccurredAtMicros}"));
        }

        WriteInt64(output, fields.OccurredAtMicros);

        var pairs = fields.Payload.Pairs;
        if (pairs.Count > MaxPairs)
        {
            return Fail(CodecErrorCode.TooManyPairs, Invariant($"{pairs.Count}"));
        }

        WriteUInt32(output, (uint)pairs.Count);
        foreach (var (key, value) in pairs)
        {
            if (TryWriteString(output, key, MaxKeyBytes, allowEmpty: false) is { } keyError)
            {
                return new CodecFailed<byte[]>(keyError);
            }

            if (TryWriteString(output, value, MaxValueBytes, allowEmpty: true) is { } valueError)
            {
                return new CodecFailed<byte[]>(valueError);
            }
        }

        if (!HasExactKeys(fields.Payload, kind))
        {
            return Fail(CodecErrorCode.PayloadSchema, $"{fields.Kind}: {fields.Payload}");
        }

        return new CodecOk<byte[]>(output.WrittenSpan.ToArray());
    }

    /// <summary>
    /// Decodes one entry. Checks run in byte order and the first failing check names the error; a length
    /// prefix is compared with its limit before the bytes are read.
    /// </summary>
    public static CodecResult<LedgerEntry> Decode(ReadOnlySpan<byte> bytes)
    {
        var reader = new Reader(bytes);
        CodecError? error;

        if (!reader.TryTake(Magic.Length, out var magic, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        if (!magic.SequenceEqual(Magic))
        {
            return Failed(CodecErrorCode.BadMagic, Hex.Encode(magic));
        }

        if (!reader.TryTake(1, out var version, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        if (version[0] != FormatVersion)
        {
            return Failed(
                CodecErrorCode.UnknownVersion,
                version[0].ToString(CultureInfo.InvariantCulture)
            );
        }

        if (!reader.TryTake(8, out var seqBytes, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        var seq = BinaryPrimitives.ReadUInt64BigEndian(seqBytes);
        if (seq == 0)
        {
            return Failed(CodecErrorCode.BadSeq, "0");
        }

        if (!reader.TryTake(Hash32.Length, out var prevBytes, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        var prevHash = Hash32.FromBytes(prevBytes);

        if (!reader.TryText(MaxKindBytes, allowEmpty: false, out var kindText, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        if (!EntryKinds.TryParse(kindText, out var kind))
        {
            return Failed(CodecErrorCode.UnknownKind, kindText);
        }

        if (!reader.TryText(MaxItemIdBytes, allowEmpty: false, out var itemIdText, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        if (!IsLowercaseUuid(itemIdText))
        {
            return Failed(CodecErrorCode.BadItemId, itemIdText);
        }

        if (!reader.TryText(MaxActorBytes, allowEmpty: false, out var actor, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        if (!reader.TryTake(8, out var timeBytes, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        var micros = BinaryPrimitives.ReadInt64BigEndian(timeBytes);
        if (!Timestamp.TryFromMicros(micros, out var occurredAt))
        {
            return Failed(
                CodecErrorCode.BadTimestamp,
                micros.ToString(CultureInfo.InvariantCulture)
            );
        }

        if (!reader.TryTake(4, out var countBytes, out error))
        {
            return new CodecFailed<LedgerEntry>(error);
        }

        var count = BinaryPrimitives.ReadUInt32BigEndian(countBytes);
        if (count > MaxPairs)
        {
            return Failed(
                CodecErrorCode.TooManyPairs,
                count.ToString(CultureInfo.InvariantCulture)
            );
        }

        var pairs = new KeyValuePair<string, string>[count];
        for (var i = 0; i < pairs.Length; i++)
        {
            if (!reader.TryText(MaxKeyBytes, allowEmpty: false, out var key, out error))
            {
                return new CodecFailed<LedgerEntry>(error);
            }

            if (i > 0)
            {
                var order = Utf8Ordinal.Comparer.Compare(key, pairs[i - 1].Key);
                if (order == 0)
                {
                    return Failed(CodecErrorCode.DuplicateKey, key);
                }

                if (order < 0)
                {
                    return Failed(CodecErrorCode.UnsortedKeys, key);
                }
            }

            if (!reader.TryText(MaxValueBytes, allowEmpty: true, out var value, out error))
            {
                return new CodecFailed<LedgerEntry>(error);
            }

            pairs[i] = new KeyValuePair<string, string>(key, value);
        }

        var payload = Payload.FromSortedUnique(pairs);
        if (!HasExactKeys(payload, kind))
        {
            return Failed(CodecErrorCode.PayloadSchema, $"{kindText}: {payload}");
        }

        if (reader.Remaining > 0)
        {
            return Failed(
                CodecErrorCode.TrailingBytes,
                reader.Remaining.ToString(CultureInfo.InvariantCulture)
            );
        }

        return new CodecOk<LedgerEntry>(
            LedgerEntry.FromChecked(
                seq,
                kind,
                Guid.ParseExact(itemIdText, "D"),
                actor,
                occurredAt,
                payload,
                prevHash,
                Hash32.Sha256(bytes)
            )
        );
    }

    /// <summary>True for <c>^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$</c>.</summary>
    public static bool IsLowercaseUuid(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length != 36)
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var ok = i is 8 or 13 or 18 or 23
                ? c == '-'
                : c is (>= '0' and <= '9') or (>= 'a' and <= 'f');
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasExactKeys(Payload payload, EntryKind kind)
    {
        var expected = kind.PayloadKeys();
        if (payload.Count != expected.Count)
        {
            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(payload.Pairs[i].Key, expected[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Writes a <c>str</c>. Check order as in the reference encoder: UTF-8, length, emptiness.</summary>
    private static CodecError? TryWriteString(
        ArrayBufferWriter<byte> output,
        string text,
        int maxBytes,
        bool allowEmpty
    )
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!Utf8Ordinal.TryGetBytes(text, out var bytes))
        {
            return new CodecError(CodecErrorCode.InvalidUtf8, "lone surrogate");
        }

        if (bytes.Length > maxBytes)
        {
            return new CodecError(
                CodecErrorCode.TooLong,
                Invariant($"{bytes.Length} > {maxBytes}")
            );
        }

        if (bytes.Length == 0 && !allowEmpty)
        {
            return new CodecError(CodecErrorCode.EmptyField, "");
        }

        WriteUInt32(output, (uint)bytes.Length);
        output.Write(bytes);
        return null;
    }

    private static void WriteByte(ArrayBufferWriter<byte> output, byte value)
    {
        output.GetSpan(1)[0] = value;
        output.Advance(1);
    }

    private static void WriteUInt32(ArrayBufferWriter<byte> output, uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(output.GetSpan(4), value);
        output.Advance(4);
    }

    private static void WriteUInt64(ArrayBufferWriter<byte> output, ulong value)
    {
        BinaryPrimitives.WriteUInt64BigEndian(output.GetSpan(8), value);
        output.Advance(8);
    }

    private static void WriteInt64(ArrayBufferWriter<byte> output, long value)
    {
        BinaryPrimitives.WriteInt64BigEndian(output.GetSpan(8), value);
        output.Advance(8);
    }

    private static CodecFailed<byte[]> Fail(CodecErrorCode code, string detail) =>
        new(new CodecError(code, detail));

    private static CodecFailed<LedgerEntry> Failed(CodecErrorCode code, string detail) =>
        new(new CodecError(code, detail));

    private static string Invariant(FormattableString text) =>
        text.ToString(CultureInfo.InvariantCulture);

    /// <summary>Forward-only reader; any read past the end is <c>truncated</c>.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly int Remaining => _data.Length - _position;

        public bool TryTake(
            int count,
            out ReadOnlySpan<byte> chunk,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out CodecError? error
        )
        {
            if (count > Remaining)
            {
                chunk = default;
                error = new CodecError(
                    CodecErrorCode.Truncated,
                    Invariant($"need {count} bytes at offset {_position}")
                );
                return false;
            }

            chunk = _data.Slice(_position, count);
            _position += count;
            error = null;
            return true;
        }

        public bool TryText(
            int maxBytes,
            bool allowEmpty,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? text,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out CodecError? error
        )
        {
            text = null;
            if (!TryTake(4, out var lengthBytes, out error))
            {
                return false;
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(lengthBytes);
            if (length > maxBytes)
            {
                error = new CodecError(CodecErrorCode.TooLong, Invariant($"{length} > {maxBytes}"));
                return false;
            }

            if (!TryTake((int)length, out var raw, out error))
            {
                return false;
            }

            if (!Utf8Ordinal.TryGetString(raw, out text))
            {
                error = new CodecError(CodecErrorCode.InvalidUtf8, Hex.Encode(raw));
                return false;
            }

            if (text.Length == 0 && !allowEmpty)
            {
                error = new CodecError(CodecErrorCode.EmptyField, "");
                text = null;
                return false;
            }

            return true;
        }
    }
}
