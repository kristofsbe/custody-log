namespace CustodyLog.Core.Ledger;

/// <summary>What an append adds before the chain position is known: everything except seq and the hashes.</summary>
public sealed record EntryDraft(
    EntryKind Kind,
    Guid ItemId,
    string Actor,
    Timestamp OccurredAt,
    Payload Payload
);

/// <summary>
/// Builds the next entry of the one global chain (docs/ledger-encoding.md section 4): seq = head seq + 1,
/// prevHash = head hash. Pure; the caller serializes appends and stores the result.
/// </summary>
public static class ChainAppender
{
    /// <summary>The entry that follows <paramref name="head"/>, or the codec error that rejects the draft.</summary>
    public static CodecResult<LedgerEntry> Append(ChainHead head, EntryDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (head.Seq == ulong.MaxValue)
        {
            return new CodecFailed<LedgerEntry>(
                new CodecError(CodecErrorCode.BadSeq, "the chain is at the largest seq")
            );
        }

        return LedgerEntry.Create(
            head.Seq + 1,
            draft.Kind,
            draft.ItemId,
            draft.Actor,
            draft.OccurredAt,
            draft.Payload,
            head.Hash
        );
    }

    /// <summary>Appends drafts in order starting from <paramref name="head"/>; stops at the first rejected draft.</summary>
    public static CodecResult<IReadOnlyList<LedgerEntry>> AppendAll(
        ChainHead head,
        IEnumerable<EntryDraft> drafts
    )
    {
        ArgumentNullException.ThrowIfNull(drafts);
        var entries = new List<LedgerEntry>();
        foreach (var draft in drafts)
        {
            switch (Append(head, draft))
            {
                case CodecOk<LedgerEntry> ok:
                    entries.Add(ok.Value);
                    head = ok.Value.Head;
                    break;
                case CodecFailed<LedgerEntry> failed:
                    return new CodecFailed<IReadOnlyList<LedgerEntry>>(failed.Error);
                default:
                    throw new InvalidOperationException("Unknown codec result.");
            }
        }

        return new CodecOk<IReadOnlyList<LedgerEntry>>(entries);
    }
}
