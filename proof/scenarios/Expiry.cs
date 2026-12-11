using CustodyLog.Adapters.Broker;
using CustodyLog.Proof.Scenarios.Support;
using CustodyLog.Testing;

namespace CustodyLog.Proof.Scenarios;

/// <summary>
/// Scenario 4: a handover nobody accepts expires on its own at the contract minimum of 30 s: the worker's
/// scheduled message arrives, <c>HandoverExpired</c> is appended by <c>system:expiry</c> and custody stays with
/// the sender. A second handover accepted before its time has the same scheduled message (never cancelled);
/// its delivery is a no-op. Oracle: plain SQL over the ledger, the worker's outcome for each message id,
/// an empty dead-letter subqueue, and <c>custody verify</c> ok.
/// </summary>
internal sealed class Expiry : IScenario
{
    public const string Expires =
        "an unaccepted handover expires on its own: one HandoverExpired by system:expiry, not before expiresAt";
    public const string StaysWithSender = "after the expiry the sender still holds the item";
    public const string AcceptedUntouched =
        "the accepted handover's expiry message is a no-op: no HandoverExpired, still accepted, holder unchanged";
    public const string VerifyOk = "custody verify ok after the expiry (exit 0)";
    public const string Outcomes =
        "the worker reports per message id: the laptop's message Expired once, the phone's message NoOp once";
    public const string NoDeadLetters = "the expiry queue's dead-letter subqueue is empty";

    private const int ExpiresIn = 30;

    public string Name => "expiry";

    public async Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Terminal.Title("expiry: a handover nobody accepts expires on its own");
        var stack = await CustodyStack.StartAsync(
            context,
            new StackOptions(CheckpointIntervalSeconds: 2),
            cancellationToken
        );
        using var ana = new CustodyApi(stack.Api, "officer-ana");
        using var ben = new CustodyApi(stack.Api, "clerk-ben", "evidence-room");

        Terminal.Step(
            $"officer-ana hands a laptop to the evidence room, expiring in {ExpiresIn} s"
        );
        var laptop = await ana.RegisterAsync("CASE-2026-0042", "Laptop, grey, serial SYN-0001");
        var pending = await ana.RequestAsync(laptop.Id, "unit", "evidence-room", ExpiresIn);
        var expiresAt = pending.Text("expiresAt");

        Terminal.Step("A phone goes the same way, and clerk-ben accepts that one right away");
        var phone = await ana.RegisterAsync("CASE-2026-0042", "Phone, black, serial SYN-0002");
        var accepted = await ana.RequestAsync(phone.Id, "unit", "evidence-room", ExpiresIn);
        await ben.AcceptAsync(accepted.Id);
        Terminal.Note(
            "both requests have a scheduled expiry message; accepting does not cancel it"
        );

        Terminal.Step($"Nobody accepts the laptop; wait for expiresAt ({expiresAt})");
        var started = TimeProvider.System.GetTimestamp();
        await Oracle.WaitUntilAsync(
            async () =>
                await CountAsync(stack, "HandoverExpired", pending.Id, cancellationToken) > 0,
            TimeSpan.FromSeconds(120),
            "HandoverExpired for the laptop",
            cancellationToken
        );
        Terminal.Line(
            $"HandoverExpired appended after {TimeProvider.System.GetElapsedTime(started).TotalSeconds:F0} s"
        );
        var outcomes = stack.ExpiryOutcomes;
        await Oracle.WaitUntilAsync(
            () =>
                Task.FromResult(
                    outcomes.For(pending.Id).Any(h => h.Outcome == ExpiryOutcomeKind.Expired)
                        && outcomes.For(accepted.Id).Any(h => h.Outcome == ExpiryOutcomeKind.NoOp)
                ),
            TimeSpan.FromSeconds(60),
            "the worker's outcome for both expiry messages",
            cancellationToken
        );
        Terminal.Line($"laptop messages: {outcomes.Describe(pending.Id)}");
        Terminal.Line($"phone messages: {outcomes.Describe(accepted.Id)}");
        var deadLetters = await ExpiryOutcomeRecorder.PeekDeadLettersAsync(
            stack.Broker.ConnectionString,
            BrokerFixture.ExpiryQueue,
            cancellationToken
        );
        Terminal.Line($"dead-letter subqueue: {deadLetters.Count} message(s)");
        context.Check(
            Outcomes,
            SettledOnce(outcomes, pending.Id, ExpiryOutcomeKind.Expired)
                && SettledOnce(outcomes, accepted.Id, ExpiryOutcomeKind.NoOp),
            $"laptop: {outcomes.Describe(pending.Id)}; phone: {outcomes.Describe(accepted.Id)}"
        );
        context.Check(
            NoDeadLetters,
            deadLetters.Count == 0,
            $"{deadLetters.Count} dead-lettered: {string.Join(", ", deadLetters.Select(m => m.MessageId))}"
        );

        Terminal.Step("What the API and the ledger say");
        var pendingNow = await ana.GetAsync($"/handovers/{pending.Id}");
        var laptopNow = await ana.GetAsync($"/items/{laptop.Id}");
        var acceptedNow = await ana.GetAsync($"/handovers/{accepted.Id}");
        var phoneNow = await ana.GetAsync($"/items/{phone.Id}");

        Terminal.Command(
            "sql> SELECT seq, kind, actor, occurred_at FROM ledger WHERE kind = 'HandoverExpired'"
        );
        var ledger = await Oracle.LedgerAsync(
            stack.Database.VerifierConnectionString,
            cancellationToken
        );
        var expired = ledger
            .Where(r =>
                r.Kind == "HandoverExpired"
                && r.PayloadJson.Contains(pending.Id.ToString(), StringComparison.Ordinal)
            )
            .ToList();
        foreach (var row in ledger.Where(r => r.Kind == "HandoverExpired"))
        {
            Terminal.Line($"{row.Seq} | {row.Kind} | {row.Actor} | {row.OccurredAt:O}");
        }

        var notBefore =
            expired.Count == 1
            && expired[0].OccurredAt
                >= DateTime.Parse(
                    expiresAt,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal
                );
        context.Check(
            Expires,
            expired.Count == 1
                && expired[0].Actor == "system:expiry"
                && notBefore
                && pendingNow.Text("status") == "expired",
            $"{expired.Count} HandoverExpired, actor {expired.FirstOrDefault()?.Actor}, at {expired.FirstOrDefault()?.OccurredAt:O} (expiresAt {expiresAt}), status {pendingNow.Text("status")}"
        );
        var laptopHolder = Holder(laptopNow);
        context.Check(
            StaysWithSender,
            laptopHolder == "officer-ana",
            $"laptop holder {laptopHolder}"
        );

        var acceptedExpiries = ledger.Count(r =>
            r.Kind == "HandoverExpired"
            && r.PayloadJson.Contains(accepted.Id.ToString(), StringComparison.Ordinal)
        );
        var phoneHolder = Holder(phoneNow);
        context.Check(
            AcceptedUntouched,
            acceptedExpiries == 0
                && acceptedNow.Text("status") == "accepted"
                && phoneHolder == "clerk-ben",
            $"{acceptedExpiries} HandoverExpired, status {acceptedNow.Text("status")}, phone holder {phoneHolder}"
        );

        Terminal.Step("The worker signs the head; custody verify");
        await Oracle.WaitForCheckpointAsync(
            stack.Checkpoints,
            ledger[^1].Seq,
            TimeSpan.FromSeconds(30),
            cancellationToken
        );
        var verify = await stack.Cli.VerifyAsync(cancellationToken);
        context.Check(
            VerifyOk,
            verify.ExitCode == 0 && verify.Lines.SequenceEqual(["ok"]),
            $"exit {verify.ExitCode}: {string.Join(" | ", verify.Lines)}"
        );
    }

    private static string? Holder(ApiResponse item) =>
        item.Body.GetProperty("holder").GetProperty("personId").GetString();

    private static Task<int> CountAsync(
        CustodyStack stack,
        string kind,
        Guid handoverId,
        CancellationToken cancellationToken
    ) =>
        Oracle.ScalarAsync<int>(
            stack.Database.VerifierConnectionString,
            "SELECT COUNT(*) FROM ledger WHERE kind = @kind AND payload_json LIKE '%' + @id + '%'",
            cancellationToken,
            ("@kind", kind),
            ("@id", handoverId.ToString())
        );

    /// <summary>
    /// Exactly one message for the handover ended with <paramref name="kind"/>; the only other outcomes are
    /// early deliveries that were put back (broker clock ahead of the database clock).
    /// </summary>
    private static bool SettledOnce(
        ExpiryOutcomeRecorder outcomes,
        Guid handoverId,
        ExpiryOutcomeKind kind
    )
    {
        var handled = outcomes.For(handoverId);
        return handled.Count(h => h.Outcome == kind) == 1
            && handled.All(h => h.Outcome == kind || h.Outcome == ExpiryOutcomeKind.Rescheduled)
            && handled[0].MessageId == ExpiryOutcomeRecorder.FirstMessageId(handoverId);
    }
}
