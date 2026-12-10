namespace CustodyLog.Canary.BannedApi;

// One use per entry in BannedSymbols.txt. Each line must produce RS0030.
public static class UsesBannedSymbols
{
    public static IReadOnlyList<object> All() =>
        [
            DateTime.Now,
            DateTime.UtcNow,
            DateTimeOffset.Now,
            DateTimeOffset.UtcNow,
            new Random(),
            Random.Shared,
        ];
}
