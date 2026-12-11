using Testcontainers.Azurite;
using Xunit;

namespace CustodyLog.Testing;

/// <summary>
/// Blob storage emulator for checkpoint tests. Use as an assembly, collection or class fixture.
/// Host ports are random; the container is removed on dispose.
/// </summary>
public sealed class BlobStoreFixture : IAsyncLifetime
{
    private readonly AzuriteContainer _container = (
        ContainerLog.Logger is { } logger
            ? new AzuriteBuilder(ContainerImages.BlobStore).WithLogger(logger)
            : new AzuriteBuilder(ContainerImages.BlobStore)
    )
        .WithInMemoryPersistence()
        .Build();

    /// <summary>Connection string with the emulator's well-known development account.</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
