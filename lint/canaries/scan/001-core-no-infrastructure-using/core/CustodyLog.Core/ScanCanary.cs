// Scan canary for lint/rules/001: scripts/canary-ast-grep-scan.sh copies this tree into a temp root
// and requires `ast-grep scan` to report rule 001 here, so the rule's `files:` globs must reach core/.
using Microsoft.Extensions.Logging;

namespace CustodyLog.Core;

internal static class ScanCanary
{
    public static string Describe(ILogger logger) => logger.ToString() ?? "";
}
