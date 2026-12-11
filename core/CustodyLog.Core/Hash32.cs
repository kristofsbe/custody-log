using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CustodyLog.Core;

/// <summary>
/// A SHA-256 digest: exactly 32 bytes, compared by value. Text form is 64 lowercase hex characters
/// (docs/ledger-encoding.md section 1). <c>default</c> is 32 zero bytes, which is a valid value.
/// </summary>
public readonly struct Hash32 : IEquatable<Hash32>
{
    /// <summary>Length in bytes.</summary>
    public const int Length = 32;

    private readonly ulong _a;
    private readonly ulong _b;
    private readonly ulong _c;
    private readonly ulong _d;

    private Hash32(ReadOnlySpan<byte> bytes)
    {
        _a = BinaryPrimitives.ReadUInt64BigEndian(bytes);
        _b = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
        _c = BinaryPrimitives.ReadUInt64BigEndian(bytes[16..]);
        _d = BinaryPrimitives.ReadUInt64BigEndian(bytes[24..]);
    }

    /// <summary><c>SHA-256(ASCII "custody-log/genesis/v1")</c>: <c>prevHash</c> of seq 1 and the head hash of an empty ledger.</summary>
    public static Hash32 Genesis { get; } = Sha256("custody-log/genesis/v1"u8);

    /// <summary>SHA-256 of <paramref name="data"/>.</summary>
    public static Hash32 Sha256(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[Length];
        SHA256.HashData(data, digest);
        return new Hash32(digest);
    }

    /// <summary>Wraps exactly 32 bytes. Returns false for any other length.</summary>
    public static bool TryFromBytes(ReadOnlySpan<byte> bytes, out Hash32 hash)
    {
        if (bytes.Length != Length)
        {
            hash = default;
            return false;
        }

        hash = new Hash32(bytes);
        return true;
    }

    /// <summary>Wraps exactly 32 bytes.</summary>
    /// <exception cref="ArgumentException">The span is not 32 bytes long.</exception>
    public static Hash32 FromBytes(ReadOnlySpan<byte> bytes) =>
        TryFromBytes(bytes, out var hash)
            ? hash
            : throw new ArgumentException("A hash is exactly 32 bytes.", nameof(bytes));

    /// <summary>Parses 64 lowercase hex characters. Uppercase, other lengths and non-hex characters are rejected.</summary>
    public static bool TryParse(string? text, out Hash32 hash)
    {
        hash = default;
        if (text is null || text.Length != 2 * Length || !Hex.TryDecode(text, out var bytes))
        {
            return false;
        }

        hash = new Hash32(bytes);
        return true;
    }

    /// <summary>Writes the 32 bytes to <paramref name="destination"/>.</summary>
    public void CopyTo(Span<byte> destination)
    {
        if (destination.Length < Length)
        {
            throw new ArgumentException(
                "Destination is shorter than 32 bytes.",
                nameof(destination)
            );
        }

        BinaryPrimitives.WriteUInt64BigEndian(destination, _a);
        BinaryPrimitives.WriteUInt64BigEndian(destination[8..], _b);
        BinaryPrimitives.WriteUInt64BigEndian(destination[16..], _c);
        BinaryPrimitives.WriteUInt64BigEndian(destination[24..], _d);
    }

    /// <summary>The 32 bytes as a new array.</summary>
    public byte[] ToArray()
    {
        var bytes = new byte[Length];
        CopyTo(bytes);
        return bytes;
    }

    /// <summary>64 lowercase hex characters.</summary>
    public override string ToString()
    {
        Span<byte> bytes = stackalloc byte[Length];
        CopyTo(bytes);
        return Hex.Encode(bytes);
    }

    public bool Equals(Hash32 other) =>
        _a == other._a && _b == other._b && _c == other._c && _d == other._d;

    public override bool Equals(object? obj) => obj is Hash32 other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_a, _b, _c, _d);

    public static bool operator ==(Hash32 left, Hash32 right) => left.Equals(right);

    public static bool operator !=(Hash32 left, Hash32 right) => !left.Equals(right);
}
