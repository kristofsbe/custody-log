namespace CustodyLog.Adapters.Sql;

/// <summary>Database object names used by the model, the migrations and the tests.</summary>
public static class CustodySchema
{
    public const string Ledger = "ledger";
    public const string LedgerHead = "ledger_head";
    public const string Items = "items";
    public const string Handovers = "handovers";
    public const string ExpiryOutbox = "expiry_outbox";

    /// <summary>
    /// Collation of identity columns (actor, holder, person and unit ids, kind): ordinal and case-sensitive,
    /// so <c>officer-ana</c> and <c>Officer-Ana</c> are different people, in SQL as in C#.
    /// </summary>
    public const string IdentityCollation = "Latin1_General_100_BIN2";

    /// <summary>INSTEAD OF UPDATE, DELETE trigger on <c>ledger</c> that raises <see cref="AppendOnlyErrorNumber"/>.</summary>
    public const string LedgerAppendOnlyTrigger = "ledger_append_only";

    /// <summary>Error number raised by <see cref="LedgerAppendOnlyTrigger"/>.</summary>
    public const int AppendOnlyErrorNumber = 51000;

    /// <summary>Database role of the API and workers: append to the ledger, never change it.</summary>
    public const string AppRole = "custody_app";

    /// <summary>Database role of the verifier: read the ledger, nothing else.</summary>
    public const string VerifierRole = "custody_verifier";

    /// <summary>Filtered unique index: at most one pending handover per item.</summary>
    public const string OnePendingHandoverPerItemIndex = "ux_handovers_item_pending";

    /// <summary>
    /// prevHash of seq 1 and entry hash of the empty ledger: SHA-256 of ASCII "custody-log/genesis/v1"
    /// (docs/ledger-encoding.md section 2).
    /// </summary>
    public static ReadOnlySpan<byte> GenesisHash =>
        [
            0x1d,
            0x53,
            0x03,
            0xfe,
            0x46,
            0x96,
            0xd4,
            0xeb,
            0xbd,
            0x04,
            0xb4,
            0x77,
            0xc3,
            0xcc,
            0x3a,
            0x4b,
            0xbf,
            0xaa,
            0xb0,
            0xac,
            0xae,
            0x24,
            0x6f,
            0x47,
            0x0e,
            0xf6,
            0xe5,
            0x9a,
            0x21,
            0x04,
            0xa8,
            0xf1,
        ];
}
