using System.Collections.Concurrent;
using System.Diagnostics;
using CustodyLog.Proof.Scenarios.Support;
using CustodyLog.ServiceDefaults;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Proof.Scenarios;

/// <summary>
/// Scenario 2: an administrator with sa rights finds the append-only trigger in the way, disables it and
/// changes who signed one entry. <c>custody verify</c> names the row (<c>content-changed at seq N</c>) and
/// reports the checkpoint above it as unverifiable; exit 1. Then automatic signing is switched on and the app
/// appends one more entry: the worker's checkpoint job verifies before it signs and refuses, so no checkpoint
/// above the damage is written. Oracle: the checkpoint blobs listed directly and the seq that was edited give
/// the expected lines (docs/ledger-encoding.md section 9).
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
    public const string SigningRefused =
        "automatic signing on, one more append: the checkpoint job refuses (ledger verification failed: content-changed at seq N) and no checkpoint above the damage is written";

    private const int SchedulerIntervalSeconds = 1;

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

        await CheckSigningRefusedAsync(context, stack, history, seq, cancellationToken);
    }

    /// <summary>
    /// The worker's checkpoint scheduler runs every second while the app appends one more entry on top of the
    /// edited history. The stored hashes at the checkpoint seqs are intact, so only a job that verifies the
    /// whole snapshot refuses. Evidence: the scheduler's <c>checkpoint.run</c> spans after the append, the
    /// checkpoint blobs listed directly (unchanged), and one <c>custody checkpoint</c> run.
    /// </summary>
    private static async Task CheckSigningRefusedAsync(
        ScenarioContext context,
        CustodyStack stack,
        BuiltHistory history,
        int seq,
        CancellationToken cancellationToken
    )
    {
        var expectedFinding = $"content-changed at seq {seq}";
        var runs = new ConcurrentQueue<(DateTime Start, string Outcome, string Finding)>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CustodyTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "checkpoint.run")
                {
                    runs.Enqueue(
                        (
                            activity.StartTimeUtc,
                            activity.GetTagItem("custody.outcome") as string ?? "none",
                            activity.GetTagItem("custody.finding") as string ?? ""
                        )
                    );
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        Terminal.Step(
            $"Automatic signing on: the worker's checkpoint job runs every {SchedulerIntervalSeconds} s"
        );
        await stack.StopWorkerAsync();
        await stack.StartWorkerAsync(SchedulerIntervalSeconds, cancellationToken);

        Terminal.Step("The app appends one more entry on top of the edited history");
        // Activity start times come from the system clock, so the cut-off does too.
        var appendedAt = TimeProvider.System.GetUtcNow().UtcDateTime;
        using (var ana = new CustodyApi(stack.Api, "officer-ana"))
        {
            await ana.RegisterAsync("CASE-2026-0042", "USB drive, black, serial SYN-0003");
        }

        // Two complete scheduler runs that started after the append.
        IReadOnlyList<(DateTime Start, string Outcome, string Finding)> after = [];
        try
        {
            await Oracle.WaitUntilAsync(
                () =>
                {
                    after = [.. runs.Where(r => r.Start > appendedAt)];
                    return Task.FromResult(after.Count >= 2);
                },
                TimeSpan.FromSeconds(30),
                "two checkpoint runs after the append",
                cancellationToken
            );
        }
        catch (TimeoutException ex)
        {
            Terminal.Bad(ex.Message);
        }

        await stack.StopWorkerAsync();
        foreach (var run in after)
        {
            Terminal.Line($"checkpoint.run  outcome {run.Outcome}  {run.Finding}");
        }

        var schedulerRefused =
            after.Count >= 2
            && after.All(r => r.Outcome == "VerificationFailed" && r.Finding == expectedFinding);

        var checkpoints = await Oracle.CheckpointsAsync(stack.Checkpoints, cancellationToken);
        var unchanged = checkpoints.Select(c => c.Seq).SequenceEqual(history.CheckpointSeqs);
        if (unchanged)
        {
            Terminal.Good(
                $"checkpoint blobs unchanged: seq {string.Join(", ", history.CheckpointSeqs)}"
            );
        }

        Terminal.Step("custody checkpoint (the same job, run once by hand)");
        var manual = await stack.Cli.CheckpointAsync(cancellationToken);
        var expectedLine = $"not written: ledger verification failed: {expectedFinding}";
        var manualRefused = manual.ExitCode == 1 && manual.Lines.SequenceEqual([expectedLine]);
        var afterManual = await Oracle.CheckpointsAsync(stack.Checkpoints, cancellationToken);
        unchanged &= afterManual.Select(c => c.Seq).SequenceEqual(history.CheckpointSeqs);

        context.Check(
            SigningRefused,
            schedulerRefused && unchanged && manualRefused,
            $"edited seq {seq}; scheduler runs after the append: {string.Join(" | ", after.Select(r => $"{r.Outcome} {r.Finding}"))}; "
                + $"checkpoint blobs: {string.Join(", ", afterManual.Select(c => c.Seq))} (before: {string.Join(", ", history.CheckpointSeqs)}); "
                + $"custody checkpoint exit {manual.ExitCode}: {string.Join(" | ", manual.Lines)} (expected exit 1: {expectedLine})"
        );
    }
}
