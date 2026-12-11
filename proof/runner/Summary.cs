using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CustodyLog.Proof;

/// <summary>Contents of proof/out/&lt;sha&gt;/&lt;scenario&gt;/&lt;seed&gt;/summary.json.</summary>
/// <remarks>
/// The runner writes it twice, each time atomically (temp file + rename): with <c>completed: false</c>
/// before the scenario starts, and with <c>completed: true</c> after cleanup finished. scripts/proof.sh
/// accepts only a file with this run's <c>runId</c>, <c>completed</c> and <c>passed</c>.
/// </remarks>
internal sealed record Summary(
    string RunId,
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
    bool Completed,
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

    /// <summary>Writes via a temp file and a rename, so a reader never sees a partial file.</summary>
    public async Task WriteAtomicAsync(string file)
    {
        var temp = $"{file}.{RunId}.tmp";
        await File.WriteAllTextAsync(temp, ToJson());
        File.Move(temp, file, overwrite: true);
    }
}
