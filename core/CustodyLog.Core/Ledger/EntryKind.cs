using System.Diagnostics.CodeAnalysis;

namespace CustodyLog.Core.Ledger;

/// <summary>The v1 entry kinds (docs/ledger-encoding.md section 3). A new kind needs a new format version.</summary>
public enum EntryKind
{
    /// <summary><c>ItemRegistered</c>: payload <c>caseRef</c>, <c>description</c>.</summary>
    ItemRegistered = 0,

    /// <summary><c>HandoverRequested</c>: payload <c>expiresAt</c>, <c>handoverId</c>, <c>toId</c>, <c>toKind</c>.</summary>
    HandoverRequested = 1,

    /// <summary><c>HandoverAccepted</c>: payload <c>handoverId</c>, <c>unit</c>.</summary>
    HandoverAccepted = 2,

    /// <summary><c>HandoverDeclined</c>: payload <c>handoverId</c>.</summary>
    HandoverDeclined = 3,

    /// <summary><c>HandoverExpired</c>: payload <c>handoverId</c>; actor <c>system:expiry</c>.</summary>
    HandoverExpired = 4,
}

/// <summary>Wire names and payload key sets of <see cref="EntryKind"/>.</summary>
public static class EntryKinds
{
    private static readonly IReadOnlyList<string> ItemRegisteredKeys = ["caseRef", "description"];
    private static readonly IReadOnlyList<string> HandoverRequestedKeys =
    [
        "expiresAt",
        "handoverId",
        "toId",
        "toKind",
    ];
    private static readonly IReadOnlyList<string> HandoverAcceptedKeys = ["handoverId", "unit"];
    private static readonly IReadOnlyList<string> HandoverIdOnlyKeys = ["handoverId"];

    /// <summary>Every v1 kind.</summary>
    public static IReadOnlyList<EntryKind> All { get; } =
    [
        EntryKind.ItemRegistered,
        EntryKind.HandoverRequested,
        EntryKind.HandoverAccepted,
        EntryKind.HandoverDeclined,
        EntryKind.HandoverExpired,
    ];

    /// <summary>The name written into the encoding and the <c>kind</c> column.</summary>
    public static string WireName(this EntryKind kind) =>
        kind switch
        {
            EntryKind.ItemRegistered => "ItemRegistered",
            EntryKind.HandoverRequested => "HandoverRequested",
            EntryKind.HandoverAccepted => "HandoverAccepted",
            EntryKind.HandoverDeclined => "HandoverDeclined",
            EntryKind.HandoverExpired => "HandoverExpired",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a v1 kind."),
        };

    /// <summary>The exact payload key set, in encoding order (ascending UTF-8 bytes).</summary>
    public static IReadOnlyList<string> PayloadKeys(this EntryKind kind) =>
        kind switch
        {
            EntryKind.ItemRegistered => ItemRegisteredKeys,
            EntryKind.HandoverRequested => HandoverRequestedKeys,
            EntryKind.HandoverAccepted => HandoverAcceptedKeys,
            EntryKind.HandoverDeclined or EntryKind.HandoverExpired => HandoverIdOnlyKeys,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a v1 kind."),
        };

    /// <summary>Maps a wire name to its kind. Case-sensitive; only the five v1 names are accepted.</summary>
    public static bool TryParse([NotNullWhen(true)] string? name, out EntryKind kind)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.WireName(), name, StringComparison.Ordinal))
            {
                kind = candidate;
                return true;
            }
        }

        kind = default;
        return false;
    }
}
