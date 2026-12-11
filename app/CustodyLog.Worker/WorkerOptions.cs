using System.Data.Common;

namespace CustodyLog.Worker;

/// <summary>Worker settings (configuration section <c>Worker</c>). Connection strings and keys are never logged.</summary>
internal sealed class WorkerOptions
{
    public const string Section = "Worker";

    /// <summary>Connection string names: database (app login), message broker, checkpoint blob storage.</summary>
    public const string DatabaseConnection = "Custody";
    public const string BrokerConnection = "messaging";
    public const string CheckpointsConnection = "checkpoints";

    /// <summary>Queue with duplicate detection that receives the scheduled expiry messages.</summary>
    public string ExpiryQueue { get; set; } = "handover-expiry";

    /// <summary>Seconds between outbox passes.</summary>
    public int DispatchIntervalSeconds { get; set; } = 2;

    /// <summary>Outbox rows per pass.</summary>
    public int DispatchBatchSize { get; set; } = 50;

    /// <summary>Seconds between checkpoint runs; 0 turns the checkpoint scheduler off.</summary>
    public int CheckpointIntervalSeconds { get; set; } = 60;

    /// <summary>Blob container for checkpoints when the connection string does not name one.</summary>
    public string CheckpointContainer { get; set; } = "checkpoints";

    /// <summary>Create the checkpoint container when missing (development only).</summary>
    public bool CreateCheckpointContainer { get; set; }

    /// <summary>Local development signing key (PKCS#8 PEM file).</summary>
    public string? SigningKeyPath { get; set; }

    /// <summary>Key id; for a local key it defaults to the file name without <c>.key.pem</c>.</summary>
    public string? SigningKeyId { get; set; }

    /// <summary>Managed key (key vault key URI) instead of a local key file.</summary>
    public Uri? SigningKeyUri { get; set; }

    /// <summary>User-assigned managed identity for the managed key.</summary>
    public string? ManagedIdentityClientId { get; set; }

    /// <summary>
    /// Splits a blob connection string that carries <c>ContainerName</c> (as the Aspire blob container
    /// resource provides it) into the account connection string and the container name.
    /// </summary>
    public (string ConnectionString, string Container) SplitBlobConnection(string connectionString)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (builder.TryGetValue("ContainerName", out var name) && name is string container)
        {
            builder.Remove("ContainerName");
            return (builder.ConnectionString, container);
        }

        return (connectionString, CheckpointContainer);
    }
}
