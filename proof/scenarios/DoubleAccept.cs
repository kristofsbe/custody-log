using System.Net;
using CustodyLog.Proof.Scenarios.Support;

namespace CustodyLog.Proof.Scenarios;

/// <summary>
/// Scenario 1: a laptop is handed to the evidence room and several clerks of that unit accept at the same
/// moment (2, then 8 on a second item). Exactly one 200, the rest 409 already-resolved. Oracle: a plain SQL
/// query of the ledger (one HandoverAccepted per handover, by the winner) and <c>custody verify</c> ok
/// against the worker's signed checkpoint.
/// </summary>
internal sealed class DoubleAccept : IScenario
{
    public const string TwoAccepts =
        "2 clerks accept at the same moment: exactly one 200, one 409 already-resolved";
    public const string EightAccepts =
        "8 clerks accept at the same moment: exactly one 200, seven 409 already-resolved";
    public const string OneLedgerEntry =
        "oracle: SQL ledger holds exactly one HandoverAccepted per handover, by the 200 caller";
    public const string WinnerHolds = "API: the winner holds the item";
    public const string VerifyOk = "custody verify ok against the worker's checkpoint (exit 0)";

    private const string Unit = "evidence-room";

    public string Name => "double-accept";

    public async Task RunAsync(ScenarioContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Terminal.Title("double-accept: only one officer can accept a handover");
        var stack = await CustodyStack.StartAsync(
            context,
            new StackOptions(CheckpointIntervalSeconds: 2),
            cancellationToken
        );
        using var ana = new CustodyApi(stack.Api, "officer-ana");

        var rounds = new List<(Guid ItemId, Guid HandoverId, string Winner)>();
        foreach (
            var (callers, assertion, label) in new[]
            {
                (2, TwoAccepts, "laptop"),
                (8, EightAccepts, "phone"),
            }
        )
        {
            Terminal.Step($"officer-ana registers a {label} and hands it over to unit {Unit}");
            var item = await ana.RegisterAsync(
                $"CASE-2026-{context.Random.Next(1000, 9999)}",
                label == "laptop"
                    ? "Laptop, grey, serial SYN-0001"
                    : "Phone, black, serial SYN-0002"
            );
            var request = await ana.RequestAsync(item.Id, "unit", Unit);

            Terminal.Step($"{callers} clerks of {Unit} press accept at the same moment");
            var clerks = Enumerable
                .Range(1, callers)
                .Select(i => $"clerk-{label}-{i:D2}")
                .OrderBy(_ => context.Random.Next())
                .ToList();
            var responses = await AcceptTogetherAsync(stack.Api, clerks, request.Id);
            for (var i = 0; i < clerks.Count; i++)
            {
                Terminal.Line($"{clerks[i]}: POST /handovers/{request.Id}/accept");
                CustodyApi.Print(responses[i]);
            }

            var winners = responses
                .Select((r, i) => (Response: r, Clerk: clerks[i]))
                .Where(x => x.Response.Status == HttpStatusCode.OK)
                .ToList();
            var losers = responses.Count(r =>
                r.Status == HttpStatusCode.Conflict
                && r.ProblemType == ApiResponse.AlreadyResolved
                && r.Text("resolution") == "accepted"
            );
            context.Check(
                assertion,
                winners.Count == 1 && losers == callers - 1,
                $"200 x {winners.Count}, 409 already-resolved x {losers} of {callers}"
            );
            rounds.Add((item.Id, request.Id, winners.Count == 1 ? winners[0].Clerk : ""));
        }

        Terminal.Step("Oracle: count HandoverAccepted entries with plain SQL (verifier login)");
        var details = new List<string>();
        var oneEach = true;
        foreach (var (itemId, handoverId, winner) in rounds)
        {
            var sql =
                "SELECT COUNT(*) FROM ledger WHERE kind = 'HandoverAccepted' AND payload_json LIKE '%' + @id + '%'";
            Terminal.Command(
                $"sql> SELECT COUNT(*), MIN(actor) FROM ledger WHERE kind = 'HandoverAccepted' AND payload_json LIKE '%{handoverId}%'"
            );
            var count = await Oracle.ScalarAsync<int>(
                stack.Database.VerifierConnectionString,
                sql,
                cancellationToken,
                ("@id", handoverId.ToString())
            );
            var actor =
                count == 0
                    ? ""
                    : await Oracle.ScalarAsync<string>(
                        stack.Database.VerifierConnectionString,
                        "SELECT MIN(actor) FROM ledger WHERE kind = 'HandoverAccepted' AND payload_json LIKE '%' + @id + '%'",
                        cancellationToken,
                        ("@id", handoverId.ToString())
                    );
            Terminal.Line($"{count} | {actor}");
            oneEach &= count == 1 && actor == winner;
            details.Add($"handover {handoverId}: {count} entry by {actor} (200 caller {winner})");
        }

        context.Check(OneLedgerEntry, oneEach, string.Join("; ", details));

        Terminal.Step("Who holds the items now?");
        var holders = new List<string>();
        var winnerHolds = true;
        foreach (var (itemId, _, winner) in rounds)
        {
            var item = await ana.GetAsync($"/items/{itemId}");
            var holder = item.Body.GetProperty("holder").GetProperty("personId").GetString();
            winnerHolds &= holder == winner;
            holders.Add($"{itemId}: {holder}");
        }

        context.Check(WinnerHolds, winnerHolds, string.Join("; ", holders));

        Terminal.Step(
            "The worker signs a checkpoint of the head; custody verify checks the whole history"
        );
        var ledger = await Oracle.LedgerAsync(
            stack.Database.VerifierConnectionString,
            cancellationToken
        );
        var head = ledger[^1].Seq;
        var checkpoint = await Oracle.WaitForCheckpointAsync(
            stack.Checkpoints,
            head,
            TimeSpan.FromSeconds(30),
            cancellationToken
        );
        Terminal.Line($"checkpoints/{head:D20}.json signed at {checkpoint.SignedAt}");
        var verify = await stack.Cli.VerifyAsync(cancellationToken);
        context.Check(
            VerifyOk,
            verify.ExitCode == 0 && verify.Lines.SequenceEqual(["ok"]),
            $"exit {verify.ExitCode}: {string.Join(" | ", verify.Lines)}"
        );
    }

    /// <summary>
    /// Builds one client per clerk, then releases all accepts together from a barrier; each runs its own
    /// transaction on its own connection.
    /// </summary>
    private static async Task<ApiResponse[]> AcceptTogetherAsync(
        ApiHost api,
        IReadOnlyList<string> clerks,
        Guid handoverId
    )
    {
        var clients = clerks.Select(c => new CustodyApi(api, c, Unit)).ToList();
        try
        {
            var ready = 0;
            var start = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var allReady = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var calls = clients
                .Select(client =>
                    Task.Run(async () =>
                    {
                        if (Interlocked.Increment(ref ready) == clients.Count)
                        {
                            allReady.SetResult();
                        }

                        await start.Task;
                        return await client.AcceptAsync(handoverId, print: false);
                    })
                )
                .ToList();
            await allReady.Task;
            start.SetResult();
            return await Task.WhenAll(calls);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }
}
