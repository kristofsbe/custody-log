using CsCheck;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;
using CustodyLog.Core.Verification;

namespace CustodyLog.Core.Tests;

/// <summary>
/// Combinations the single-fault properties do not reach: a consistent rewrite and a later damaged row in
/// the same ledger, valid and invalid checkpoints mixed (also beyond the head), checkpoints listed in any
/// order, and the degenerate ledgers (empty, one entry, checkpoint at the head).
/// </summary>
public sealed class VerifierAdversarialTests
{
    private const int MaxChain = 10;

    private enum Damage
    {
        None,
        ContentEdit,
        PrevHashFlip,
        Delete,
        Duplicate,
    }

    private enum Mark
    {
        Absent,
        Valid,
        Invalid,
    }

    private sealed record Case(
        IReadOnlyList<LedgerEntry> Original,
        int Keep,
        EntryDraft[] Extra,
        Damage Damage,
        int DamageAt,
        Mark[] Marks,
        Hash32[] BeyondHeads,
        int ShuffleSeed
    );

    private static readonly Gen<Case> Cases = Gens.Chain(MaxChain)
        .SelectMany(original =>
            Gen.Select(
                    Gen.Int[0, original.Count],
                    Gens.Draft.Array[0, 3],
                    Gen.Enum<Damage>(),
                    Gen.Int[1, MaxChain + 3],
                    Gen.Frequency(
                        (2, Gen.Const(Mark.Absent)),
                        (2, Gen.Const(Mark.Valid)),
                        (1, Gen.Const(Mark.Invalid))
                    ).Array[original.Count + 3],
                    Gens.Hash.Array[3],
                    Gen.Int
                )
                .Select(t => new Case(
                    original,
                    t.Item1,
                    t.Item2,
                    t.Item3,
                    t.Item4,
                    t.Item5,
                    t.Item6,
                    t.Item7
                ))
        );

    [Fact]
    public void RewriteThenDamageWithMixedCheckpointsMatchesTheModel() =>
        Prop.ForAll(
            Cases,
            c =>
            {
                // Consistent rewrite: keep the first Keep entries, append new drafts, recompute every hash.
                var drafts = c
                    .Original.Take(c.Keep)
                    .Select(e => new EntryDraft(e.Kind, e.ItemId, e.Actor, e.OccurredAt, e.Payload))
                    .Concat(c.Extra)
                    .ToList();
                var rewritten = ChainAppender.AppendAll(ChainHead.Empty, drafts).Value;
                var rows = Gens.Rows(rewritten).ToList();

                // Then one damaged row on top of the rewrite (rows below it stay as rewritten).
                long? firstDamage = null;
                string? chainLine = null;
                var j = rows.Count == 0 ? 0 : ((c.DamageAt - 1) % rows.Count) + 1;
                switch (c.Damage)
                {
                    case Damage.ContentEdit when j > 0:
                        // Stored hash left in place; an actor pushed past 128 bytes is content-changed too.
                        rows[j - 1] = rows[j - 1] with { Actor = rows[j - 1].Actor + "x" };

                        (firstDamage, chainLine) = (j, $"content-changed at seq {j}");
                        break;
                    case Damage.PrevHashFlip when j > 0:
                        var prev = rows[j - 1].PrevHash.ToArray();
                        prev[(j * 7) % prev.Length] ^= 0x5a;
                        rows[j - 1] = rows[j - 1] with { PrevHash = prev };
                        (firstDamage, chainLine) = (j, $"link-broken at seq {j}");
                        break;
                    case Damage.Delete when j > 0 && j < rows.Count:
                        rows.RemoveAt(j - 1);
                        (firstDamage, chainLine) = (j, $"missing seq {j}");
                        break;
                    case Damage.Duplicate when j > 0:
                        rows.Insert(j, rows[j - 1]);
                        (firstDamage, chainLine) = (j, $"link-broken at seq {j}");
                        break;
                    default:
                        break;
                }

                // Checkpoints signed over the original ledger (and over heads past it that no longer exist).
                var statuses = new List<CheckpointStatus>();
                var expectedHeads = new Dictionary<ulong, Hash32>();
                for (var i = 0; i < c.Marks.Length; i++)
                {
                    var m = (ulong)i + 1;
                    var head =
                        i < c.Original.Count
                            ? c.Original[i].EntryHash
                            : c.BeyondHeads[i - c.Original.Count];
                    switch (c.Marks[i])
                    {
                        case Mark.Valid:
                            statuses.Add(
                                new ValidCheckpoint(new CheckpointFields(m, head, "k", default))
                            );
                            expectedHeads[m] = head;
                            break;
                        case Mark.Invalid:
                            statuses.Add(new InvalidCheckpoint(m, "test"));
                            break;
                        default:
                            break;
                    }
                }

                var shuffled = statuses.ToArray();
                new Random(c.ShuffleSeed).Shuffle(shuffled);

                var report = ChainVerifier.CaptureCheckpoints(shuffled).Verify(rows);

                // Independent model of section 9. Rows below the first damage are exactly the rewritten
                // entries, so the recomputed head at M < D is rewritten[M - 1].EntryHash.
                var expected = new List<string>();
                if (chainLine is not null)
                {
                    expected.Add(chainLine);
                }

                expected.AddRange(
                    statuses
                        .OfType<InvalidCheckpoint>()
                        .Select(s => s.Seq)
                        .Order()
                        .Select(m => $"bad-signature checkpoint seq {m}")
                );
                string? mismatch = null;
                string? unverifiable = null;
                ulong anchored = 0;
                foreach (var (m, head) in expectedHeads.OrderBy(kv => kv.Key))
                {
                    if (firstDamage is { } d && (long)m >= d)
                    {
                        unverifiable ??=
                            $"unverifiable: checkpoint seq {m} (first damage at seq {d})";
                    }
                    else if ((int)m > rewritten.Count || rewritten[(int)m - 1].EntryHash != head)
                    {
                        mismatch ??= $"checkpoint-mismatch at seq {m}";
                    }
                    else
                    {
                        anchored = m;
                    }
                }

                expected.AddRange(new[] { mismatch, unverifiable }.OfType<string>());
                var tampering = expected.Count > 0;
                if (!tampering)
                {
                    expected.Add("ok");
                }

                var highest = rows.Count == 0 ? 0 : rows.Max(r => r.Seq);
                if (highest > (long)anchored)
                {
                    expected.Add($"unanchored: seq {anchored + 1}..{highest}");
                }

                Assert.Equal(expected, report.Lines);
                Assert.Equal(tampering ? 1 : 0, report.ExitCode);
                Assert.Equal(!tampering, report.IsOk);
            },
            runsPerSeed: 5_000,
            print: c =>
                $"keep {c.Keep} extra {c.Extra.Length} damage {c.Damage}@{c.DamageAt} marks [{string.Join(",", c.Marks)}]{Gens.Print(Gens.Rows(c.Original))}"
        );

    [Fact]
    public void DegenerateLedgers()
    {
        var one = ChainAppender.AppendAll(ChainHead.Empty, [Draft("officer-ana")]).Value;
        var rows = Gens.Rows(one);
        var atHead = Valid(1, one[0].EntryHash);

        // Empty ledger: ok with nothing to anchor; any valid checkpoint means truncation, no unanchored line.
        Assert.Equal(["ok"], Lines([], []));
        Assert.Equal(0, ChainVerifier.CaptureCheckpoints([]).Verify([]).ExitCode);
        Assert.Equal(["checkpoint-mismatch at seq 1"], Lines([atHead], []));
        Assert.Equal(
            ["bad-signature checkpoint seq 1"],
            Lines([new InvalidCheckpoint(1, "x")], [])
        );

        // One entry, checkpoint at the head: fully anchored, no unanchored line.
        Assert.Equal(["ok"], Lines([atHead], rows));
        Assert.Equal(["ok", "unanchored: seq 1..1"], Lines([], rows));

        // One entry, edited with its stored hash in place: the checkpoint at the head is unverifiable.
        Assert.Equal(
            [
                "content-changed at seq 1",
                "unverifiable: checkpoint seq 1 (first damage at seq 1)",
                "unanchored: seq 1..1",
            ],
            Lines([atHead], [rows[0] with { Actor = "officer-anb" }])
        );

        // One entry, edited and its own hash recomputed: passes the walk, only the checkpoint catches it.
        var forged = Gens.Rows(
            ChainAppender.AppendAll(ChainHead.Empty, [Draft("officer-anb")]).Value
        );
        Assert.Equal(
            ["checkpoint-mismatch at seq 1", "unanchored: seq 1..1"],
            Lines([atHead], forged)
        );
        Assert.Equal(["ok", "unanchored: seq 1..1"], Lines([], forged));

        // The same row twice (UNIQUE(seq) dropped): link-broken at the duplicate, checkpoint unverifiable.
        Assert.Equal(
            [
                "link-broken at seq 1",
                "unverifiable: checkpoint seq 1 (first damage at seq 1)",
                "unanchored: seq 1..1",
            ],
            Lines([atHead], [rows[0], rows[0]])
        );

        // A checkpoint signed over a wrong head below a matching one: the mismatch is reported, and the
        // unanchored range starts after the highest matching checkpoint (A is the highest match).
        var three = ChainAppender
            .AppendAll(ChainHead.Empty, [Draft("a"), Draft("b"), Draft("c")])
            .Value;
        Assert.Equal(
            ["checkpoint-mismatch at seq 1"],
            Lines([Valid(1, Hash32.Genesis), Valid(3, three[2].EntryHash)], Gens.Rows(three))
        );

        // Two mismatches and two unverifiable checkpoints: only the lowest of each, mismatch first.
        var damaged = Gens.Rows(three).ToList();
        damaged[2] = damaged[2] with { Actor = "z" };
        Assert.Equal(
            [
                "content-changed at seq 3",
                "checkpoint-mismatch at seq 1",
                "unverifiable: checkpoint seq 3 (first damage at seq 3)",
                "unanchored: seq 1..3",
            ],
            Lines(
                [
                    Valid(4, Hash32.Genesis),
                    Valid(3, three[2].EntryHash),
                    Valid(2, Hash32.Genesis),
                    Valid(1, Hash32.Genesis),
                ],
                damaged
            )
        );
    }

    [Fact]
    public void CheckpointDocumentWithLoneSurrogatesIsInvalidNotAnError()
    {
        using var signer = new TestSigner("k");
        using var verifier = signer.TrustingVerifier();
        var document = signer.Document(new CheckpointFields(3, Hash32.Genesis, "k", default));

        foreach (
            var bad in new[]
            {
                document.Replace(
                    "\"keyId\":\"k\"",
                    "\"keyId\":\"\\ud800\"",
                    StringComparison.Ordinal
                ),
                document.Replace(
                    "\"keyId\":\"k\"",
                    "\"keyId\":\"k\\udc00\"",
                    StringComparison.Ordinal
                ),
                document.Replace(
                    "\"keyId\":\"k\"",
                    "\"keyId\":\"k\ud800\"",
                    StringComparison.Ordinal
                ),
                document.Replace(
                    "\"alg\":\"ES256\"",
                    "\"alg\":\"\\ud800\"",
                    StringComparison.Ordinal
                ),
                document + "\ud800",
            }
        )
        {
            Assert.NotEqual(document, bad);
            Assert.False(CheckpointDocument.TryParse(bad, out _, out _), bad);
            Assert.IsType<InvalidCheckpoint>(CheckpointValidator.Validate(3, bad, verifier));
        }
    }

    [Fact]
    public void StoredPayloadWithLoneSurrogateIsNonCanonicalNotAnError()
    {
        var chain = ChainAppender.AppendAll(ChainHead.Empty, [Draft("officer-ana")]).Value;
        var row = Gens.Rows(chain)[0];
        var raw = row.PayloadJson.Replace(
            "\"handoverId\":\"",
            "\"handoverId\":\"\ud800",
            StringComparison.Ordinal
        );
        var escaped = row.PayloadJson.Replace(
            "\"handoverId\":\"",
            "\"handoverId\":\"\\ud800",
            StringComparison.Ordinal
        );
        var rawKey = row.PayloadJson.Replace(
            "\"handoverId\"",
            "\"handoverId\udc00\"",
            StringComparison.Ordinal
        );
        foreach (var json in new[] { raw, escaped, rawKey })
        {
            Assert.NotEqual(row.PayloadJson, json);
            Assert.Equal(
                ["non-canonical payload at seq 1", "unanchored: seq 1..1"],
                Lines([], [row with { PayloadJson = json }])
            );
        }
    }

    private static ValidCheckpoint Valid(ulong seq, Hash32 head) =>
        new(new CheckpointFields(seq, head, "k", default));

    private static IReadOnlyList<string> Lines(
        IEnumerable<CheckpointStatus> checkpoints,
        IEnumerable<StoredLedgerRow> rows
    ) => ChainVerifier.CaptureCheckpoints(checkpoints).Verify(rows).Lines;

    private static EntryDraft Draft(string actor) =>
        new(
            EntryKind.HandoverDeclined,
            Guid.Parse("0b5c7e2a-3f41-4c8e-9a6d-1e2f3a4b5c6d"),
            actor,
            Timestamp.FromMicros(1_773_480_000_000_000),
            Payloads.HandoverDeclined(Guid.Parse("4f3e2d1c-0b9a-4877-8665-544332211000"))
        );
}
