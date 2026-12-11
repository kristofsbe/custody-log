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

    /// <summary>
    /// Managed key by vault and name instead of <see cref="SigningKeyUri"/>: the vault URI (Aspire sets
    /// <c>ConnectionStrings__vault</c> to it), with <see cref="SigningKeyName"/>.
    /// </summary>
    public Uri? SigningVaultUri { get; set; }

    /// <summary>Key name in <see cref="SigningVaultUri"/>; also the key id when <see cref="SigningKeyId"/> is not set.</summary>
    public string? SigningKeyName { get; set; }

    /// <summary>Optional key version in <see cref="SigningVaultUri"/>; without it the current version signs.</summary>
    public string? SigningKeyVersion { get; set; }

    /// <summary>
    /// User-assigned managed identity for the managed key, the broker and blob storage. Without it the default
    /// credential chain is used (in a container app: the identity in <c>AZURE_CLIENT_ID</c>).
    /// </summary>
    public string? ManagedIdentityClientId { get; set; }

    /// <summary>
    /// PEM <c>PUBLIC KEY</c> files the checkpoint job trusts when it verifies the ledger and the existing
    /// checkpoints before it signs; the key id is the file name without <c>.pub.pem</c>. The public key of a
    /// local signing key is derived and needs no entry; a managed key needs its public key here or in
    /// <see cref="TrustedPublicKeys"/>. Add earlier keys after a key rotation, or the job refuses to sign over
    /// their checkpoints.
    /// </summary>
    public string[] TrustedPublicKeyPaths { get; set; } = [];

    /// <summary>
    /// Trusted public keys as text, key id to PEM <c>PUBLIC KEY</c> (for hosts without files, for example
    /// <c>Worker__TrustedPublicKeys__managed-1</c> in a container app). Same rules as
    /// <see cref="TrustedPublicKeyPaths"/>.
    /// </summary>
    public Dictionary<string, string> TrustedPublicKeys { get; set; } = [];
}
