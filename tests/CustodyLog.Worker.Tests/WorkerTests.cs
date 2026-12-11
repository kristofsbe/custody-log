using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using CustodyLog.Adapters.Blob;
using CustodyLog.Adapters.Broker;
using CustodyLog.Adapters.LedgerReader;
using CustodyLog.Adapters.Signing;
using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Core;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Verification;
using CustodyLog.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CustodyLog.Worker.Tests;

/// <summary>
/// The worker against real containers: requests use the contract minimum of 30 s and the worker host runs
/// with the same wiring as Program. Each test has its own database and its own queue.
/// </summary>
public sealed class WorkerTests(
    DatabaseFixture server,
    BrokerFixture broker,
    BlobStoreFixture blobs
) : IClassFixture<BrokerFixture>, IClassFixture<BlobStoreFixture>
{
    private const int ExpiresIn = 30;
    private const int RecoveryGrace = 2;
    private static readonly TimeSpan ExpiryTimeout = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PendingHandoverExpiresAndAcceptedHandoverIsUntouched()
    {
        var world = await WorkerWorld.CreateAsync(server, broker);
        var pending = await world.RequestHandoverAsync(ExpiresIn);
        var accepted = await world.RequestHandoverAsync(ExpiresIn);
        await world.AcceptAsync(accepted.Id);

        using (var host = await world.BuildHostAsync())
        {
            await host.StartAsync(Ct);
            await WorkerWorld.WaitUntilAsync(
                async () =>
                    (await world.OutboxAsync(pending.Id)).DispatchedAt is not null
                    && (await world.OutboxAsync(accepted.Id)).DispatchedAt is not null,
                TimeSpan.FromSeconds(30),
                "both outbox rows dispatched"
            );
            await WorkerWorld.WaitUntilAsync(
                async () => (await world.EntriesAsync("HandoverExpired", pending.Id)).Count > 0,
                ExpiryTimeout,
                "HandoverExpired for the pending request"
            );
            // The accepted request's message is due at the same time; wait until it was handled too.
            await world.WaitForEmptyQueueAsync(TimeSpan.FromSeconds(60));
            await host.StopAsync(Ct);
        }

        var expired = Assert.Single(await world.EntriesAsync("HandoverExpired", pending.Id));
        Assert.Equal("system:expiry", expired.Actor);
        Assert.True(
            Timestamp.FromUtcDateTime(expired.OccurredAt)
                >= Timestamp.FromUtcDateTime(pending.ExpiresAt),
            "expired before expiresAt"
        );
        Assert.Equal(HandoverStatus.Expired, (await world.HandoverAsync(pending.Id)).Status);
        Assert.Equal(WorkerWorld.Sender, (await world.ItemAsync(pending.ItemId)).Holder);

        Assert.Empty(await world.EntriesAsync("HandoverExpired", accepted.Id));
        Assert.Equal(HandoverStatus.Accepted, (await world.HandoverAsync(accepted.Id)).Status);
        Assert.Equal(WorkerWorld.Receiver, (await world.ItemAsync(accepted.ItemId)).Holder);
        await AssertChainIntactAsync(world);
    }

    [Fact]
    public async Task DuplicateScheduleDuplicateDeliveryAndEarlyDeliveryAppendOneEntryEach()
    {
        var world = await WorkerWorld.CreateAsync(server, broker);
        await using var client = new ServiceBusClient(world.BrokerConnectionString);
        await using var sender = client.CreateSender(world.Queue);
        var scheduler = new ExpiryScheduler(sender);

        // Dispatcher crash between schedule and mark: the message is scheduled, the row stays undispatched.
        var crashed = await world.RequestHandoverAsync(ExpiresIn);
        var crashing = new ExpiryDispatcher(
            world.CreateContext,
            new CrashAfterSchedule(scheduler),
            NullLogger<ExpiryDispatcher>.Instance
        );
        Assert.Equal(0, await crashing.DispatchOnceAsync(10, Ct));
        var afterCrash = await world.OutboxAsync(crashed.Id);
        Assert.Null(afterCrash.DispatchedAt);
        Assert.Equal(1, afterCrash.Attempts);

        // Early delivery: a message for this handover arrives now, long before expiresAt. It takes the
        // handover id as message id, so the dispatcher's own message (same id) is dropped as a duplicate;
        // the expiry can only happen through the early message being put back.
        var early = await world.RequestHandoverAsync(ExpiresIn);
        await scheduler.ScheduleAsync(early.Id, TimeProvider.System.GetUtcNow(), Ct);

        using (var host = await world.BuildHostAsync())
        {
            await host.StartAsync(Ct);
            await WorkerWorld.WaitUntilAsync(
                async () =>
                    (await world.EntriesAsync("HandoverExpired", crashed.Id)).Count > 0
                    && (await world.EntriesAsync("HandoverExpired", early.Id)).Count > 0,
                ExpiryTimeout,
                "HandoverExpired for both requests"
            );
            await world.WaitForEmptyQueueAsync(TimeSpan.FromSeconds(60));

            // Duplicate delivery: the same handover arrives again under another message id.
            await sender.SendMessageAsync(ExpiryMessages.Create(crashed.Id, reschedule: 99), Ct);
            await world.WaitForEmptyQueueAsync(TimeSpan.FromSeconds(60));
            await host.StopAsync(Ct);
        }

        Assert.Single(await world.EntriesAsync("HandoverExpired", crashed.Id));
        var earlyExpiry = Assert.Single(await world.EntriesAsync("HandoverExpired", early.Id));
        Assert.True(
            Timestamp.FromUtcDateTime(earlyExpiry.OccurredAt)
                >= Timestamp.FromUtcDateTime(early.ExpiresAt),
            "expired before expiresAt"
        );
        Assert.NotNull((await world.OutboxAsync(crashed.Id)).DispatchedAt);
        Assert.NotNull((await world.OutboxAsync(early.Id)).DispatchedAt);
        Assert.Equal(WorkerWorld.Sender, (await world.ItemAsync(crashed.ItemId)).Holder);
        await AssertChainIntactAsync(world);
    }

    [Fact]
    public async Task LostExpiryMessageStaysPendingWithoutRecoveryAndExpiresOnceWithIt()
    {
        var world = await WorkerWorld.CreateAsync(server, broker);
        var lost = await world.RequestHandoverAsync(ExpiresIn);
        await world.LoseExpiryMessageAsync(lost.Id);
        var graceOver = Timestamp.FromUtcDateTime(lost.ExpiresAt.AddSeconds(RecoveryGrace + 3));

        // Without the recovery pass nothing ever expires the handover.
        using (var host = await world.BuildHostAsync(Recovery(intervalSeconds: 0)))
        {
            await host.StartAsync(Ct);
            await WorkerWorld.WaitUntilAsync(
                async () => await world.DbNowAsync() > graceOver,
                ExpiryTimeout,
                "expiresAt plus the grace period"
            );
            await host.StopAsync(Ct);
        }

        Assert.Equal(HandoverStatus.Pending, (await world.HandoverAsync(lost.Id)).Status);
        Assert.Empty(await world.EntriesAsync("HandoverExpired", lost.Id));

        using (var host = await world.BuildHostAsync(Recovery(intervalSeconds: 1)))
        {
            await host.StartAsync(Ct);
            await WorkerWorld.WaitUntilAsync(
                async () => (await world.EntriesAsync("HandoverExpired", lost.Id)).Count > 0,
                TimeSpan.FromSeconds(30),
                "HandoverExpired through the recovery pass"
            );
            await world.WaitForEmptyQueueAsync(TimeSpan.FromSeconds(60));
            await host.StopAsync(Ct);
        }

        var expired = Assert.Single(await world.EntriesAsync("HandoverExpired", lost.Id));
        Assert.Equal("system:expiry", expired.Actor);
        Assert.Equal(HandoverStatus.Expired, (await world.HandoverAsync(lost.Id)).Status);
        Assert.Equal(WorkerWorld.Sender, (await world.ItemAsync(lost.ItemId)).Holder);
        await AssertChainIntactAsync(world);
    }

    [Fact]
    public async Task CheckpointSchedulerAnchorsTheCommittedHead()
    {
        var world = await WorkerWorld.CreateAsync(server, broker);
        var handover = await world.RequestHandoverAsync(600);
        var keyDir = Path.Combine(Path.GetTempPath(), "custody-worker-" + Secrets.NewSuffix());
        var keys = await LocalKeyFiles.GenerateAsync(keyDir, KeyIds.LocalDefault, Ct);
        var publicKey = await File.ReadAllTextAsync(keys.PublicKeyPath, Ct);
        var container = "checkpoints-" + Secrets.NewSuffix();
        var store = new BlobCheckpointStore(
            new BlobContainerClient(blobs.ConnectionString, container)
        );
        try
        {
            using var host = await world.BuildHostAsync(
                ("Worker:CheckpointIntervalSeconds", "1"),
                ("Worker:SigningKeyPath", keys.PrivateKeyPath),
                ("Worker:CreateCheckpointContainer", "true"),
                ("ConnectionStrings:Verifier", world.Database.VerifierConnectionString),
                // As the Aspire blob container resource provides it: the container name inside the string.
                (
                    "ConnectionStrings:checkpoints",
                    $"{blobs.ConnectionString};ContainerName={container}"
                )
            );
            await host.StartAsync(Ct);
            await WaitForCheckpointAsync(store, 2);
            await world.AcceptAsync(handover.Id);
            await WaitForCheckpointAsync(store, 3);
            await host.StopAsync(Ct);
        }
        finally
        {
            Directory.Delete(keyDir, recursive: true);
        }

        // custody verify's steps: checkpoints first, then one ledger snapshot as the verifier login.
        using var trusted = TrustedKeys.CreateVerifier([
            new TrustedKey(KeyIds.LocalDefault, publicKey),
        ]);
        var stored = await store.ListAsync(Ct);
        Assert.Equal([2UL, 3UL], stored.Select(c => c.Seq));
        var captured = ChainVerifier.CaptureCheckpoints(
            stored.Select(c => CheckpointValidator.Validate(c.Seq, c.Document, trusted))
        );
        var rows = await new LedgerSnapshotReader(
            world.Database.VerifierConnectionString
        ).ReadAllAsync(Ct);
        var report = captured.Verify(rows);
        Assert.True(report.IsOk, string.Join("\n", report.Lines));
        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task CheckpointSchedulerWithAManagedKeyNeedsItsTrustedPublicKey()
    {
        var world = await WorkerWorld.CreateAsync(server, broker);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            world.BuildHostAsync(
                ("Worker:CheckpointIntervalSeconds", "1"),
                ("Worker:SigningKeyUri", "https://example.invalid/keys/checkpoint/1"),
                ("Worker:SigningKeyId", "managed-1")
            )
        );
        Assert.Contains("Worker:TrustedPublicKeyPaths", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Recovery settings: a pass every <paramref name="intervalSeconds"/> (0 = off), a short grace period.</summary>
    private static (string, string?)[] Recovery(int intervalSeconds) =>
        [
            (
                "Worker:RecoveryIntervalSeconds",
                intervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ),
            (
                "Worker:RecoveryGraceSeconds",
                RecoveryGrace.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ),
        ];

    private static async Task WaitForCheckpointAsync(BlobCheckpointStore store, ulong seq) =>
        await WorkerWorld.WaitUntilAsync(
            async () =>
            {
                try
                {
                    return (await store.ListAsync(Ct)).Any(c => c.Seq == seq);
                }
                catch (Azure.RequestFailedException ex) when (ex.Status == 404)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(30),
            $"a checkpoint at seq {seq}"
        );

    private static async Task AssertChainIntactAsync(WorkerWorld world)
    {
        var rows = await new LedgerSnapshotReader(
            world.Database.VerifierConnectionString
        ).ReadAllAsync(Ct);
        var report = ChainVerifier.CaptureCheckpoints([]).Verify(rows);
        Assert.Null(report.ChainFinding);
        Assert.True(report.IsOk, string.Join("\n", report.Lines));
    }

    /// <summary>Schedules, then fails before the dispatcher can mark the row: a crash between the two steps.</summary>
    private sealed class CrashAfterSchedule(IExpiryScheduler inner) : IExpiryScheduler
    {
        public async Task ScheduleAsync(
            Guid handoverId,
            DateTimeOffset dueAt,
            CancellationToken cancellationToken
        )
        {
            await inner.ScheduleAsync(handoverId, dueAt, cancellationToken);
            throw new IOException("simulated crash after scheduling");
        }
    }
}
