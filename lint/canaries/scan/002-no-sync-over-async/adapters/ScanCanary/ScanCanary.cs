// Scan canary for lint/rules/002: scripts/canary-ast-grep-scan.sh copies this tree into a temp root
// and requires `ast-grep scan` to report rule 002 here.
namespace CustodyLog.Adapters.ScanCanary;

internal static class ScanCanary
{
    public static string Load(Task<string> task) => task.Result;
}
