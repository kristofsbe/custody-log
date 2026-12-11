using System.Text.Json;
using CustodyLog.Adapters.Sql;
using CustodyLog.Core;
using CustodyLog.Core.Ledger;
using CustodyLog.Proof.Scenarios.Support;
using CustodyLog.Testing;

namespace CustodyLog.Proof.Scenarios;

/// <summary>
/// Scenario 3: an administrator with sa rights deletes the last entries and writes a new history from there,
/// with every hash recomputed and linked, so the chain walk alone finds nothing. <c>custody verify</c> reports
/// <c>checkpoint-mismatch at seq M</c> against the signed checkpoint and lists the unanchored entries; exit 1.
/// Oracle: the rewritten rows are contiguous and linked (plain SQL), and the checkpoint blobs plus the first
/// rewritten seq give the expected lines.
/// </summary>
internal sealed class TamperRewrite : IScenario
{
    public const string Untouched =
        "untouched history: custody verify ok, entries after the last checkpoint unanchored (exit 0)";
    public const string Consistent =
        "oracle: the rewritten ledger is contiguous and every prev_hash links to the previous entry_hash";
    public const string Mismatch =
        "custody verify reports checkpoint-mismatch at seq M and the unanchored entries (exit 1)";

    public string Name => "tamper-rewrite";

    public async Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Terminal.Title("tamper-rewrite: a consistent rewrite conflicts with the signed checkpoint");
        var stack = await CustodyStack.StartAsync(
            context,
            new StackOptions(CheckpointIntervalSeconds: 0),
            cancellationToken
        );
        var history = await History.BuildAsync(stack, cancellationToken);
        context.Check(
            Untouched,
            history.Verify.ExitCode == 0
                && history.Verify.Lines.SequenceEqual(history.ExpectedUntouched),
            $"exit {history.Verify.ExitCode}: {string.Join(" | ", history.Verify.Lines)} (expected {string.Join(" | ", history.ExpectedUntouched)})"
        );

        // The seed picks where the rewrite starts: after the checkpoint at 3, at or before the one at 7.
        var first = context.Random.Next(4, 8);
        var original = history.Ledger.Where(r => r.Seq >= first).ToList();
        Terminal.Step(
            $"An administrator with sa rights deletes entries {first}..{history.Head} and writes a new history from {first}"
        );
        await History.AsAdminAsync(
            stack,
            $"DISABLE TRIGGER {History.Trigger} ON ledger; DELETE FROM ledger WHERE seq >= {first}; ENABLE TRIGGER {History.Trigger} ON ledger;",
            cancellationToken
        );

        // The new history: the same entries without the last one, and entry `first` signed by someone else.
        // Every entry hash is recomputed with the published encoding and linked to the previous one.
        var previous = history.Ledger.Single(r => r.Seq == first - 1);
        var head = new ChainHead(
            (ulong)previous.Seq,
            Hash32.FromBytes(Convert.FromHexString(previous.EntryHashHex))
        );
        await using (var db = CustodyDatabase.CreateContext(stack.Database.AdminConnectionString))
        {
            foreach (var row in original.SkipLast(1))
            {
                var draft = new EntryDraft(
                    EntryKinds.TryParse(row.Kind, out var kind)
                        ? kind
                        : throw new InvalidOperationException($"unknown kind {row.Kind}"),
                    row.ItemId,
                    row.Seq == first ? "officer-eve" : row.Actor,
                    Timestamp.FromUtcDateTime(row.OccurredAt),
                    Payload.Create(
                        JsonDocument
                            .Parse(row.PayloadJson)
                            .RootElement.EnumerateObject()
                            .Select(p => new KeyValuePair<string, string>(
                                p.Name,
                                p.Value.GetString()!
                            ))
                    )
                );
                var entry = ChainAppender.Append(head, draft).Value;
                db.Ledger.Add(LedgerAppender.ToRow(entry));
                head = entry.Head;
                Terminal.Line(
                    $"insert seq {entry.Seq} {row.Kind} by {entry.Actor}: prev_hash {entry.PrevHash.ToString()[..12]}... entry_hash {entry.EntryHash.ToString()[..12]}..."
                );
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        await History.AsAdminAsync(
            stack,
            $"UPDATE ledger_head SET seq = {head.Seq}, entry_hash = 0x{head.Hash} WHERE id = 1;",
            cancellationToken
        );

        Terminal.Step(
            "Oracle: the rewritten chain is linked from genesis to the new head (plain SQL)"
        );
        var rewritten = await Oracle.LedgerAsync(
            stack.Database.VerifierConnectionString,
            cancellationToken
        );
        var links = await Oracle.ScalarAsync<int>(
            stack.Database.VerifierConnectionString,
            "SELECT COUNT(*) FROM ledger AS l JOIN ledger AS p ON p.seq = l.seq - 1 WHERE l.prev_hash = p.entry_hash",
            cancellationToken
        );
        var contiguous = rewritten.Select((r, i) => r.Seq == i + 1).All(x => x);
        var newHead = rewritten[^1].Seq;
        Terminal.Line(
            $"{rewritten.Count} rows, seq 1..{newHead}, {links} of {newHead - 1} prev_hash links match"
        );
        context.Check(
            Consistent,
            contiguous && links == newHead - 1 && newHead == history.Head - 1,
            $"{rewritten.Count} rows, contiguous {contiguous}, {links} links of {newHead - 1}, head {newHead}"
        );

        Terminal.Step("custody verify");
        var verify = await stack.Cli.VerifyAsync(cancellationToken);
        var expected = Oracle.ExpectedAfterRewrite(first, history.CheckpointSeqs, newHead);
        context.Check(
            Mismatch,
            verify.ExitCode == 1 && verify.Lines.SequenceEqual(expected),
            $"rewritten from seq {first}; exit {verify.ExitCode}: {string.Join(" | ", verify.Lines)} (oracle: {string.Join(" | ", expected)})"
        );
    }
}
