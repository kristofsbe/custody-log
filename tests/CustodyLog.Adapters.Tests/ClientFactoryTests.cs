using Azure.Core;
using CustodyLog.Adapters.Blob;
using CustodyLog.Adapters.Broker;

namespace CustodyLog.Adapters.Tests;

/// <summary>Both sign-in modes of the broker and blob clients; nothing connects.</summary>
public sealed class ClientFactoryTests
{
    // Synthetic values: the emulator's documented development key shape, made-up namespace and account names.
    private const string EmulatorBroker =
        "Endpoint=sb://localhost:5672;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    private const string EmulatorBlob =
        "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=a2V5;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;";

    [Fact]
    public async Task BrokerConnectionStringWithAKeyUsesTheConnectionString()
    {
        var target = BrokerClients.Parse(EmulatorBroker);
        Assert.False(target.UsesTokenCredential);
        Assert.Equal(EmulatorBroker, target.ConnectionString);
        Assert.Null(target.FullyQualifiedNamespace);
        Assert.DoesNotContain("SAS_KEY_VALUE", target.ToString(), StringComparison.Ordinal);

        var credential = new CountingCredential();
        await using var client = BrokerClients.Create(EmulatorBroker, credential.Get);
        Assert.Equal("localhost", client.FullyQualifiedNamespace);
        Assert.Equal(0, credential.Calls);
    }

    [Theory]
    [InlineData("https://custody-demo.servicebus.windows.net:443/")]
    [InlineData("Endpoint=sb://custody-demo.servicebus.windows.net/")]
    [InlineData("Endpoint=sb://custody-demo.servicebus.windows.net/;EntityPath=handover-expiry")]
    [InlineData("custody-demo.servicebus.windows.net")]
    public async Task BrokerNamespaceSignsInWithTheTokenCredential(string connection)
    {
        var target = BrokerClients.Parse(connection);
        Assert.True(target.UsesTokenCredential);
        Assert.Null(target.ConnectionString);
        Assert.Equal("custody-demo.servicebus.windows.net", target.FullyQualifiedNamespace);

        var credential = new CountingCredential();
        await using var client = BrokerClients.Create(connection, credential.Get);
        Assert.Equal("custody-demo.servicebus.windows.net", client.FullyQualifiedNamespace);
        Assert.Equal(1, credential.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a namespace")]
    [InlineData("SharedAccessKeyName=only;Other=1")]
    public void BrokerRejectsOtherValuesWithoutEchoingThem(string connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var error = Assert.Throws<ArgumentException>(() => BrokerClients.Parse(connection));
        if (connection.Trim().Length > 0)
        {
            Assert.DoesNotContain(connection, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BlobConnectionStringWithAKeyUsesTheConnectionString()
    {
        var target = CheckpointContainers.Parse(
            EmulatorBlob + "ContainerName=from-aspire",
            "checkpoints"
        );
        Assert.False(target.UsesTokenCredential);
        Assert.Equal(EmulatorBlob.TrimEnd(';'), target.ConnectionString);
        Assert.Equal("from-aspire", target.Container);
        Assert.DoesNotContain("a2V5", target.ToString(), StringComparison.Ordinal);

        var credential = new CountingCredential();
        var client = CheckpointContainers.Create(EmulatorBlob, "checkpoints", credential.Get);
        Assert.Equal("checkpoints", client.Name);
        Assert.Equal("devstoreaccount1", client.AccountName);
        Assert.Equal(0, credential.Calls);
    }

    [Theory]
    [InlineData("Endpoint=https://custodydemo.blob.core.windows.net/;ContainerName=checkpoints")]
    [InlineData("BlobEndpoint=https://custodydemo.blob.core.windows.net/")]
    [InlineData("https://custodydemo.blob.core.windows.net/")]
    [InlineData("https://custodydemo.blob.core.windows.net/checkpoints")]
    public void BlobEndpointSignsInWithTheTokenCredential(string connection)
    {
        var target = CheckpointContainers.Parse(connection, "checkpoints");
        Assert.True(target.UsesTokenCredential);
        Assert.Null(target.ConnectionString);
        Assert.Equal(new Uri("https://custodydemo.blob.core.windows.net/"), target.ServiceUri);
        Assert.Equal("checkpoints", target.Container);

        var credential = new CountingCredential();
        var client = CheckpointContainers.Create(connection, "checkpoints", credential.Get);
        Assert.Equal(new Uri("https://custodydemo.blob.core.windows.net/checkpoints"), client.Uri);
        Assert.Equal(1, credential.Calls);
    }

    [Fact]
    public void BlobContainerFromThePathOrTheDefault()
    {
        Assert.Equal(
            "other",
            CheckpointContainers
                .Parse("https://custodydemo.blob.core.windows.net/other", "checkpoints")
                .Container
        );
        Assert.Equal(
            "named",
            CheckpointContainers
                .Parse(
                    "https://custodydemo.blob.core.windows.net/other;ContainerName=named",
                    "checkpoints"
                )
                .Container
        );
        Assert.Equal(
            "fallback",
            CheckpointContainers
                .Parse("Endpoint=https://custodydemo.blob.core.windows.net/", "fallback")
                .Container
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData(";;")]
    [InlineData("AccountName=custodydemo")]
    [InlineData("ftp://custodydemo.blob.core.windows.net/")]
    public void BlobRejectsOtherValues(string connection) =>
        Assert.Throws<ArgumentException>(() =>
            CheckpointContainers.Parse(connection, "checkpoints")
        );

    /// <summary>Hands out one fake credential and counts the requests; it never issues a token.</summary>
    private sealed class CountingCredential
    {
        public int Calls { get; private set; }

        private readonly TokenCredential _credential = new NoTokenCredential();

        public TokenCredential Get()
        {
            Calls++;
            return _credential;
        }
    }

    private sealed class NoTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("Tests never request a token.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("Tests never request a token.");
    }
}
