using CustodyLog.Adapters.Blob;
using CustodyLog.Adapters.LedgerReader;
using CustodyLog.Adapters.Signing;
using CustodyLog.Core;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Ledger;
using CustodyLog.Testing;

namespace CustodyLog.Cli.Tests;

/// <summary>Blob checkpoint store, checkpoint job and ledger reader against the blob emulator and a real database.</summary>
public sealed class CheckpointStoreAndJobTests(DatabaseFixture server, BlobStoreFixture blobs)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StoreNeverOverwritesAndListsOnlyCheckpointNames()
    {
        using var world = await World.CreateAsync(server, blobs);
        var store = new BlobCheckpointStore(world.ContainerClient);
        var name = CheckpointDocument.BlobName(3);

        Assert.True(await store.TryCreateAsync(name, "first", Ct));
        Assert.False(await store.TryCreateAsync(name, "second", Ct));
        Assert.True(await store.TryCreateAsync(CheckpointDocument.BlobName(12), "twelve", Ct));
        // Not checkpoints: wrong digit count, other prefix, other suffix.
        Assert.True(await store.TryCreateAsync("checkpoints/3.json", "x", Ct));
        Assert.True(await store.TryCreateAsync("other/00000000000000000004.json", "x", Ct));
        Assert.True(await store.TryCreateAsync("checkpoints/00000000000000000005.txt", "x", Ct));

        var listed = await store.ListAsync(Ct);
        Assert.Equal(
            [new StoredCheckpoint(3, "first"), new StoredCheckpoint(12, "twelve")],
            listed
        );
    }

    [Fact]
    public async Task JobWritesAVerifiableCheckpointThenSkipsAnUnchangedHead()
    {
        using var world = await World.CreateAsync(server, blobs);
        var store = new BlobCheckpointStore(world.ContainerClient);
        using var signer = LocalEcdsaSigner.Generate("job-key");
        using var trusted = TrustedKeys.ForCheckpointJob(signer, []);
        var reader = new LedgerSnapshotReader(world.Database.VerifierConnectionString);
        var job = new CheckpointJob(reader.ReadAllAsync, store, trusted, signer, world.Time);

        Assert.Equal(CheckpointOutcome.EmptyLedger, (await job.RunOnceAsync(Ct)).Outcome);
        Assert.Empty(await store.ListAsync(Ct));

        await world.AppendAsync(3);
        var run = await job.RunOnceAsync(Ct);
        Assert.Equal(CheckpointOutcome.Written, run.Outcome);
        Assert.Equal(world.Head, run.Head);

        var stored = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal(3UL, stored.Seq);
        using var verifier = TrustedKeys.CreateVerifier([
            new TrustedKey("job-key", signer.PublicKeyPem),
        ]);
        var valid = Assert.IsType<ValidCheckpoint>(
            CheckpointValidator.Validate(stored.Seq, stored.Document, verifier)
        );
        Assert.Equal(world.Head.Hash, valid.Fields.HeadHash);
        Assert.Equal("2026-03-14T10:42:00.000000Z", valid.Fields.SignedAt.ToString());

        world.Time.Now = world.Time.Now.AddHours(1);
        Assert.Equal(CheckpointOutcome.Unchanged, (await job.RunOnceAsync(Ct)).Outcome);
        Assert.Equal(stored, Assert.Single(await store.ListAsync(Ct)));
    }

    [Fact]
    public async Task JobRefusesToOverwriteACheckpointWrittenByAnotherRun()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(2);
        var store = new BlobCheckpointStore(world.ContainerClient);
        Assert.True(await store.TryCreateAsync(CheckpointDocument.BlobName(2), "other run", Ct));

        // The other run's checkpoint appears after this run listed the store (a race).
        using var signer = LocalEcdsaSigner.Generate("job-key");
        using var trusted = TrustedKeys.ForCheckpointJob(signer, []);
        var reader = new LedgerSnapshotReader(world.Database.VerifierConnectionString);
        var job = new CheckpointJob(
            reader.ReadAllAsync,
            new ListsNothing(store),
            trusted,
            signer,
            world.Time
        );
        Assert.Equal(CheckpointOutcome.AlreadyExists, (await job.RunOnceAsync(Ct)).Outcome);

        Assert.Equal(
            new StoredCheckpoint(2, "other run"),
            Assert.Single(await store.ListAsync(Ct))
        );
    }

    [Fact]
    public async Task JobRefusesWhenTheHeadIsBehindTheLatestCheckpoint()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(4);
        Assert.Equal(0, (await world.CheckpointAsync()).ExitCode);
        await world.TamperAsync("DELETE FROM [ledger] WHERE [seq] >= 3;");

        var run = await world.CheckpointAsync();
        Assert.Equal(1, run.ExitCode);
        Assert.Equal(
            ["not written: ledger verification failed: checkpoint-mismatch at seq 4"],
            run.Lines
        );
        Assert.Single(await new BlobCheckpointStore(world.ContainerClient).ListAsync(Ct));
    }

    [Fact]
    public async Task JobRefusesToSignOverAnEditedRowWhoseStoredHashesAreIntact()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(4);
        Assert.Equal(0, (await world.CheckpointAsync()).ExitCode);

        // sa edits an earlier row's actor and leaves every stored hash in place, then the app appends one more
        // entry on top of the stored head hash. Seq 4 still holds the hash the checkpoint names.
        await world.TamperAsync("UPDATE [ledger] SET [actor] = N'officer-eve' WHERE [seq] = 2;");
        await world.AppendAsync(1);

        var run = await world.CheckpointAsync();
        Assert.Equal(1, run.ExitCode);
        Assert.Equal(
            ["not written: ledger verification failed: content-changed at seq 2"],
            run.Lines
        );
        Assert.Equal(
            [4UL],
            (await new BlobCheckpointStore(world.ContainerClient).ListAsync(Ct)).Select(c => c.Seq)
        );
    }

    [Fact]
    public async Task JobSignsAHealthyLedgerAndAnUnanchoredTail()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(3);
        var first = await world.CheckpointAsync();
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(["checkpoint written: seq 3"], first.Lines);

        // Only an unanchored tail above a matching checkpoint: still signed, at the recomputed head.
        await world.AppendAsync(2);
        Assert.Equal(["ok", "unanchored: seq 4..5"], (await world.VerifyAsync()).Lines);
        var second = await world.CheckpointAsync();
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(["checkpoint written: seq 5"], second.Lines);

        var verify = await world.VerifyAsync();
        Assert.Equal(0, verify.ExitCode);
        Assert.Equal(["ok"], verify.Lines);
        var latest = (await new BlobCheckpointStore(world.ContainerClient).ListAsync(Ct))[^1];
        Assert.True(CheckpointDocument.TryParse(latest.Document, out var signed, out _));
        Assert.Equal(world.Head, new ChainHead(signed.Fields.Seq, signed.Fields.HeadHash));
    }

    [Fact]
    public async Task JobRefusesWhenAPriorCheckpointIsNotSignedByATrustedKey()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(2);
        var store = new BlobCheckpointStore(world.ContainerClient);

        // A checkpoint under the job's own key id, signed by another key: forged or foreign.
        using var forger = LocalEcdsaSigner.Generate(KeyIds.LocalDefault);
        var forged = await CheckpointIssuer.IssueAsync(
            forger,
            world.Head,
            Timestamp.FromDateTimeOffset(world.Time.Now),
            Ct
        );
        Assert.True(await store.TryCreateAsync(forged.BlobName, forged.Document, Ct));
        await world.AppendAsync(1);

        var run = await world.CheckpointAsync();
        Assert.Equal(1, run.ExitCode);
        Assert.Equal(
            ["not written: ledger verification failed: bad-signature checkpoint seq 2"],
            run.Lines
        );
        Assert.Equal([2UL], (await store.ListAsync(Ct)).Select(c => c.Seq));
    }

    [Fact]
    public async Task JobTrustsAnEarlierKeyOnlyWhenItIsGiven()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(2);
        var store = new BlobCheckpointStore(world.ContainerClient);

        // A checkpoint signed before a key rotation with the earlier key "key-0".
        using var earlier = LocalEcdsaSigner.Generate("key-0");
        var issued = await CheckpointIssuer.IssueAsync(
            earlier,
            world.Head,
            Timestamp.FromDateTimeOffset(world.Time.Now),
            Ct
        );
        Assert.True(await store.TryCreateAsync(issued.BlobName, issued.Document, Ct));
        await world.AppendAsync(1);

        var untrusted = await world.CheckpointAsync();
        Assert.Equal(1, untrusted.ExitCode);
        Assert.Equal(
            ["not written: ledger verification failed: bad-signature checkpoint seq 2"],
            untrusted.Lines
        );

        var earlierKey = Path.Combine(Path.GetTempPath(), "custody-key-0-" + Secrets.NewSuffix());
        await File.WriteAllTextAsync(earlierKey, earlier.PublicKeyPem, Ct);
        try
        {
            var trusted = await world.CheckpointAsync("--public-key", "key-0=" + earlierKey);
            Assert.Equal(0, trusted.ExitCode);
            Assert.Equal(["checkpoint written: seq 3"], trusted.Lines);
        }
        finally
        {
            File.Delete(earlierKey);
        }
    }

    [Fact]
    public async Task ManagedKeyWithoutATrustedPublicKeyCannotRun()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(1);
        var run = await world.RunAsync(
            "checkpoint",
            "--sql",
            world.Database.VerifierConnectionString,
            "--blob",
            world.BlobConnectionString,
            "--container",
            world.Container,
            "--key-uri",
            "https://example.invalid/keys/checkpoint/1",
            "--key-id",
            "managed-1"
        );
        Assert.Equal(2, run.ExitCode);
        Assert.Contains(
            "custody checkpoint: could not run: trusted keys:",
            run.Error,
            StringComparison.Ordinal
        );
        Assert.Empty(await new BlobCheckpointStore(world.ContainerClient).ListAsync(Ct));
    }

    [Fact]
    public async Task ReaderReturnsRowsExactlyAsCoreWroteThem()
    {
        using var world = await World.CreateAsync(server, blobs);
        await world.AppendAsync(5);
        var reader = new LedgerSnapshotReader(world.Database.VerifierConnectionString);

        var rows = await reader.ReadAllAsync(Ct);
        Assert.Equal([1L, 2, 3, 4, 5], rows.Select(r => r.Seq));
        Assert.Equal(world.Head, await reader.ReadHeadAsync(Ct));
        Assert.Equal(world.Head.Hash, Hash32.FromBytes(rows[^1].EntryHash.Span));
        Assert.Equal(Hash32.Genesis, Hash32.FromBytes(rows[0].PrevHash.Span));
        Assert.Equal("officer-ana", rows[0].Actor);

        var (head, atThree) = await reader.ReadHeadAsync(3, Ct);
        Assert.Equal(world.Head, head);
        Assert.Equal(Hash32.FromBytes(rows[2].EntryHash.Span), atThree);
        Assert.Null((await reader.ReadHeadAsync(99, Ct)).HashAtAnchor);
    }

    [Fact]
    public async Task ReaderOfAnEmptyLedgerReturnsTheGenesisHead()
    {
        using var world = await World.CreateAsync(server, blobs);
        var reader = new LedgerSnapshotReader(world.Database.VerifierConnectionString);
        Assert.Empty(await reader.ReadAllAsync(Ct));
        Assert.Equal(new ChainHead(0, Hash32.Genesis), await reader.ReadHeadAsync(Ct));
    }

    /// <summary>A store whose listing is empty, as if the other run's write happened after the listing.</summary>
    private sealed class ListsNothing(ICheckpointStore inner) : ICheckpointStore
    {
        public Task<bool> TryCreateAsync(
            string blobName,
            string document,
            CancellationToken cancellationToken
        ) => inner.TryCreateAsync(blobName, document, cancellationToken);

        public Task<IReadOnlyList<StoredCheckpoint>> ListAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<StoredCheckpoint>>([]);
    }
}
