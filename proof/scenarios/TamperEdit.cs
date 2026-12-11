using CustodyLog.Proof.Scenarios.Support;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Proof.Scenarios;

/// <summary>
/// Scenario 2: an administrator with sa rights finds the append-only trigger in the way, disables it and
/// changes who signed one entry. <c>custody verify</c> names the row (<c>content-changed at seq N</c>) and
/// reports the checkpoint above it as unverifiable; exit 1. Oracle: the checkpoint blobs listed directly and
/// the seq that was edited give the expected lines (docs/ledger-encoding.md section 9).
/// </summary>
internal sealed class TamperEdit : IScenario
{
    public const string Untouched =
        "untouched history: custody verify ok, entries after the last checkpoint unanchored (exit 0)";
    public const string CheckpointsMatch =
        "oracle: checkpoint blobs at seq 3 and 7 hold the stored entry hash at those seqs";
    public const string TriggerBlocks = "append-only trigger rejects the edit while it is enabled";
    public const string EditLocated =
        "custody verify names the edited row: content-changed at seq N, checkpoint above it unverifiable (exit 1)";

    public string Name => "tamper-edit";

    public async Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Terminal.Title("tamper-edit: an edited entry is found and named");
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
        context.Check(CheckpointsMatch, history.CheckpointsMatchLedger, history.CheckpointDetail);

        // The seed picks the row: any entry the checkpoint at 7 covers.
        var seq = context.Random.Next(1, (int)history.CheckpointSeqs.Max() + 1);
        var row = history.Ledger.Single(r => r.Seq == seq);
        Terminal.Step($"An administrator with sa rights changes who signed entry {seq}");
        Terminal.Note($"entry {seq}: {row.Kind} by {row.Actor}");
        var edit = $"UPDATE ledger SET actor = N'officer-eve' WHERE seq = {seq};";
        int? blockedBy = null;
        try
        {
            await History.AsAdminAsync(stack, edit, cancellationToken);
        }
        catch (SqlException ex)
        {
            blockedBy = ex.Number;
            Terminal.Bad($"Msg {ex.Number}: {ex.Message}");
        }

        context.Check(
            TriggerBlocks,
            blockedBy == Adapters.Sql.CustodySchema.AppendOnlyErrorNumber,
            $"sa UPDATE with the trigger enabled: error {blockedBy?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}"
        );

        Terminal.Note("database controls alone are not enough: sa can switch the trigger off");
        await History.AsAdminAsync(
            stack,
            $"DISABLE TRIGGER {History.Trigger} ON ledger; {edit} ENABLE TRIGGER {History.Trigger} ON ledger;",
            cancellationToken
        );

        Terminal.Step("custody verify");
        var verify = await stack.Cli.VerifyAsync(cancellationToken);
        var expected = Oracle.ExpectedAfterEdit(seq, history.CheckpointSeqs, history.Head);
        context.Check(
            EditLocated,
            verify.ExitCode == 1 && verify.Lines.SequenceEqual(expected),
            $"edited seq {seq}; exit {verify.ExitCode}: {string.Join(" | ", verify.Lines)} (oracle: {string.Join(" | ", expected)})"
        );
    }
}
