using System.Text;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using CustodyLog.Testing;

namespace CustodyLog.Adapters.Sql.Tests;

/// <summary>
/// Smoke tests for the shared fixtures that later waves use: the broker emulator runs on the database
/// container (no second database container), and the blob store accepts a write and a read.
/// </summary>
public sealed class ContainerFixtureTests(
    DatabaseFixture server,
    BrokerFixture broker,
    BlobStoreFixture blobs
) : IClassFixture<BrokerFixture>, IClassFixture<BlobStoreFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BrokerDeliversAScheduledMessageOnTheExpiryQueue()
    {
        await using var client = new ServiceBusClient(broker.ConnectionString);
        await using var sender = client.CreateSender(BrokerFixture.ExpiryQueue);
        await using var receiver = client.CreateReceiver(BrokerFixture.ExpiryQueue);
        var messageId = Guid.NewGuid().ToString();

        await sender.ScheduleMessageAsync(
            new ServiceBusMessage("expire") { MessageId = messageId },
            TimeProvider.System.GetUtcNow().AddSeconds(2),
            Ct
        );
        var received = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.NotNull(received);
        Assert.Equal(messageId, received.MessageId);
        await receiver.CompleteMessageAsync(received, Ct);
    }

    [Fact]
    public async Task BrokerUsesTheSharedDatabaseServer()
    {
        // The emulator keeps its own databases on the server it was given.
        var databases = await CustodyDatabase.ScalarAsync<int>(
            server.MasterConnectionString,
            "SELECT COUNT(*) AS Value FROM sys.databases WHERE name LIKE 'SbMessageContainerDatabase%'",
            Ct
        );

        Assert.True(databases > 0, "no emulator databases on the shared database server");
    }

    [Fact]
    public async Task BlobStoreRoundTripsABlob()
    {
        var container = new BlobContainerClient(blobs.ConnectionString, "checkpoints");
        await container.CreateIfNotExistsAsync(cancellationToken: Ct);
        var blob = container.GetBlobClient("00000000000000000001.json");

        await blob.UploadAsync(BinaryData.FromString("{}"), Ct);
        var content = await blob.DownloadContentAsync(Ct);

        Assert.Equal("{}", Encoding.UTF8.GetString(content.Value.Content.ToArray()));
    }
}
