namespace CustodyLog.Canary.BannedApi;

// One use per entry in BannedSymbols.txt, each marked `// RS0030`.
// scripts/canary-banned-api.sh requires one RS0030 per marked line and per entry.
public static class UsesBannedSymbols
{
    public static IReadOnlyList<object> All() =>
        [
            DateTime.Now, // RS0030
            DateTime.UtcNow, // RS0030
            DateTimeOffset.Now, // RS0030
            DateTimeOffset.UtcNow, // RS0030
            new Random(), // RS0030
            Random.Shared, // RS0030
        ];
}
