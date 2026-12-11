using CustodyLog.Core;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;

namespace CustodyLog.Adapters.Blob;

/// <summary>What one run of <see cref="CheckpointJob"/> did.</summary>
public enum CheckpointOutcome
{
    /// <summary>A new checkpoint for the head was written.</summary>
    Written,

    /// <summary>The ledger is empty; checkpoints exist only for seq 1 and up.</summary>
    EmptyLedger,

    /// <summary>The latest checkpoint already names the current head.</summary>
    Unchanged,

    /// <summary>A checkpoint for this seq appeared between listing and writing (another job run); nothing was overwritten.</summary>
    AlreadyExists,

    /// <summary>
    /// The head is behind the latest checkpoint, or the ledger no longer holds the latest checkpoint's head hash
    /// at its seq: the ledger was truncated or rewritten (or the latest checkpoint is unreadable). Nothing is
    /// written; <c>custody verify</c> reports the details.
    /// </summary>
    Conflict,
}

/// <summary>Result of one run: the outcome, the head that was read and the latest checkpoint seq before the run.</summary>
public sealed record CheckpointRun(
    CheckpointOutcome Outcome,
    ChainHead Head,
    ulong LatestCheckpointSeq
);

/// <summary>
/// Signs the committed head of the ledger and stores it as a checkpoint (docs/ledger-encoding.md section 8).
/// Hosted by a worker on a timer; <c>custody checkpoint</c> runs it once.
/// </summary>
/// <param name="readCommittedHead">
/// Given the latest checkpoint seq, reads from one snapshot after commit (never from an open transaction) the
/// head and the stored entry hash at that seq (null when the row is missing), for example
/// <c>LedgerSnapshotReader.ReadHeadAsync(ulong, CancellationToken)</c>.
/// </param>
public sealed class CheckpointJob(
    Func<ulong, CancellationToken, Task<(ChainHead Head, Hash32? HashAtAnchor)>> readCommittedHead,
    ICheckpointStore store,
    IChainSigner signer,
    TimeProvider time
)
{
    /// <summary>
    /// Lists the checkpoints, then reads the head. Skips when the ledger is empty or the latest checkpoint
    /// already names the head. Refuses (<see cref="CheckpointOutcome.Conflict"/>) when the head is behind the
    /// latest checkpoint or the ledger no longer holds the latest checkpoint's head hash at its seq, so a
    /// truncated or rewritten history is never signed over. Otherwise signs the head and writes a new
    /// checkpoint that never overwrites an existing one.
    /// </summary>
    public async Task<CheckpointRun> RunOnceAsync(CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readCommittedHead);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(time);

        // Same read order as the verifier: checkpoints first, then the ledger.
        var checkpoints = await store.ListAsync(cancellationToken);
        var latest = checkpoints.Count == 0 ? null : checkpoints[^1];
        var latestSeq = latest?.Seq ?? 0;
        var (head, hashAtLatest) = await readCommittedHead(latestSeq, cancellationToken);
        if (head.Seq == 0 && latest is null)
        {
            return new CheckpointRun(CheckpointOutcome.EmptyLedger, head, latestSeq);
        }

        if (latest is not null)
        {
            var extendsLatest =
                CheckpointDocument.TryParse(latest.Document, out var stored, out _)
                && hashAtLatest is { } hash
                && stored.Fields.HeadHash == hash;
            if (!extendsLatest || head.Seq < latest.Seq)
            {
                return new CheckpointRun(CheckpointOutcome.Conflict, head, latestSeq);
            }

            if (head.Seq == latest.Seq)
            {
                return new CheckpointRun(CheckpointOutcome.Unchanged, head, latestSeq);
            }
        }

        var issued = await CheckpointIssuer.IssueAsync(
            signer,
            head,
            Timestamp.FromDateTimeOffset(time.GetUtcNow()),
            cancellationToken
        );
        var written = await store.TryCreateAsync(
            issued.BlobName,
            issued.Document,
            cancellationToken
        );
        return new CheckpointRun(
            written ? CheckpointOutcome.Written : CheckpointOutcome.AlreadyExists,
            head,
            latestSeq
        );
    }
}
