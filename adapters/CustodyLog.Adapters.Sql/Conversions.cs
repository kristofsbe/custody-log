using System.Collections.Immutable;
using System.Runtime.InteropServices;
using CustodyLog.Adapters.Sql.Rows;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CustodyLog.Adapters.Sql;

/// <summary>Hashes are immutable byte arrays in the model and <c>binary(32)</c> in the database.</summary>
public sealed class ImmutableBytesConverter()
    : ValueConverter<ImmutableArray<byte>, byte[]>(
        v => ImmutableCollectionsMarshal.AsArray(v)!,
        v => ImmutableCollectionsMarshal.AsImmutableArray(v)
    );

public sealed class ImmutableBytesComparer()
    : ValueComparer<ImmutableArray<byte>>((a, b) => Same(a, b), v => HashOf(v), v => v)
{
    private static bool Same(ImmutableArray<byte> a, ImmutableArray<byte> b) =>
        a.AsSpan().SequenceEqual(b.AsSpan());

    private static int HashOf(ImmutableArray<byte> value)
    {
        var hash = new HashCode();
        hash.AddBytes(value.AsSpan());
        return hash.ToHashCode();
    }
}

/// <summary>Every timestamp is UTC; <c>datetime2</c> has no kind, so reads are marked UTC.</summary>
public sealed class UtcDateTimeConverter()
    : ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

internal static class EnumText
{
    public static string ToText(HandoverStatus status) =>
        status switch
        {
            HandoverStatus.Pending => "pending",
            HandoverStatus.Accepted => "accepted",
            HandoverStatus.Declined => "declined",
            HandoverStatus.Expired => "expired",
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };

    public static HandoverStatus ToStatus(string text) =>
        text switch
        {
            "pending" => HandoverStatus.Pending,
            "accepted" => HandoverStatus.Accepted,
            "declined" => HandoverStatus.Declined,
            "expired" => HandoverStatus.Expired,
            _ => throw new ArgumentOutOfRangeException(nameof(text), text, null),
        };

    public static string ToText(HandoverTargetKind kind) =>
        kind switch
        {
            HandoverTargetKind.Person => "person",
            HandoverTargetKind.Unit => "unit",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

    public static HandoverTargetKind ToTargetKind(string text) =>
        text switch
        {
            "person" => HandoverTargetKind.Person,
            "unit" => HandoverTargetKind.Unit,
            _ => throw new ArgumentOutOfRangeException(nameof(text), text, null),
        };
}
