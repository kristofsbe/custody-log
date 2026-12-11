using System.Text.Encodings.Web;
using System.Text.Json;

namespace CustodyLog.Proof;

/// <summary>The scenario catalog the runner serves: proof/scenarios plus, in the ProofCanaries build, lint/canaries/Proof.</summary>
internal static class Catalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IReadOnlyList<CatalogEntry> Entries { get; } =
    [.. ScenarioCatalog.All.Concat(CanaryEntries()).OrderBy(e => e.Name, StringComparer.Ordinal)];

    /// <summary>Problems that make the catalog unusable; the runner refuses to start when there are any.</summary>
    public static IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        foreach (
            var group in Entries
                .GroupBy(e => e.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
        )
        {
            problems.Add($"scenario name '{group.Key}' is used {group.Count()} times");
        }

        foreach (var entry in Entries)
        {
            if (entry.Covers.Count == 0 || entry.Covers.Any(string.IsNullOrWhiteSpace))
            {
                problems.Add($"{entry.Name}: declare at least one non-empty path prefix in Covers");
            }

            if (entry.Assertions.Count == 0 || entry.Assertions.Any(string.IsNullOrWhiteSpace))
            {
                problems.Add($"{entry.Name}: declare at least one non-empty assertion name");
            }

            if (entry.Assertions.Distinct(StringComparer.Ordinal).Count() != entry.Assertions.Count)
            {
                problems.Add($"{entry.Name}: assertion names must be unique");
            }

            if (entry.Assertions.Any(ScenarioContext.RunnerAssertions.Contains))
            {
                problems.Add(
                    $"{entry.Name}: assertion names reserved for the runner cannot be declared"
                );
            }
        }

        return problems;
    }

    /// <summary>The catalog as JSON for scripts/proof.sh and scripts/proof-select.sh.</summary>
    public static string ToJson() =>
        JsonSerializer.Serialize(
            new CatalogDocument(
                ScenarioCatalog.SelectsAll,
                ScenarioCatalog.SelectsNone,
                [.. Entries.Select(e => new CatalogScenario(e.Name, e.Covers, e.Assertions))]
            ),
            JsonOptions
        );

    private static IEnumerable<CatalogEntry> CanaryEntries()
    {
#if PROOF_CANARIES
        return CustodyLog.Proof.Canaries.CanaryCatalog.All;
#else
        return [];
#endif
    }

    private sealed record CatalogDocument(
        IReadOnlyList<string> SelectsAll,
        IReadOnlyList<string> SelectsNone,
        IReadOnlyList<CatalogScenario> Scenarios
    );

    private sealed record CatalogScenario(
        string Name,
        IReadOnlyList<string> Covers,
        IReadOnlyList<string> Assertions
    );
}
