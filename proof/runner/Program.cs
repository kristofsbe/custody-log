using System.Globalization;
using CustodyLog.Proof;

// Usage:
//   CustodyLog.Proof list       scenario names, one per line
//   CustodyLog.Proof catalog    scenarios with covered paths and expected assertions (JSON)
//   CustodyLog.Proof run <scenario> --seed N --sha SHA --out-root DIR --run-id ID
//       [--dirty] [--recording FILE] [--note TEXT]...
// Exit codes: 0 all assertions passed, 1 the run failed, 2 usage or catalog error.
// scripts/proof.sh is the entry point; it also checks the summary this writes (fail closed).

var problems = Catalog.Problems();
if (problems.Count > 0)
{
    foreach (var problem in problems)
    {
        await Console.Error.WriteLineAsync($"catalog: {problem}");
    }
    return 2;
}

switch (args)
{
    case ["list"]:
        foreach (var entry in Catalog.Entries)
        {
            Console.WriteLine(entry.Name);
        }
        return 0;
    case ["catalog"]:
        Console.WriteLine(Catalog.ToJson());
        return 0;
}

if (args is not ["run", var target, .. var options] || !Options.TryParse(options, out var opts))
{
    await Console.Error.WriteLineAsync(
        "usage: CustodyLog.Proof run <scenario> --seed N --sha SHA --out-root DIR --run-id ID [--dirty] [--recording FILE] [--note TEXT]"
    );
    return 2;
}

var selected = Catalog.Entries.SingleOrDefault(e => e.Name == target);
if (selected is null)
{
    await Console.Error.WriteLineAsync(
        $"unknown scenario '{target}'; known: {string.Join(", ", Catalog.Entries.Select(e => e.Name))}"
    );
    return 2;
}

var time = TimeProvider.System;
var dir = Path.Combine(
    opts.OutRoot,
    opts.Sha,
    selected.Name,
    opts.Seed.ToString(CultureInfo.InvariantCulture)
);
Directory.CreateDirectory(dir);
var file = Path.Combine(dir, "summary.json");
var startedAt = time.GetUtcNow();
var start = time.GetTimestamp();

var context = new ScenarioContext(opts.Seed, dir);

Summary Snapshot(IReadOnlyList<AssertionOutcome> assertions, bool completed, bool passed) =>
    new(
        RunId: opts.RunId,
        Sha: opts.Sha,
        Dirty: opts.Dirty,
        Scenario: selected.Name,
        Seed: opts.Seed,
        StartedAt: startedAt,
        DurationMs: (long)time.GetElapsedTime(start).TotalMilliseconds,
        ImageDigests: new Dictionary<string, string>(context.ImageDigests, StringComparer.Ordinal),
        Assertions: assertions,
        Recording: opts.Recording,
        Notes: opts.Notes,
        Completed: completed,
        Passed: passed
    );

// Written first: a run that stops early (exit, crash, kill) leaves completed=false, never a pass.
await Snapshot([], completed: false, passed: false).WriteAtomicAsync(file);

try
{
    await selected.Scenario.RunAsync(context, CancellationToken.None);
}
#pragma warning disable CA1031 // The runner records any scenario crash as a failed assertion.
catch (Exception ex)
#pragma warning restore CA1031
{
    context.Check(ScenarioContext.CrashAssertion, false, ex.ToString());
}

await context.RunCleanupAsync();

var recorded = context.Assertions.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
var missing = selected.Assertions.Where(n => !recorded.Contains(n)).ToList();
var undeclared = recorded
    .Where(n => !selected.Assertions.Contains(n) && !ScenarioContext.RunnerAssertions.Contains(n))
    .Order(StringComparer.Ordinal)
    .ToList();
if (missing.Count > 0 || undeclared.Count > 0)
{
    context.Check(
        ScenarioContext.CatalogAssertion,
        false,
        $"missing: [{string.Join(", ", missing)}]; undeclared: [{string.Join(", ", undeclared)}]"
    );
}

var passed = context.Assertions.Count > 0 && context.Assertions.All(a => a.Passed);

// completed=true only now, after cleanup finished.
await Snapshot([.. context.Assertions], completed: true, passed).WriteAtomicAsync(file);

Console.WriteLine($"{selected.Name} seed={opts.Seed}: {(passed ? "PASS" : "FAIL")}");
foreach (var a in context.Assertions)
{
    Console.WriteLine($"  [{(a.Passed ? "pass" : "FAIL")}] {a.Name}: {a.Detail}");
}
Console.WriteLine($"  summary: {file}");

return passed ? 0 : 1;

internal sealed record Options(
    int Seed,
    string Sha,
    string OutRoot,
    string RunId,
    bool Dirty,
    string? Recording,
    IReadOnlyList<string> Notes
)
{
    public static bool TryParse(IReadOnlyList<string> args, out Options options)
    {
        int? seed = null;
        string? sha = null;
        string? outRoot = null;
        string? runId = null;
        string? recording = null;
        var dirty = false;
        var notes = new List<string>();
        options = new Options(0, "", "", "", false, null, []);

        for (var i = 0; i < args.Count; i++)
        {
            string? Next() => i + 1 < args.Count ? args[++i] : null;
            switch (args[i])
            {
                case "--seed":
                    if (!int.TryParse(Next(), CultureInfo.InvariantCulture, out var s))
                    {
                        return false;
                    }
                    seed = s;
                    break;
                case "--sha":
                    sha = Next();
                    break;
                case "--out-root":
                    outRoot = Next();
                    break;
                case "--run-id":
                    runId = Next();
                    break;
                case "--recording":
                    recording = Next();
                    break;
                case "--note":
                    if (Next() is { } note)
                    {
                        notes.Add(note);
                    }
                    break;
                case "--dirty":
                    dirty = true;
                    break;
                default:
                    return false;
            }
        }

        if (
            seed is null
            || string.IsNullOrEmpty(sha)
            || string.IsNullOrEmpty(outRoot)
            || string.IsNullOrEmpty(runId)
        )
        {
            return false;
        }

        options = new Options(seed.Value, sha, outRoot, runId, dirty, recording, notes);
        return true;
    }
}
