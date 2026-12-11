using CustodyLog.Testing;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Cli.Tests;

/// <summary>Command line handling, exit code 2 and secrets that must never be printed.</summary>
public sealed class CliTests(DatabaseFixture server, BlobStoreFixture blobs)
{
    [Fact]
    public async Task NoTrustedKeysCannotRun()
    {
        using var world = await World.CreateAsync(server, blobs);
        var run = await world.RunAsync(
            "verify",
            "--sql",
            world.Database.VerifierConnectionString,
            "--blob",
            world.BlobConnectionString,
            "--container",
            world.Container
        );
        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Lines);
        Assert.Contains("no trusted keys configured", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrivateKeyIsNotATrustedKey()
    {
        using var world = await World.CreateAsync(server, blobs);
        var run = await world.RunAsync(
            "verify",
            "--sql",
            world.Database.VerifierConnectionString,
            "--blob",
            world.BlobConnectionString,
            "--container",
            world.Container,
            "--public-key",
            world.PrivateKeyPath
        );
        Assert.Equal(2, run.ExitCode);
        Assert.DoesNotContain("PRIVATE KEY-----", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnreachableDatabaseCannotRunAndNeverPrintsThePassword()
    {
        using var world = await World.CreateAsync(server, blobs);
        var unreachable = new SqlConnectionStringBuilder(world.Database.VerifierConnectionString)
        {
            DataSource = "127.0.0.1,1",
            ConnectTimeout = 2,
        };
        var run = await world.RunAsync(
            "verify",
            "--sql",
            unreachable.ConnectionString,
            "--blob",
            world.BlobConnectionString,
            "--container",
            world.Container,
            "--public-key",
            world.PublicKeyPath
        );
        Assert.Equal(2, run.ExitCode);
        Assert.Empty(run.Lines);
        Assert.Contains("database unreachable", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(
            world.Database.VerifierLogin.Password,
            run.Error,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task MissingContainerCannotRun()
    {
        using var world = await World.CreateAsync(server, blobs);
        var run = await world.RunAsync(
            "verify",
            "--sql",
            world.Database.VerifierConnectionString,
            "--blob",
            world.BlobConnectionString,
            "--container",
            "no-such-container",
            "--public-key",
            world.PublicKeyPath
        );
        Assert.Equal(2, run.ExitCode);
        Assert.Contains("checkpoint container not found", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("AccountKey", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifierLoginCannotWriteSoTheCheckpointJobNeedsNoWriteAccess()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(1);
        // The job reads the head as the verifier login (SELECT on the ledger only) and still writes a checkpoint.
        var run = await world.CheckpointAsync();
        Assert.Equal(["checkpoint written: seq 1"], run.Lines);
        var error = await Assert.ThrowsAsync<SqlException>(() =>
            CustodyDatabase.ExecuteAsync(
                world.Database.VerifierConnectionString,
                "DELETE FROM [ledger];",
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(229, error.Number);
    }

    [Fact]
    public async Task ColorFollowsTheTerminalUnlessForced()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(1);
        string[] args =
        [
            "verify",
            "--sql",
            world.Database.VerifierConnectionString,
            "--blob",
            world.BlobConnectionString,
            "--container",
            world.Container,
            "--public-key",
            world.PublicKeyPath,
        ];
        Assert.Equal(
            ["\u001b[32mok\u001b[0m", "\u001b[33munanchored: seq 1..1\u001b[0m"],
            (await world.RunAsync(true, args)).Lines
        );
        Assert.Equal(["ok", "unanchored: seq 1..1"], (await world.RunAsync(false, args)).Lines);
        Assert.Equal(
            ["ok", "unanchored: seq 1..1"],
            (await world.RunAsync(true, [.. args, "--color", "never"])).Lines
        );
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("verify", "--nope")]
    [InlineData("verify", "--json=yes")]
    [InlineData("keygen")]
    [InlineData("keygen", "--out", "x", "--key-id", "bad id")]
    [InlineData("checkpoint", "--sql", "a", "--blob", "b", "--container", "c")]
    public async Task UnusableCommandLinesExitWith2(params string[] args)
    {
        using var world = await World.CreateAsync(server, blobs);
        var run = await world.RunAsync(args);
        Assert.Equal(2, run.ExitCode);
        Assert.Contains("usage:", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void KeySpecTakesTheKeyIdFromThePrefixOrTheFileName()
    {
        Assert.Equal(("prod-2", "/k/a.pem"), CustodyCli.KeySpec("prod-2=/k/a.pem", "--public-key"));
        Assert.Equal(
            ("local-dev-1", "/k/local-dev-1.pub.pem"),
            CustodyCli.KeySpec("/k/local-dev-1.pub.pem", "--public-key")
        );
        Assert.Throws<UsageException>(() => CustodyCli.KeySpec("/k/bad name.pem", "--public-key"));
    }
}
