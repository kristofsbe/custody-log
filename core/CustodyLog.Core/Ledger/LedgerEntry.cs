namespace CustodyLog.Core.Ledger;

/// <summary>
/// The fields that are encoded and hashed, unchecked: what a stored row or an API caller supplied. The
/// encoder validates every rule of docs/ledger-encoding.md section 3 and rejects anything else
/// (<see cref="EntryCodec.Encode(EntryFields)"/>).
/// </summary>
/// <param name="Seq">Position in the global chain; must be at least 1.</param>
/// <param name="FormatVersion">Must be 1.</param>
/// <param name="Kind">Wire name of the kind, for example <c>ItemRegistered</c>.</param>
/// <param name="ItemId">Lowercase canonical UUID text.</param>
/// <param name="Actor">Who did it.</param>
/// <param name="OccurredAtMicros">Microseconds since the Unix epoch.</param>
/// <param name="Payload">The payload.</param>
/// <param name="PrevHash">Hash of the previous entry, or the genesis hash for seq 1.</param>
public sealed record EntryFields(
    ulong Seq,
    int FormatVersion,
    string Kind,
    string ItemId,
    string Actor,
    long OccurredAtMicros,
    Payload Payload,
    Hash32 PrevHash
);

/// <summary>
/// A valid v1 ledger entry. Only <see cref="Create"/>, <see cref="EntryCodec.Decode"/> and
/// <see cref="ChainAppender"/> make one, so every instance encodes and <see cref="EntryHash"/> is always
/// <c>SHA-256(encode(entry))</c>.
/// </summary>
public sealed record LedgerEntry
{
    private LedgerEntry(
        ulong seq,
        EntryKind kind,
        Guid itemId,
        string actor,
        Timestamp occurredAt,
        Payload payload,
        Hash32 prevHash,
        Hash32 entryHash
    )
    {
        Seq = seq;
        Kind = kind;
        ItemId = itemId;
        Actor = actor;
        OccurredAt = occurredAt;
        Payload = payload;
        PrevHash = prevHash;
        EntryHash = entryHash;
    }

    /// <summary>Position in the global chain, starting at 1.</summary>
    public ulong Seq { get; }

    /// <summary>Always <see cref="EntryCodec.FormatVersion"/>.</summary>
    public int FormatVersion { get; } = EntryCodec.FormatVersion;

    /// <summary>The kind.</summary>
    public EntryKind Kind { get; }

    /// <summary>The evidence item.</summary>
    public Guid ItemId { get; }

    /// <summary>Who did it: a person id, or a system actor such as <c>system:expiry</c>.</summary>
    public string Actor { get; }

    /// <summary>When it happened (UTC, microseconds).</summary>
    public Timestamp OccurredAt { get; }

    /// <summary>The payload, with exactly the kind's key set.</summary>
    public Payload Payload { get; }

    /// <summary>Hash of the previous entry, or <see cref="Hash32.Genesis"/> for seq 1.</summary>
    public Hash32 PrevHash { get; }

    /// <summary><c>SHA-256(encode(entry))</c>.</summary>
    public Hash32 EntryHash { get; }

    /// <summary>The chain head after this entry.</summary>
    public ChainHead Head => new(Seq, EntryHash);

    /// <summary>Validates the fields through the encoder and computes the entry hash.</summary>
    public static CodecResult<LedgerEntry> Create(
        ulong seq,
        EntryKind kind,
        Guid itemId,
        string actor,
        Timestamp occurredAt,
        Payload payload,
        Hash32 prevHash
    )
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(payload);
        var fields = new EntryFields(
            seq,
            EntryCodec.FormatVersion,
            kind.WireName(),
            itemId.ToString("D"),
            actor,
            occurredAt.Micros,
            payload,
            prevHash
        );
        return EntryCodec.Encode(fields) switch
        {
            CodecOk<byte[]> ok => new CodecOk<LedgerEntry>(
                new LedgerEntry(
                    seq,
                    kind,
                    itemId,
                    actor,
                    occurredAt,
                    payload,
                    prevHash,
                    Hash32.Sha256(ok.Value)
                )
            ),
            CodecFailed<byte[]> failed => new CodecFailed<LedgerEntry>(failed.Error),
            _ => throw new InvalidOperationException("Unknown codec result."),
        };
    }

    /// <summary>The encoder input for this entry.</summary>
    public EntryFields ToFields() =>
        new(
            Seq,
            FormatVersion,
            Kind.WireName(),
            ItemId.ToString("D"),
            Actor,
            OccurredAt.Micros,
            Payload,
            PrevHash
        );

    /// <summary>Used by the decoder, which has already checked every rule and hashed the exact input bytes.</summary>
    internal static LedgerEntry FromChecked(
        ulong seq,
        EntryKind kind,
        Guid itemId,
        string actor,
        Timestamp occurredAt,
        Payload payload,
        Hash32 prevHash,
        Hash32 entryHash
    ) => new(seq, kind, itemId, actor, occurredAt, payload, prevHash, entryHash);
}

/// <summary>The head of the chain: the last seq and its entry hash. An empty ledger is (0, genesis).</summary>
public readonly record struct ChainHead(ulong Seq, Hash32 Hash)
{
    /// <summary>The head of an empty ledger.</summary>
    public static ChainHead Empty => new(0, Hash32.Genesis);
}
