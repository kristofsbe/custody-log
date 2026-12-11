using CsCheck;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;
using CustodyLog.Core.Verification;

namespace CustodyLog.Core.Tests;

/// <summary>
/// The verifier claim: it locates the first damaged row, gap or broken link, and detects truncation or a
/// consistent rewrite when it conflicts with a signed checkpoint. Each property compares the whole report
/// with an independent model of section 9. Checkpoint validity is given directly here (signatures are covered
/// by <see cref="CheckpointProperties"/>). Pure code: 10,000 runs per seed, 3 seeds.
/// </summary>
public sealed class VerifierProperties
{
    private const int MaxChain = 12;

    /// <summary>The columns a single edit can change.</summary>
    private enum Column
    {
        Seq,
        FormatVersion,
        Kind,
        ItemId,
        Actor,
        OccurredAt,
        PayloadValue,
        PayloadSpelling,
        PrevHash,
        EntryHash,
    }

    private static readonly Gen<(
        IReadOnlyList<LedgerEntry> Chain,
        ulong[] Checkpoints
    )> ChainWithCheckpoints = Gens.Chain(MaxChain)
        .SelectMany(chain =>
            Gen.Bool.Array[chain.Count]
                .Select(picks =>
                    (
                        chain,
                        picks
                            .Select((p, i) => (p, seq: (ulong)i + 1))
                            .Where(x => x.p)
                            .Select(x => x.seq)
                            .ToArray()
                    )
                )
        );

    [Fact]
    public void ValidChainIsOk() =>
        Prop.ForAll(
            ChainWithCheckpoints,
            t =>
            {
                var (chain, checkpoints) = t;
                var report = Verify(Gens.Rows(chain), chain, checkpoints);
                Assert.True(report.IsOk);
                Assert.Equal(0, report.ExitCode);
                Assert.Equal(
                    Model(checkpoints, damage: null, highest: chain.Count, rewrittenFrom: null),
                    report.Lines
                );
                Assert.Equal(
                    chain.Count == 0 ? ChainHead.Empty : chain[^1].Head,
                    report.VerifiedHead
                );
            },
            print: t => Gens.Print(Gens.Rows(t.Chain))
        );

    [Fact]
    public void AnySingleColumnEditIsLocated() =>
        Prop.ForAll(
            ChainWithCheckpoints.SelectMany(t =>
                Gen.Select(
                    Gen.Int[1, t.Chain.Count],
                    Gen.Enum<Column>(),
                    Gen.Int,
                    (k, column, seed) => (t.Chain, t.Checkpoints, k, column, seed)
                )
            ),
            t =>
            {
                var (chain, checkpoints, k, column, seed) = t;
                var rows = Gens.Rows(chain).ToList();
                var (edited, expected) = Edit(rows[k - 1], column, new Random(seed));
                rows[k - 1] = edited;
                var sorted = rows.OrderBy(r => r.Seq).ToList();
                var highest = sorted.Max(r => r.Seq);

                var report = Verify(sorted, chain, checkpoints);

                var finding = Assert.IsAssignableFrom<ChainFinding>(report.Findings[0]);
                Assert.Equal(expected(chain.Count), finding);
                // The verified head is the recomputed head of the original prefix, never past the damage.
                var verified = report.VerifiedHead;
                Assert.True(verified.Seq <= (ulong)finding.Seq);
                Assert.Equal(
                    verified.Seq == 0 ? ChainHead.Empty : chain[(int)verified.Seq - 1].Head,
                    verified
                );
                Assert.Equal(
                    Model(checkpoints, finding, highest, rewrittenFrom: null),
                    report.Lines
                );
                Assert.Equal(1, report.ExitCode);
            },
            print: t => $"edit seq {t.k} column {t.column}; chain {Gens.Print(Gens.Rows(t.Chain))}"
        );

    [Fact]
    public void EditWithOwnHashRecomputedBreaksTheNextLink() =>
        Prop.ForAll(
            ChainWithCheckpoints.SelectMany(t =>
                Gen.Select(Gen.Int[1, t.Chain.Count], Gens.Actor, (k, actor) =>
                    (t.Chain, t.Checkpoints, k, actor)
                )
            ),
            t =>
            {
                var (chain, checkpoints, k, actor) = t;
                var original = chain[k - 1];
                if (original.Actor == actor)
                {
                    return;
                }

                var forged = LedgerEntry
                    .Create(
                        original.Seq,
                        original.Kind,
                        original.ItemId,
                        actor,
                        original.OccurredAt,
                        original.Payload,
                        original.PrevHash
                    )
                    .Value;
                var rows = Gens.Rows(chain).ToList();
                rows[k - 1] = StoredLedgerRow.From(forged);

                var report = Verify(rows, chain, checkpoints);

                if (k < chain.Count)
                {
                    // The edit is at k or k+1; the walk names the broken link at k+1.
                    Assert.Equal(new LinkBroken(k + 1), report.ChainFinding);
                    Assert.Equal(
                        Model(checkpoints, new LinkBroken(k + 1), chain.Count, rewrittenFrom: k),
                        report.Lines
                    );
                }
                else
                {
                    // Editing the head consistently passes the walk; only a checkpoint at the head catches it.
                    Assert.Null(report.ChainFinding);
                    Assert.Equal(
                        Model(checkpoints, damage: null, chain.Count, rewrittenFrom: k),
                        report.Lines
                    );
                }
            }
        );

    [Fact]
    public void DeletionSwapAndDuplicateAreLocated() =>
        Prop.ForAll(
            ChainWithCheckpoints
                .Where(t => t.Chain.Count >= 2)
                .SelectMany(t =>
                    Gen.Select(
                        Gen.Int[0, 3],
                        Gen.Int[1, t.Chain.Count],
                        Gen.Int[1, t.Chain.Count],
                        (op, a, b) => (t.Chain, t.Checkpoints, op, a, b)
                    )
                ),
            t =>
            {
                var (chain, checkpoints, op, a, b) = t;
                var rows = Gens.Rows(chain).ToList();
                var (i, j) = (Math.Min(a, b), Math.Max(a, b));
                ChainFinding expected;
                switch (op)
                {
                    case 0:
                        // Delete a row that is not the head (a head deletion is a truncation, see below).
                        i = Math.Min(i, chain.Count - 1);
                        rows.RemoveAt(i - 1);
                        expected = new MissingSeq(i);
                        break;
                    case 1:
                        // Swap two rows' contents; seq stays in place, as an ORDER BY seq read returns them.
                        if (i == j)
                        {
                            j = i == chain.Count ? i - 1 : i + 1;
                            (i, j) = (Math.Min(i, j), Math.Max(i, j));
                        }

                        (rows[i - 1], rows[j - 1]) = (
                            rows[j - 1] with
                            {
                                Seq = i,
                            },
                            rows[i - 1] with
                            {
                                Seq = j,
                            }
                        );
                        expected = new LinkBroken(i);
                        break;
                    case 2:
                        // Duplicate a row right after the original.
                        rows.Insert(i, rows[i - 1]);
                        expected = new LinkBroken(i);
                        break;
                    default:
                        // A forged, internally consistent row with an existing seq, read before the original.
                        var original = chain[i - 1];
                        var forged = LedgerEntry.Create(
                            original.Seq,
                            original.Kind,
                            original.ItemId,
                            original.Actor + "x",
                            original.OccurredAt,
                            original.Payload,
                            original.PrevHash
                        );
                        if (forged is not CodecOk<LedgerEntry> ok)
                        {
                            return;
                        }

                        rows.Insert(i - 1, StoredLedgerRow.From(ok.Value));
                        expected = new LinkBroken(i);
                        break;
                }

                var report = Verify(rows, chain, checkpoints);

                Assert.Equal(expected, report.ChainFinding);
                Assert.Equal(
                    Model(checkpoints, expected, rows.Max(r => r.Seq), rewrittenFrom: null),
                    report.Lines
                );
            },
            print: t => $"op {t.op} at {t.a},{t.b}; chain {Gens.Print(Gens.Rows(t.Chain))}"
        );

    [Fact]
    public void RecomputeFromKIsCaughtByTheLowestAffectedCheckpoint() =>
        Prop.ForAll(
            ChainWithCheckpoints.SelectMany(t =>
                Gen.Select(
                    Gen.Int[1, t.Chain.Count],
                    Gen.Int[0, t.Chain.Count],
                    Gens.Draft.Array[0, 3],
                    Gens.Actor,
                    (k, keep, extra, actor) => (t.Chain, t.Checkpoints, k, keep, extra, actor)
                )
            ),
            t =>
            {
                var (chain, checkpoints, k, keep, extra, actor) = t;

                // Rewrite: keep the drafts before k, change draft k, keep or truncate the rest, append extra
                // drafts, and recompute every hash consistently from genesis.
                var drafts = chain
                    .Select(e => new EntryDraft(e.Kind, e.ItemId, e.Actor, e.OccurredAt, e.Payload))
                    .ToList();
                if (drafts[k - 1].Actor == actor)
                {
                    return;
                }

                drafts[k - 1] = drafts[k - 1] with { Actor = actor };
                // Even extra count: keep the edit and the drafts up to keep. Odd: drop everything from
                // min(keep, k - 1) on instead (a truncation), then append the extra drafts.
                var prefix =
                    extra.Length % 2 == 0
                        ? drafts.Take(Math.Max(k, keep))
                        : drafts.Take(Math.Min(keep, k - 1));
                var rewrite = prefix.Concat(extra).ToList();

                var rewritten = ChainAppender.AppendAll(ChainHead.Empty, rewrite).Value;
                var firstChanged = FirstDifference(chain, rewritten);
                if (firstChanged is null)
                {
                    return;
                }

                var report = Verify(Gens.Rows(rewritten), chain, checkpoints);

                Assert.Null(report.ChainFinding);
                Assert.Equal(
                    Model(checkpoints, damage: null, rewritten.Count, rewrittenFrom: firstChanged),
                    report.Lines
                );
            }
        );

    [Fact]
    public void TruncatedTailIsCaughtOnlyByACheckpointBeyondIt() =>
        Prop.ForAll(
            ChainWithCheckpoints.SelectMany(t =>
                Gen.Int[0, t.Chain.Count - 1].Select(keep => (t.Chain, t.Checkpoints, keep))
            ),
            t =>
            {
                var (chain, checkpoints, keep) = t;
                var rows = Gens.Rows(chain).Take(keep).ToList();

                var report = Verify(rows, chain, checkpoints);

                Assert.Null(report.ChainFinding);
                var expected = Model(checkpoints, damage: null, keep, rewrittenFrom: keep + 1);
                Assert.Equal(expected, report.Lines);
                Assert.Equal(checkpoints.Any(m => m > (ulong)keep) ? 1 : 0, report.ExitCode);
            }
        );

    [Fact]
    public void InvalidCheckpointsAnchorNothing() =>
        Prop.ForAll(
            ChainWithCheckpoints.SelectMany(t =>
                Gen.Bool.Array[t.Checkpoints.Length].Select(bad => (t.Chain, t.Checkpoints, bad))
            ),
            t =>
            {
                var (chain, checkpoints, bad) = t;
                var statuses = checkpoints
                    .Select(
                        (m, i) =>
                            bad[i]
                                ? (CheckpointStatus)new InvalidCheckpoint(m, "test")
                                : Valid(chain, m)
                    )
                    .ToList();

                var report = ChainVerifier.CaptureCheckpoints(statuses).Verify(Gens.Rows(chain));

                var invalid = checkpoints.Where((_, i) => bad[i]).ToList();
                var anchored = checkpoints.Where((_, i) => !bad[i]).DefaultIfEmpty(0UL).Max();
                var expected = invalid.Select(m => $"bad-signature checkpoint seq {m}").ToList();
                if (expected.Count == 0)
                {
                    expected.Add("ok");
                }

                if ((ulong)chain.Count > anchored)
                {
                    expected.Add($"unanchored: seq {anchored + 1}..{chain.Count}");
                }

                Assert.Equal(expected, report.Lines);
            }
        );

    private static VerificationReport Verify(
        IEnumerable<StoredLedgerRow> rows,
        IReadOnlyList<LedgerEntry> original,
        ulong[] checkpoints
    ) => ChainVerifier.CaptureCheckpoints(checkpoints.Select(m => Valid(original, m))).Verify(rows);

    private static ValidCheckpoint Valid(IReadOnlyList<LedgerEntry> chain, ulong seq) =>
        new(
            new CheckpointFields(
                seq,
                chain[(int)seq - 1].EntryHash,
                "test-key",
                Timestamp.FromMicros(0)
            )
        );

    /// <summary>
    /// Independent model of section 9 for checkpoints signed over the original chain: the chain
    /// finding, then the lowest mismatch, the lowest unverifiable checkpoint and the unanchored range.
    /// <paramref name="rewrittenFrom"/> is the first seq whose recomputed head differs from the original
    /// (rows from there on were rewritten or removed).
    /// </summary>
    private static List<string> Model(
        ulong[] checkpoints,
        ChainFinding? damage,
        long highest,
        long? rewrittenFrom
    )
    {
        var lines = new List<string>();
        if (damage is not null)
        {
            lines.Add(damage.Line);
        }

        ulong anchored = 0;
        string? mismatch = null;
        string? unverifiable = null;
        foreach (var m in checkpoints.Order())
        {
            if (damage is not null && (long)m >= damage.Seq)
            {
                unverifiable ??=
                    $"unverifiable: checkpoint seq {m} (first damage at seq {damage.Seq})";
            }
            else if (rewrittenFrom is not null && (long)m >= rewrittenFrom)
            {
                mismatch ??= $"checkpoint-mismatch at seq {m}";
            }
            else
            {
                anchored = m;
            }
        }

        lines.AddRange(new[] { mismatch, unverifiable }.OfType<string>());
        if (lines.Count == 0)
        {
            lines.Add("ok");
        }

        if (highest > (long)anchored)
        {
            lines.Add($"unanchored: seq {anchored + 1}..{highest}");
        }

        return lines;
    }

    private static long? FirstDifference(
        IReadOnlyList<LedgerEntry> original,
        IReadOnlyList<LedgerEntry> rewritten
    )
    {
        for (var i = 0; i < Math.Max(original.Count, rewritten.Count); i++)
        {
            if (
                i >= original.Count
                || i >= rewritten.Count
                || original[i].EntryHash != rewritten[i].EntryHash
            )
            {
                return i + 1;
            }
        }

        return null;
    }

    /// <summary>
    /// Changes one column of a stored row, keeping the stored hashes, and returns the chain finding the spec
    /// requires (as a function of the chain length, for seq edits past the head).
    /// </summary>
    private static (StoredLedgerRow Row, Func<int, ChainFinding> Expected) Edit(
        StoredLedgerRow row,
        Column column,
        Random random
    )
    {
        var k = row.Seq;
        ChainFinding Changed(int _) => new ContentChanged(k);
        switch (column)
        {
            case Column.Seq:
                long v;
                do
                {
                    v = random.Next(-2, MaxChain + 4);
                } while (v == k);

                return (row with { Seq = v }, _ => v > k ? new MissingSeq(k) : new LinkBroken(v));
            case Column.FormatVersion:
                return (
                    row with
                    {
                        FormatVersion = new[] { 0, 2, 255, -1 }[random.Next(4)],
                    },
                    Changed
                );
            case Column.Kind:
                var kinds = EntryKinds
                    .All.Select(x => x.WireName())
                    .Append("ItemDeleted")
                    .Append("")
                    .Append(row.Kind.ToLowerInvariant())
                    .Where(x => x != row.Kind)
                    .ToArray();
                return (row with { Kind = kinds[random.Next(kinds.Length)] }, Changed);
            case Column.ItemId:
                return (
                    row with
                    {
                        ItemId = new Guid(
                            Enumerable.Range(0, 16).Select(_ => (byte)random.Next(256)).ToArray()
                        ),
                    },
                    Changed
                );
            case Column.Actor:
                var actors = new[]
                {
                    "",
                    row.Actor + "x",
                    row.Actor.ToUpperInvariant() + "Z",
                    new string('a', 129),
                    "x\ud800",
                };
                return (row with { Actor = actors[random.Next(actors.Length)] }, Changed);
            case Column.OccurredAt:
                var ticks = new long[] { 1, -1, 10, -10, 5, 10_000_000 }[random.Next(6)];
                var at =
                    row.OccurredAt.Ticks + ticks < DateTime.MinValue.Ticks
                    || row.OccurredAt.Ticks + ticks > DateTime.MaxValue.Ticks
                        ? row.OccurredAt.AddTicks(-ticks)
                        : row.OccurredAt.AddTicks(ticks);
                return (row with { OccurredAt = at }, Changed);
            case Column.PayloadValue:
                Assert.True(
                    CanonicalPayloadJson.TryParseCanonical(row.PayloadJson, out var payload)
                );
                var pairs = payload.Pairs.ToList();
                var index = random.Next(pairs.Count);
                pairs[index] = new(pairs[index].Key, pairs[index].Value + "x");
                return (
                    row with
                    {
                        PayloadJson = CanonicalPayloadJson.Write(Payload.Create(pairs)),
                    },
                    Changed
                );
            case Column.PayloadSpelling:
                var spellings = new[]
                {
                    " " + row.PayloadJson,
                    row.PayloadJson + "\n",
                    row.PayloadJson.Replace("\":\"", "\": \"", StringComparison.Ordinal),
                    "{",
                    "",
                };
                var spelled = spellings.First(s =>
                    s != row.PayloadJson && (random.Next(2) == 0 || s.Length < 2)
                );
                return (row with { PayloadJson = spelled }, _ => new NonCanonicalPayload(k));
            case Column.PrevHash:
                return (row with { PrevHash = Flip(row.PrevHash, random) }, _ => new LinkBroken(k));
            default:
                return (row with { EntryHash = Flip(row.EntryHash, random) }, Changed);
        }
    }

    private static byte[] Flip(ReadOnlyMemory<byte> hash, Random random)
    {
        var bytes = hash.ToArray();
        bytes[random.Next(bytes.Length)] ^= (byte)random.Next(1, 256);
        return bytes;
    }
}
