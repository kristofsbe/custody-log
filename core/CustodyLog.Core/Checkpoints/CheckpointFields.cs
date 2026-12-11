using System.Buffers.Binary;
using System.Globalization;
using CustodyLog.Core.Ledger;

namespace CustodyLog.Core.Checkpoints;

/// <summary>
/// The signed content of a checkpoint (docs/ledger-encoding.md section 8): the chain head at
/// <paramref name="Seq"/>, the key that signs it and when.
/// </summary>
/// <param name="Seq">Committed head seq; at least 1.</param>
/// <param name="HeadHash">Entry hash at <paramref name="Seq"/>.</param>
/// <param name="KeyId">Opaque key name, 1..256 bytes of UTF-8.</param>
/// <param name="SignedAt">When the checkpoint was signed.</param>
public sealed record CheckpointFields(ulong Seq, Hash32 HeadHash, string KeyId, Timestamp SignedAt)
{
    /// <summary>Format version of the checkpoint document and signed bytes.</summary>
    public const int FormatVersion = 1;

    /// <summary>Maximum <see cref="KeyId"/> length in UTF-8 bytes.</summary>
    public const int MaxKeyIdBytes = 256;

    /// <summary>The only algorithm of v1: ECDSA P-256 with SHA-256, signature in IEEE P1363 form.</summary>
    public const string Algorithm = "ES256";

    /// <summary>ASCII <c>CLC1</c>.</summary>
    public static ReadOnlySpan<byte> Magic => "CLC1"u8;

    /// <summary>
    /// The bytes that are signed: magic <c>CLC1</c>, u8 version, u64 seq, 32-byte head hash, <c>str</c> keyId,
    /// i64 signedAt. Fails with <c>bad-seq</c> for seq 0 and the string codes for a bad key id.
    /// </summary>
    public CodecResult<byte[]> SignedBytes()
    {
        if (Seq == 0)
        {
            return new CodecFailed<byte[]>(new CodecError(CodecErrorCode.BadSeq, "0"));
        }

        ArgumentNullException.ThrowIfNull(KeyId);
        if (!Utf8Ordinal.TryGetBytes(KeyId, out var keyId))
        {
            return new CodecFailed<byte[]>(
                new CodecError(CodecErrorCode.InvalidUtf8, "lone surrogate")
            );
        }

        if (keyId.Length > MaxKeyIdBytes)
        {
            return new CodecFailed<byte[]>(
                new CodecError(
                    CodecErrorCode.TooLong,
                    string.Create(CultureInfo.InvariantCulture, $"{keyId.Length} > {MaxKeyIdBytes}")
                )
            );
        }

        if (keyId.Length == 0)
        {
            return new CodecFailed<byte[]>(new CodecError(CodecErrorCode.EmptyField, ""));
        }

        var bytes = new byte[Magic.Length + 1 + 8 + Hash32.Length + 4 + keyId.Length + 8];
        var span = bytes.AsSpan();
        Magic.CopyTo(span);
        span[4] = FormatVersion;
        BinaryPrimitives.WriteUInt64BigEndian(span[5..], Seq);
        HeadHash.CopyTo(span[13..]);
        BinaryPrimitives.WriteUInt32BigEndian(span[45..], (uint)keyId.Length);
        keyId.CopyTo(span[49..]);
        BinaryPrimitives.WriteInt64BigEndian(span[(49 + keyId.Length)..], SignedAt.Micros);
        return new CodecOk<byte[]>(bytes);
    }
}
