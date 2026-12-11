using CustodyLog.Core;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Verification;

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
    /// The verifier reported more than <c>unanchored</c>: a damaged row, gap or broken link, a checkpoint that
    /// is not valid under the trusted keys, or a ledger that conflicts with a valid checkpoint (truncation or
    /// a rewrite). Nothing is written; <see cref="CheckpointRun.FirstFinding"/> names the first finding and
    /// <c>custody verify</c> reports the details.
    /// </summary>
    VerificationFailed,
}

/// <summary>
/// Result of one run: the outcome, the verified head of the snapshot that was read (the recomputed head of
/// the undamaged prefix), the latest checkpoint seq before the run, and for
/// <see cref="CheckpointOutcome.VerificationFailed"/> the first finding that stopped it.
/// </summary>
public sealed record CheckpointRun(
    CheckpointOutcome Outcome,
    ChainHead Head,
    ulong LatestCheckpointSeq,
    VerificationFinding? FirstFinding = null
);

/// <summary>
/// Verifies the committed ledger and signs its recomputed head as a checkpoint (docs/ledger-encoding.md
/// sections 8 and 9). Hosted by a worker on a timer; <c>custody checkpoint</c> runs it once.
/// </summary>
/// <param name="readCommittedLedger">
/// Reads every ledger row from one snapshot after commit (never from an open transaction), for example
/// <c>LedgerSnapshotReader.ReadAllAsync</c>.
/// </param>
/// <param name="store">Where the checkpoints are listed and written.</param>
/// <param name="trustedKeys">
/// The trusted public keys (at least the signer's own key, plus any earlier keys), so the signatures of the
/// existing checkpoints are checked before the job signs over them.
/// </param>
/// <param name="signer">Signs the new checkpoint.</param>
/// <param name="time">Source of <c>signedAt</c>.</param>
public sealed class CheckpointJob(
    Func<CancellationToken, Task<IReadOnlyList<StoredLedgerRow>>> readCommittedLedger,
    ICheckpointStore store,
    ICheckpointSignatureVerifier trustedKeys,
    IChainSigner signer,
    TimeProvider time
)
{
    /// <summary>
    /// Lists the checkpoints, then reads one ledger snapshot and runs core's verifier over both, as
    /// <c>custody verify</c> does. Refuses (<see cref="CheckpointOutcome.VerificationFailed"/>) when the
    /// verifier reports anything other than <c>unanchored</c>, so a damaged, truncated or rewritten history
    /// is never signed over. Skips when the ledger is empty or the latest checkpoint already names the head.
    /// Otherwise signs the recomputed head of that same snapshot and writes a new checkpoint that never
    /// overwrites an existing one.
    /// </summary>
    public async Task<CheckpointRun> RunOnceAsync(CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readCommittedLedger);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(trustedKeys);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(time);

        // Same read order as the verifier (section 9): checkpoints first, then one ledger snapshot.
        var stored = await store.ListAsync(cancellationToken);
        var captured = ChainVerifier.CaptureCheckpoints(
            stored.Select(c => CheckpointValidator.Validate(c.Seq, c.Document, trustedKeys))
        );
        var latestSeq = stored.Count == 0 ? 0 : stored.Max(c => c.Seq);
        var rows = await readCommittedLedger(cancellationToken);
        var report = captured.Verify(rows);
        var head = report.VerifiedHead;

        if (report.Findings.FirstOrDefault(f => f.IsTampering) is { } finding)
        {
            return new CheckpointRun(
                CheckpointOutcome.VerificationFailed,
                head,
                latestSeq,
                finding
            );
        }

        if (head.Seq == 0)
        {
            // Only reachable without checkpoints: a checkpoint over an empty ledger is a mismatch.
            return new CheckpointRun(CheckpointOutcome.EmptyLedger, head, latestSeq);
        }

        if (head.Seq == latestSeq)
        {
            return new CheckpointRun(CheckpointOutcome.Unchanged, head, latestSeq);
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
