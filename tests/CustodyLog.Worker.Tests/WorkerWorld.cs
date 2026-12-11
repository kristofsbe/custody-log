using System.Globalization;
using CustodyLog.Adapters.Broker;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Commands;
using CustodyLog.Adapters.Sql.Outbox;
using CustodyLog.Adapters.Sql.Rows;
using CustodyLog.Core;
using CustodyLog.Core.Handovers;
using CustodyLog.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: AssemblyFixture(typeof(DatabaseFixture))]

namespace CustodyLog.Worker.Tests;

/// <summary>
/// One test world: its own database (app login), its own broker queue and helpers to run the worker host
/// (the same wiring as Program) and to read the outcome from the ledger.
/// </summary>
internal sealed class WorkerWorld
{
    public const string Sender = "officer-ana";
    public const string Receiver = "clerk-ben";

    private WorkerWorld(CustodyDatabase database, string brokerConnectionString, string queue)
    {
        Database = database;
        BrokerConnectionString = brokerConnectionString;
        Queue = queue;
    }

    public CustodyDatabase Database { get; }

    public string BrokerConnectionString { get; }

    public string Queue { get; }

    /// <summary>Outcomes of the expiry messages completed by every host built from this world.</summary>
    public ExpiryOutcomeRecorder Outcomes { get; } = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<WorkerWorld> CreateAsync(DatabaseFixture server, BrokerFixture broker)
    {
        var database = await server.CreateDatabaseAsync(Ct);
        return new WorkerWorld(database, broker.ConnectionString, broker.RentQueue());
    }

    public CustodyDbContext CreateContext() => Database.CreateAppContext();

    /// <summary>
    /// Builds the worker host from configuration through <see cref="WorkerHost.ConfigureAsync"/>, with the app
    /// login and this world's queue. <paramref name="extra"/> overrides or adds settings.
    /// </summary>
    public async Task<IHost> BuildHostAsync(params (string Key, string? Value)[] extra)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = "Testing", Args = [] }
        );
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Custody"] = Database.AppConnectionString,
            ["ConnectionStrings:messaging"] = BrokerConnectionString,
            ["Worker:ExpiryQueue"] = Queue,
            ["Worker:DispatchIntervalSeconds"] = "1",
            ["Worker:CheckpointIntervalSeconds"] = "0",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        builder.Configuration.AddInMemoryCollection(settings);
        await WorkerHost.ConfigureAsync(builder, Ct);
        // Test-only: records the outcome of every completed expiry message.
        builder.Services.AddSingleton<IExpiryOutcomeObserver>(Outcomes);
        return builder.Build();
    }

    /// <summary>Registers an item held by <see cref="Sender"/> and requests a handover to <see cref="Receiver"/>.</summary>
    public async Task<HandoverRow> RequestHandoverAsync(int expiresInSeconds)
    {
        await using var db = CreateContext();
        var commands = new CustodyCommands(db);
        var item = await commands.RegisterItemAsync(
            Sender,
            "CASE-2026-0042",
            "Laptop, grey, serial SYN-0001",
            Ct
        );
        var request = await commands.RequestHandoverAsync(
            Sender,
            item.Item.Id,
            HandoverTarget.Person(Receiver),
            expiresInSeconds,
            Ct
        );
        Assert.IsType<RequestGranted>(request.Decision);
        return request.Handover!;
    }

    public async Task AcceptAsync(Guid handoverId)
    {
        await using var db = CreateContext();
        var result = await new CustodyCommands(db).AcceptHandoverAsync(
            new Caller(Receiver, []),
            handoverId,
            Ct
        );
        Assert.IsType<ResolveGranted>(result.Decision);
    }

    /// <summary>Ledger entries of <paramref name="kind"/> that name <paramref name="handoverId"/>.</summary>
    public async Task<IReadOnlyList<LedgerRow>> EntriesAsync(string kind, Guid handoverId)
    {
        var id = handoverId.ToString("D", CultureInfo.InvariantCulture);
        await using var db = CreateContext();
        return await db
            .Ledger.AsNoTracking()
            .Where(e => e.Kind == kind && e.PayloadJson.Contains(id))
            .OrderBy(e => e.Seq)
            .ToListAsync(Ct);
    }

    public async Task<HandoverRow> HandoverAsync(Guid handoverId)
    {
        await using var db = CreateContext();
        return await db.Handovers.AsNoTracking().SingleAsync(h => h.Id == handoverId, Ct);
    }

    public async Task<ExpiryOutboxRow> OutboxAsync(Guid handoverId)
    {
        await using var db = CreateContext();
        return await db
            .ExpiryOutbox.AsNoTracking()
            .SingleAsync(o => o.HandoverId == handoverId, Ct);
    }

    /// <summary>
    /// A lost expiry message: the outbox row is marked dispatched but nothing reaches the broker, as when
    /// every delivery of the message failed and it was dead-lettered.
    /// </summary>
    public async Task LoseExpiryMessageAsync(Guid handoverId)
    {
        await using var db = CreateContext();
        Assert.True(await new ExpiryOutboxStore(db).MarkDispatchedAsync(handoverId, Ct));
    }

    public async Task<ItemRow> ItemAsync(Guid itemId)
    {
        await using var db = CreateContext();
        return await db.Items.AsNoTracking().SingleAsync(i => i.Id == itemId, Ct);
    }

    public async Task<Timestamp> DbNowAsync()
    {
        await using var db = CreateContext();
        return await DbClock.NowAsync(db, Ct);
    }

    /// <summary>Polls <paramref name="condition"/> every 250 ms until it holds; fails after <paramref name="timeout"/>.</summary>
    public static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        TimeSpan timeout,
        string what
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(timeout);
        while (!await condition())
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
            }
            catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
            {
                Assert.Fail($"timed out after {timeout.TotalSeconds} s waiting for: {what}");
            }
        }
    }

    /// <summary>Waits until the worker completed message <paramref name="messageId"/> and returns its outcome.</summary>
    public async Task<ExpiryOutcomeKind> WaitForOutcomeAsync(string messageId, TimeSpan timeout)
    {
        await WaitUntilAsync(
            () => Task.FromResult(Outcomes.OutcomeOf(messageId) is not null),
            timeout,
            $"the outcome of expiry message {messageId}"
        );
        return Outcomes.OutcomeOf(messageId)!.Value;
    }

    /// <summary>Nothing was dead-lettered on this world's queue.</summary>
    public async Task AssertNoDeadLettersAsync()
    {
        var dead = await ExpiryOutcomeRecorder.PeekDeadLettersAsync(
            BrokerConnectionString,
            Queue,
            Ct
        );
        Assert.True(
            dead.Count == 0,
            "dead-lettered: " + string.Join(", ", dead.Select(m => m.MessageId))
        );
    }
}
