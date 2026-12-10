using System.Globalization;
using CustodyLog.Proof;

// Usage:
//   CustodyLog.Proof list
//   CustodyLog.Proof run <scenario|all> --seed N --sha SHA --out-root DIR
//       [--dirty] [--recording FILE] [--note TEXT]...
// Exit codes: 0 all assertions passed, 1 an assertion failed, 2 usage error.

var scenarios = ScenarioCatalog.All.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

if (args is ["list"])
{
    foreach (var s in scenarios)
    {
        Console.WriteLine(s.Name);
    }
    return 0;
}

if (args is not ["run", var target, .. var options] || !Options.TryParse(options, out var opts))
{
    await Console.Error.WriteLineAsync(
        "usage: CustodyLog.Proof run <scenario|all> --seed N --sha SHA --out-root DIR [--dirty] [--recording FILE] [--note TEXT]"
    );
    return 2;
}

var selected = target == "all" ? scenarios : scenarios.Where(s => s.Name == target).ToList();
if (selected.Count == 0)
{
    await Console.Error.WriteLineAsync(
        $"unknown scenario '{target}'; known: {string.Join(", ", scenarios.Select(s => s.Name))}"
    );
    return 2;
}

var time = TimeProvider.System;
var allPassed = true;
foreach (var scenario in selected)
{
    var context = new ScenarioContext(opts.Seed);
    var startedAt = time.GetUtcNow();
    var start = time.GetTimestamp();
    try
    {
        await scenario.RunAsync(context, CancellationToken.None);
    }
#pragma warning disable CA1031 // The runner records any scenario crash as a failed assertion.
    catch (Exception ex)
#pragma warning restore CA1031
    {
        context.Check("scenario completed without exception", false, ex.ToString());
    }

    var passed = context.Assertions.Count > 0 && context.Assertions.All(a => a.Passed);
    var notes = opts.Notes.ToList();
    if (context.Assertions.Count == 0)
    {
        notes.Add("scenario recorded no assertions; treated as failed");
    }

    var summary = new Summary(
        Sha: opts.Sha,
        Dirty: opts.Dirty,
        Scenario: scenario.Name,
        Seed: opts.Seed,
        StartedAt: startedAt,
        DurationMs: (long)time.GetElapsedTime(start).TotalMilliseconds,
        ImageDigests: new Dictionary<string, string>(),
        Assertions: context.Assertions,
        Recording: opts.Recording,
        Notes: notes,
        Passed: passed
    );

    var dir = Path.Combine(
        opts.OutRoot,
        opts.Sha,
        scenario.Name,
        opts.Seed.ToString(CultureInfo.InvariantCulture)
    );
    Directory.CreateDirectory(dir);
    var file = Path.Combine(dir, "summary.json");
    await File.WriteAllTextAsync(file, summary.ToJson());

    Console.WriteLine($"{scenario.Name} seed={opts.Seed}: {(passed ? "PASS" : "FAIL")}");
    foreach (var a in context.Assertions)
    {
        Console.WriteLine($"  [{(a.Passed ? "pass" : "FAIL")}] {a.Name}: {a.Detail}");
    }
    Console.WriteLine($"  summary: {file}");
    allPassed &= passed;
}

return allPassed ? 0 : 1;

internal sealed record Options(
    int Seed,
    string Sha,
    string OutRoot,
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
        string? recording = null;
        var dirty = false;
        var notes = new List<string>();
        options = new Options(0, "", "", false, null, []);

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

        if (seed is null || string.IsNullOrEmpty(sha) || string.IsNullOrEmpty(outRoot))
        {
            return false;
        }

        options = new Options(seed.Value, sha, outRoot, dirty, recording, notes);
        return true;
    }
}
