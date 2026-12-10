using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CustodyLog.Proof;

/// <summary>Contents of proof/out/&lt;sha&gt;/&lt;scenario&gt;/&lt;seed&gt;/summary.json.</summary>
internal sealed record Summary(
    string Sha,
    bool Dirty,
    string Scenario,
    int Seed,
    DateTimeOffset StartedAt,
    long DurationMs,
    IReadOnlyDictionary<string, string> ImageDigests,
    IReadOnlyList<AssertionOutcome> Assertions,
    string? Recording,
    IReadOnlyList<string> Notes,
    bool Passed
)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // Readable output for a local file; it is never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}
