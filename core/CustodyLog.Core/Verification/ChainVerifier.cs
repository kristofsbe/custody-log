using System.Globalization;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;

namespace CustodyLog.Core.Verification;

/// <summary>
/// One ledger row exactly as stored, before any validation (docs/ledger-encoding.md section 7). Adapters map
/// NULL text columns to the empty string.
/// </summary>
public sealed record StoredLedgerRow(
    long Seq,
    int FormatVersion,
    string Kind,
    Guid ItemId,
    string Actor,
    DateTime OccurredAt,
    string PayloadJson,
    ReadOnlyMemory<byte> PrevHash,
    ReadOnlyMemory<byte> EntryHash
)
{
    /// <summary>The row an honest writer stores for <paramref name="entry"/>.</summary>
    /// <exception cref="ArgumentException">The seq does not fit a signed 64-bit column.</exception>
    public static StoredLedgerRow From(LedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Seq > long.MaxValue)
        {
            throw new ArgumentException("Seq does not fit the ledger column.", nameof(entry));
        }

        return new StoredLedgerRow(
            (long)entry.Seq,
            entry.FormatVersion,
            entry.Kind.WireName(),
            entry.ItemId,
            entry.Actor,
            entry.OccurredAt.ToUtcDateTime(),
            CanonicalPayloadJson.Write(entry.Payload),
            entry.PrevHash.ToArray(),
            entry.EntryHash.ToArray()
        );
    }
}

/// <summary>Result of a verification: the findings, the report lines and the exit code.</summary>
public sealed record VerificationReport(IReadOnlyList<VerificationFinding> Findings)
{
    /// <summary>
    /// The recomputed head of the verified prefix: the highest seq before the first damage and the entry hash
    /// recomputed from its columns (<see cref="ChainHead.Empty"/> when the prefix is empty). Without a chain
    /// finding this is the head of the whole snapshot. The checkpoint job signs this head, never a stored hash.
    /// </summary>
    public ChainHead VerifiedHead { get; init; } = ChainHead.Empty;

    /// <summary>Exit code when the first line is <c>ok</c> (an <c>unanchored</c> line is only a warning).</summary>
    public const int ExitOk = 0;

    /// <summary>Exit code when tampering is reported.</summary>
    public const int ExitTampering = 1;

    /// <summary>Exit code when verification could not run (storage unreachable, no trusted keys).</summary>
    public const int ExitCouldNotRun = 2;

    /// <summary>True when nothing but an <c>unanchored</c> warning was found.</summary>
    public bool IsOk => !Findings.Any(f => f.IsTampering);

    /// <summary>The report, one finding per line; the first line is <c>ok</c> when <see cref="IsOk"/>.</summary>
    public IReadOnlyList<string> Lines =>
        [.. (IsOk ? ["ok"] : Array.Empty<string>()), .. Findings.Select(f => f.Line)];

    /// <summary><see cref="ExitOk"/> or <see cref="ExitTampering"/>.</summary>
    public int ExitCode => IsOk ? ExitOk : ExitTampering;

    /// <summary>The first chain finding, if any.</summary>
    public ChainFinding? ChainFinding => Findings.OfType<ChainFinding>().FirstOrDefault();
}

/// <summary>
/// The verifier (docs/ledger-encoding.md section 9). It locates the first damaged row, gap or broken link,
/// and detects truncation or a consistent rewrite when it conflicts with a signed checkpoint. Entry hashes are
/// recomputed from the columns; a checkpoint is compared only with a head recomputed over an undamaged prefix.
/// </summary>
/// <remarks>
/// Read order matters: list the checkpoints first (<see cref="CaptureCheckpoints"/>), then read one consistent
/// ledger snapshot (<see cref="CapturedCheckpoints.Verify"/>). Checkpoints are only written for committed
/// heads, so every checkpoint seen at capture time is at or below the head of the later snapshot, and a
/// healthy append that runs concurrently can never look like truncation.
/// </remarks>
public static class ChainVerifier
{
    /// <summary>Step 1: the checkpoints, listed from storage before the ledger is read.</summary>
    public static CapturedCheckpoints CaptureCheckpoints(IEnumerable<CheckpointStatus> checkpoints)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        return new CapturedCheckpoints([.. checkpoints.OrderBy(c => c.Seq)]);
    }
}

/// <summary>Checkpoints captured before the ledger snapshot; step 2 is <see cref="Verify"/>.</summary>
public sealed class CapturedCheckpoints
{
    private readonly IReadOnlyList<CheckpointStatus> _checkpoints;

    internal CapturedCheckpoints(IReadOnlyList<CheckpointStatus> checkpoints) =>
        _checkpoints = checkpoints;

    /// <summary>The captured checkpoints in ascending seq.</summary>
    public IReadOnlyList<CheckpointStatus> Checkpoints => _checkpoints;

    /// <summary>
    /// Step 2: verifies one consistent ledger snapshot, read after the checkpoints, with rows in ascending
    /// seq order as the database returns them.
    /// </summary>
    public VerificationReport Verify(IEnumerable<StoredLedgerRow> ledgerSnapshot)
    {
        ArgumentNullException.ThrowIfNull(ledgerSnapshot);
        var rows = ledgerSnapshot.ToList();
        var walk = ChainWalk.Run(rows);
        var findings = new List<VerificationFinding>();
        if (walk.Finding is not null)
        {
            findings.Add(walk.Finding);
        }

        var highest = rows.Count == 0 ? 0 : rows.Max(r => r.Seq);
        CheckpointMismatch? lowestMismatch = null;
        CheckpointUnverifiable? lowestUnverifiable = null;
        ulong anchored = 0;
        foreach (var checkpoint in _checkpoints)
        {
            switch (checkpoint)
            {
                case InvalidCheckpoint invalid:
                    findings.Add(new BadSignature(invalid.Seq));
                    break;
                case ValidCheckpoint valid
                    when walk.Finding is { } damage && IsAtOrAfter(valid.Seq, damage.Seq):
                    lowestUnverifiable ??= new CheckpointUnverifiable(valid.Seq, damage.Seq);
                    break;
                case ValidCheckpoint valid
                    when walk.RecomputedHead(valid.Seq) == valid.Fields.HeadHash:
                    anchored = valid.Seq; // ascending order: the last match is the highest
                    break;
                case ValidCheckpoint valid:
                    lowestMismatch ??= new CheckpointMismatch(valid.Seq);
                    break;
                default:
                    throw new InvalidOperationException("Unknown checkpoint status.");
            }
        }

        if (lowestMismatch is not null)
        {
            findings.Add(lowestMismatch);
        }

        if (lowestUnverifiable is not null)
        {
            findings.Add(lowestUnverifiable);
        }
        if (highest > 0 && (ulong)highest > anchored)
        {
            findings.Add(new Unanchored((long)anchored + 1, highest));
        }

        return new VerificationReport(findings) { VerifiedHead = walk.Head };
    }

    private static bool IsAtOrAfter(ulong checkpointSeq, long damageSeq) =>
        damageSeq <= 0 || checkpointSeq >= (ulong)damageSeq;
}

/// <summary>The chain walk of section 9: recomputes every hash and stops at the first failure.</summary>
internal sealed class ChainWalk
{
    private readonly List<Hash32> _recomputed = [];

    private ChainWalk() { }

    /// <summary>The first failure, or null when the whole snapshot is a valid chain.</summary>
    public ChainFinding? Finding { get; private set; }

    /// <summary>
    /// The entry hash recomputed from the columns at <paramref name="seq"/>, or null when the undamaged
    /// prefix does not reach it.
    /// </summary>
    public Hash32? RecomputedHead(ulong seq) =>
        seq >= 1 && seq <= (ulong)_recomputed.Count ? _recomputed[(int)(seq - 1)] : null;

    /// <summary>The last seq of the undamaged prefix and its recomputed hash.</summary>
    public ChainHead Head =>
        _recomputed.Count == 0
            ? ChainHead.Empty
            : new ChainHead((ulong)_recomputed.Count, _recomputed[^1]);

    public static ChainWalk Run(IReadOnlyList<StoredLedgerRow> rows)
    {
        var walk = new ChainWalk();
        long expectedSeq = 1;
        var expectedPrev = Hash32.Genesis;
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row, nameof(rows));
            var finding = Check(row, expectedSeq, expectedPrev, out var recomputed);
            if (finding is not null)
            {
                walk.Finding = finding;
                break;
            }

            walk._recomputed.Add(recomputed);
            expectedSeq++;
            expectedPrev = recomputed;
        }

        return walk;
    }

    private static ChainFinding? Check(
        StoredLedgerRow row,
        long expectedSeq,
        Hash32 expectedPrev,
        out Hash32 recomputed
    )
    {
        recomputed = default;
        if (row.Seq > expectedSeq)
        {
            return new MissingSeq(expectedSeq);
        }

        if (row.Seq < expectedSeq)
        {
            return new LinkBroken(row.Seq);
        }

        if (
            row.PayloadJson is null
            || !CanonicalPayloadJson.TryParseCanonical(row.PayloadJson, out var payload)
        )
        {
            return new NonCanonicalPayload(row.Seq);
        }

        if (!TryEncode(row, payload, out var encoded))
        {
            return new ContentChanged(row.Seq);
        }

        if (!Hash32.TryFromBytes(row.PrevHash.Span, out var prevHash) || prevHash != expectedPrev)
        {
            return new LinkBroken(row.Seq);
        }

        recomputed = Hash32.Sha256(encoded);
        if (!Hash32.TryFromBytes(row.EntryHash.Span, out var stored) || stored != recomputed)
        {
            return new ContentChanged(row.Seq);
        }

        return null;
    }

    /// <summary>
    /// Encodes the columns. A prev hash that is not 32 bytes, or a time with sub-microsecond ticks, cannot be
    /// encoded faithfully and counts as content that cannot be encoded.
    /// </summary>
    private static bool TryEncode(StoredLedgerRow row, Payload payload, out byte[] encoded)
    {
        encoded = [];
        if (
            row.Kind is null
            || row.Actor is null
            || !Hash32.TryFromBytes(row.PrevHash.Span, out var prevHash)
            || row.OccurredAt.Ticks % 10 != 0
        )
        {
            return false;
        }

        var fields = new EntryFields(
            (ulong)row.Seq,
            row.FormatVersion,
            row.Kind,
            row.ItemId.ToString("D", CultureInfo.InvariantCulture),
            row.Actor,
            Timestamp.FromUtcDateTime(row.OccurredAt).Micros,
            payload,
            prevHash
        );
        if (EntryCodec.Encode(fields) is CodecOk<byte[]> ok)
        {
            encoded = ok.Value;
            return true;
        }

        return false;
    }
}
