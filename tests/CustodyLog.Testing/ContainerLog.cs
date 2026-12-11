using Microsoft.Extensions.Logging;

namespace CustodyLog.Testing;

/// <summary>
/// Where the fixtures' container library logs go. Null keeps the library default; the proof runner sets a file
/// logger so its terminal recording shows only the scenario.
/// </summary>
public static class ContainerLog
{
    public static ILogger? Logger { get; set; }
}
