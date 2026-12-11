namespace CustodyLog.Testing;

/// <summary>
/// Container images, pinned by tag and index digest so every run (local and CI) uses the same bytes.
/// Update tag and digest together (see docs/decisions.md).
/// </summary>
public static class ContainerImages
{
    /// <summary>Relational database: SQL Server 2022 CU28 (amd64 only).</summary>
    public const string Database =
        "mcr.microsoft.com/mssql/server:2022-CU28-GDR1-ubuntu-22.04@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff";

    /// <summary>Message broker: the Azure Service Bus emulator 2.0.1, backed by the database container.</summary>
    public const string Broker =
        "mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1@sha256:5a96d893b245031740f7d46e0fe5ff282d24b78c4b7d761dd57590f3f010a9b3";

    /// <summary>Blob store: Azurite 3.38.0.</summary>
    public const string BlobStore =
        "mcr.microsoft.com/azure-storage/azurite:3.38.0@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec";
}
