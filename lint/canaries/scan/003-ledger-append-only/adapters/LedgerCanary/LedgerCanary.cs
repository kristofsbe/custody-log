// Scan canary for lint/rules/003: scripts/canary-ast-grep-scan.sh copies this tree into a temp root
// and requires `ast-grep scan` to report rule 003 here.
namespace CustodyLog.Adapters.LedgerCanary;

internal static class LedgerCanary
{
    public static void Rewrite(CustodyDbContext db, LedgerRow row) => db.Ledger.Remove(row);
}
