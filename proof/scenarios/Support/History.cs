using CustodyLog.Adapters.Sql;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>The history the tamper scenarios start from: entries 1..head, checkpoints at 3 and 7.</summary>
internal sealed record BuiltHistory(
    IReadOnlyList<OracleCheckpoint> Checkpoints,
    IReadOnlyList<OracleRow> Ledger,
    CliResult Verify
)
{
    public long Head => Ledger[^1].Seq;

    public IReadOnlyList<long> CheckpointSeqs => [.. Checkpoints.Select(c => c.Seq)];

    /// <summary>What <c>custody verify</c> must print for the untouched history.</summary>
    public IReadOnlyList<string> ExpectedUntouched =>
        Head > CheckpointSeqs.DefaultIfEmpty(0).Max()
            ? ["ok", $"unanchored: seq {CheckpointSeqs.DefaultIfEmpty(0).Max() + 1}..{Head}"]
            : ["ok"];

    /// <summary>Every checkpoint blob names the stored entry hash at its seq (checked before tampering).</summary>
    public bool CheckpointsMatchLedger =>
        Checkpoints.Count == 2
        && Checkpoints.All(c =>
            Ledger.Any(r => r.Seq == c.Seq && r.EntryHashHex == c.HeadHash)
        );

    public string CheckpointDetail =>
        string.Join(
            "; ",
            Checkpoints.Select(c =>
                $"checkpoint {c.Seq} headHash {c.HeadHash[..16]}... ledger {Ledger.FirstOrDefault(r => r.Seq == c.Seq)?.EntryHashHex[..16]}..."
            )
        );
}

/// <summary>
/// Builds the story's history through the API: a seized laptop goes to the evidence room and on to the lab, a
/// phone follows. The checkpoint job (run here with <c>custody checkpoint</c>, as the worker runs it on a
/// schedule) signs the head at seq 3 and seq 7; three more entries stay unanchored. Then
/// <c>custody verify</c> on the untouched history.
/// </summary>
internal static class History
{
    public static async Task<BuiltHistory> BuildAsync(
        CustodyStack stack,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(stack);
        using var ana = new CustodyApi(stack.Api, "officer-ana");
        using var ben = new CustodyApi(stack.Api, "clerk-ben", "evidence-room");
        using var dan = new CustodyApi(stack.Api, "clerk-dan", "evidence-room");
        using var cem = new CustodyApi(stack.Api, "lab-cem", "forensic-lab");
        using var eva = new CustodyApi(stack.Api, "clerk-eva", "court");

        Terminal.Step("officer-ana registers a seized laptop and hands it to the evidence room");
        var laptop = await ana.RegisterAsync("CASE-2026-0042", "Laptop, grey, serial SYN-0001");
        var toRoom = await ana.RequestAsync(laptop.Id, "unit", "evidence-room");
        await ben.AcceptAsync(toRoom.Id);

        Terminal.Step("The checkpoint job signs the head (the worker runs it on a schedule)");
        await RequireCheckpointAsync(stack, cancellationToken);

        Terminal.Step("The laptop goes to the forensic lab; a seized phone is registered");
        var toLab = await ben.RequestAsync(laptop.Id, "person", "lab-cem");
        await cem.AcceptAsync(toLab.Id);
        var phone = await ana.RegisterAsync("CASE-2026-0042", "Phone, black, serial SYN-0002");
        var phoneToRoom = await ana.RequestAsync(phone.Id, "unit", "evidence-room");
        await RequireCheckpointAsync(stack, cancellationToken);

        Terminal.Step("Three more entries after the last checkpoint");
        await dan.AcceptAsync(phoneToRoom.Id);
        var toCourt = await cem.RequestAsync(laptop.Id, "unit", "court");
        await eva.AcceptAsync(toCourt.Id);

        Terminal.Step("custody verify on the untouched history");
        var checkpoints = await Oracle.CheckpointsAsync(stack.Checkpoints, cancellationToken);
        foreach (var checkpoint in checkpoints)
        {
            Terminal.Line(
                $"checkpoints/{checkpoint.Seq:D20}.json  seq {checkpoint.Seq}  signed at {checkpoint.SignedAt}"
            );
        }

        var verify = await stack.Cli.VerifyAsync(cancellationToken);
        var ledger = await Oracle.LedgerAsync(
            stack.Database.VerifierConnectionString,
            cancellationToken
        );
        return new BuiltHistory(checkpoints, ledger, verify);
    }

    private static async Task RequireCheckpointAsync(
        CustodyStack stack,
        CancellationToken cancellationToken
    )
    {
        var run = await stack.Cli.CheckpointAsync(cancellationToken);
        if (run.ExitCode != 0)
        {
            throw new InvalidOperationException($"custody checkpoint exited {run.ExitCode}");
        }
    }

    /// <summary>Runs <paramref name="sql"/> as sa (the database owner of the threat model); returns the affected rows.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA2100",
        Justification = "Constant tamper statements written by the scenarios."
    )]
    public static async Task<int> AsAdminAsync(
        CustodyStack stack,
        string sql,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(stack);
        Terminal.Command($"sqlcmd -U sa -Q \"{sql}\"");
        await using var connection = new SqlConnection(stack.Database.AdminConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        Terminal.Line($"({rows} row{(rows == 1 ? "" : "s")} affected)");
        return rows;
    }

    /// <summary>The append-only trigger's name, for the tamper statements.</summary>
    public const string Trigger = CustodySchema.LedgerAppendOnlyTrigger;
}
