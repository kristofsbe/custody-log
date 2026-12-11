namespace CustodyLog.Adapters.Sql.Rows;

/// <summary>
/// Expiry outbox (table <c>expiry_outbox</c>): written in the same transaction as the handover request,
/// so an expiry can never be lost; a dispatcher schedules the message and sets <see cref="DispatchedAt"/>.
/// </summary>
public sealed class ExpiryOutboxRow
{
    public Guid HandoverId { get; set; }
    public DateTime DueAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public int Attempts { get; set; }

    /// <summary>Recovery messages sent for this handover by the worker's recovery pass.</summary>
    public int RecoveryAttempts { get; set; }

    /// <summary>The recovery pass leaves the row alone until then (backoff; database clock).</summary>
    public DateTime? NextRecoveryAt { get; set; }
}
