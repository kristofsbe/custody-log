using CustodyLog.Testing;

namespace CustodyLog.Cli.Tests;

/// <summary>
/// <c>custody verify</c> on a real database and blob emulator: the chain is written with core's ChainAppender,
/// checkpoints at seq 4 and 8 by <c>custody checkpoint</c>, then the owner (sa) tampers with the ledger with
/// the append-only trigger disabled, or someone edits a checkpoint blob. Database-level versions of proof
/// scenarios 2 (edit located) and 3 (truncation and rewrite detected against a checkpoint).
/// </summary>
public sealed class VerifyTamperTests(DatabaseFixture server, BlobStoreFixture blobs)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Entries 1..10 with checkpoints at 4 and 8.</summary>
    private async Task<World> ChainWithCheckpointsAsync()
    {
        var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(4);
        Assert.Equal(["checkpoint written: seq 4"], (await world.CheckpointAsync()).Lines);
        await world.AppendAsync(4);
        Assert.Equal(["checkpoint written: seq 8"], (await world.CheckpointAsync()).Lines);
        await world.AppendAsync(2);
        return world;
    }

    [Fact]
    public async Task UntamperedChainIsOkWithTheTailUnanchored()
    {
        using var world = await ChainWithCheckpointsAsync();
        var run = await world.VerifyAsync();
        Assert.Equal(["ok", "unanchored: seq 9..10"], run.Lines);
        Assert.Equal(0, run.ExitCode);

        Assert.Equal(["checkpoint written: seq 10"], (await world.CheckpointAsync()).Lines);
        run = await world.VerifyAsync();
        Assert.Equal(["ok"], run.Lines);
        Assert.Equal(0, run.ExitCode);
    }

    [Fact]
    public async Task EditedPayloadIsLocated()
    {
        using var world = await ChainWithCheckpointsAsync();
        await world.TamperAsync(
            """UPDATE [ledger] SET [payload_json] = N'{"caseRef":"CASE-2026-0007","description":"Laptop 7, black"}' WHERE [seq] = 7;"""
        );
        var run = await world.VerifyAsync();
        Assert.Equal(
            [
                "content-changed at seq 7",
                "unverifiable: checkpoint seq 8 (first damage at seq 7)",
                "unanchored: seq 5..10",
            ],
            run.Lines
        );
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task NonCanonicalPayloadIsLocated()
    {
        using var world = await ChainWithCheckpointsAsync();
        // Same meaning, different text: a space after the colon.
        await world.TamperAsync(
            """UPDATE [ledger] SET [payload_json] = REPLACE([payload_json], N'"caseRef":', N'"caseRef": ') WHERE [seq] = 7;"""
        );
        var run = await world.VerifyAsync();
        Assert.Equal(
            [
                "non-canonical payload at seq 7",
                "unverifiable: checkpoint seq 8 (first damage at seq 7)",
                "unanchored: seq 5..10",
            ],
            run.Lines
        );
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task ActorChangedOnlyInCaseIsLocated()
    {
        using var world = await ChainWithCheckpointsAsync();
        // Ordinal identities: Officer-Ana is a different person from officer-ana (binary collation).
        await world.TamperAsync(
            "UPDATE [ledger] SET [actor] = N'Officer-Ana' WHERE [seq] = 7 AND [actor] = N'officer-ana';"
        );
        var run = await world.VerifyAsync();
        Assert.Equal("content-changed at seq 7", run.Lines[0]);
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task ForgedHashesAreLocated()
    {
        using var world = await ChainWithCheckpointsAsync();
        await world.TamperAsync(
            "UPDATE [ledger] SET [entry_hash] = HASHBYTES('SHA2_256', N'forged') WHERE [seq] = 7;"
        );
        var run = await world.VerifyAsync();
        Assert.Equal("content-changed at seq 7", run.Lines[0]);

        using var other = await ChainWithCheckpointsAsync();
        await other.TamperAsync(
            "UPDATE [ledger] SET [prev_hash] = HASHBYTES('SHA2_256', N'forged') WHERE [seq] = 8;"
        );
        run = await other.VerifyAsync();
        Assert.Equal(
            [
                "link-broken at seq 8",
                "unverifiable: checkpoint seq 8 (first damage at seq 8)",
                "unanchored: seq 5..10",
            ],
            run.Lines
        );
    }

    [Fact]
    public async Task DeletedMiddleRowIsLocated()
    {
        using var world = await ChainWithCheckpointsAsync();
        await world.TamperAsync("DELETE FROM [ledger] WHERE [seq] = 5;");
        var run = await world.VerifyAsync();
        Assert.Equal(
            [
                "missing seq 5",
                "unverifiable: checkpoint seq 8 (first damage at seq 5)",
                "unanchored: seq 5..10",
            ],
            run.Lines
        );
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task TruncatedTailConflictsWithTheCheckpoint()
    {
        using var world = await ChainWithCheckpointsAsync();
        await world.TamperAsync("DELETE FROM [ledger] WHERE [seq] >= 7;");
        var run = await world.VerifyAsync();
        Assert.Equal(["checkpoint-mismatch at seq 8", "unanchored: seq 5..6"], run.Lines);
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task TruncatedAndRecomputedChainConflictsWithTheCheckpoint()
    {
        using var world = await ChainWithCheckpointsAsync();
        // Delete from seq 6 and write a consistent new history 6..9: the chain walk passes.
        await world.TruncateAndRewriteAsync(fromSeq: 6, count: 4);
        var run = await world.VerifyAsync();
        Assert.Equal(["checkpoint-mismatch at seq 8", "unanchored: seq 5..9"], run.Lines);
        Assert.Equal(1, run.ExitCode);

        // The checkpoint job refuses to sign the rewritten head over the existing checkpoint.
        var job = await world.CheckpointAsync();
        Assert.Equal(1, job.ExitCode);
        Assert.Equal(
            [
                "not written: the ledger head (seq 9) conflicts with checkpoint seq 8; run custody verify",
            ],
            job.Lines
        );
    }

    [Fact]
    public async Task EditedCheckpointBlobHasABadSignature()
    {
        using var world = await ChainWithCheckpointsAsync();
        var blob = world.ContainerClient.GetBlobClient("checkpoints/00000000000000000008.json");
        var document = (await blob.DownloadContentAsync(Ct)).Value.Content.ToString();
        var edited = document.Replace(
            "\"signedAt\":\"2026-03-14T10:44",
            "\"signedAt\":\"2026-03-14T10:45",
            StringComparison.Ordinal
        );
        Assert.NotEqual(document, edited);
        await blob.UploadAsync(BinaryData.FromString(edited), overwrite: true, Ct);

        var run = await world.VerifyAsync();
        Assert.Equal(["bad-signature checkpoint seq 8", "unanchored: seq 5..10"], run.Lines);
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task UntrustedKeyMakesEveryCheckpointBad()
    {
        using var world = await ChainWithCheckpointsAsync();
        using var stranger = await World.CreateAsync(server, blobs);
        var run = await world.RunAsync(
            "verify",
            "--sql",
            world.Database.VerifierConnectionString,
            "--blob",
            world.BlobConnectionString,
            "--container",
            world.Container,
            "--public-key",
            stranger.PublicKeyPath
        );
        Assert.Equal(
            [
                "bad-signature checkpoint seq 4",
                "bad-signature checkpoint seq 8",
                "unanchored: seq 1..10",
            ],
            run.Lines
        );
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task JsonAndColorOutput()
    {
        using var world = await ChainWithCheckpointsAsync();
        await world.TamperAsync("DELETE FROM [ledger] WHERE [seq] = 5;");

        var json = await world.VerifyAsync("--json");
        Assert.Equal(
            [
                """{"ok":false,"exitCode":1,"lines":["missing seq 5","unverifiable: checkpoint seq 8 (first damage at seq 5)","unanchored: seq 5..10"]}""",
            ],
            json.Lines
        );
        Assert.Equal(1, json.ExitCode);

        var colored = await world.VerifyAsync("--color", "always");
        Assert.Equal(
            [
                "\u001b[31mmissing seq 5\u001b[0m",
                "\u001b[31munverifiable: checkpoint seq 8 (first damage at seq 5)\u001b[0m",
                "\u001b[33munanchored: seq 5..10\u001b[0m",
            ],
            colored.Lines
        );
    }
}
