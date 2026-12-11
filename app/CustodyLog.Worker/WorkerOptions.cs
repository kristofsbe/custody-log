namespace CustodyLog.Worker;

/// <summary>Worker settings (configuration section <c>Worker</c>). Connection strings and keys are never logged.</summary>
internal sealed class WorkerOptions
{
    public const string Section = "Worker";

    /// <summary>Connection string names: database (app login), message broker, checkpoint blob storage.</summary>
    public const string DatabaseConnection = "Custody";

    /// <summary>Optional: the verifier login (SELECT on the ledger only) for the checkpoint job's head read.</summary>
    public const string VerifierConnection = "Verifier";
    public const string BrokerConnection = "messaging";
    public const string CheckpointsConnection = "checkpoints";

    /// <summary>Queue with duplicate detection that receives the scheduled expiry messages.</summary>
    public string ExpiryQueue { get; set; } = "handover-expiry";

    /// <summary>Seconds between outbox passes.</summary>
    public int DispatchIntervalSeconds { get; set; } = 2;

    /// <summary>Outbox rows per pass.</summary>
    public int DispatchBatchSize { get; set; } = 50;

    /// <summary>Seconds between recovery passes for lost expiry messages; 0 turns the recovery pass off.</summary>
    public int RecoveryIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// A pending handover is recovered only this long after its <c>expiresAt</c> (database clock), so the
    /// scheduled message and its retries get their chance first. Also the first backoff.
    /// </summary>
    public int RecoveryGraceSeconds { get; set; } = 120;

    /// <summary>Recovery messages per pass at most.</summary>
    public int RecoveryBatchSize { get; set; } = 20;

    /// <summary>Longest wait between two recovery attempts for one handover (the backoff doubles up to it).</summary>
    public int RecoveryMaxBackoffSeconds { get; set; } = 3600;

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
    /// PEM <c>PUBLIC KEY</c> files the checkpoint job trusts when it verifies the ledger and the existing
    /// checkpoints before it signs; the key id is the file name without <c>.pub.pem</c>. The public key of a
    /// local signing key is derived and needs no entry; a managed key needs its public key here. Add earlier
    /// keys after a key rotation, or the job refuses to sign over their checkpoints.
    /// </summary>
    public string[] TrustedPublicKeyPaths { get; set; } = [];

    /// <summary>
    /// Splits a blob connection string that carries <c>ContainerName</c> (as the Aspire blob container
    /// resource provides it) into the account connection string and the container name.
    /// </summary>
    public (string ConnectionString, string Container) SplitBlobConnection(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        // Split by hand: account keys end in '=' and a rebuilt connection string could quote them.
        const string key = "ContainerName=";
        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var container = parts
            .Where(p => p.Trim().StartsWith(key, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Trim()[key.Length..])
            .LastOrDefault();
        var account = string.Join(
            ';',
            parts.Where(p => !p.Trim().StartsWith(key, StringComparison.OrdinalIgnoreCase))
        );
        return (account, string.IsNullOrEmpty(container) ? CheckpointContainer : container);
    }
}
