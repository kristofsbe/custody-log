using System.Diagnostics;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>What one <c>custody</c> run printed (ANSI colors removed) and returned.</summary>
internal sealed record CliResult(int ExitCode, IReadOnlyList<string> Lines);

/// <summary>
/// Runs the real <c>custody</c> binary (built next to the runner) as a child process. Connection strings and
/// key paths go through <c>CUSTODY_*</c> environment variables, so the printed command never shows them.
/// Its stdout is echoed to the terminal as it arrives, colors included.
/// </summary>
internal sealed class CustodyCli(IReadOnlyDictionary<string, string> environment)
{
    private static string Binary => Path.Combine(AppContext.BaseDirectory, "custody.dll");

    /// <summary><c>custody verify --color always</c>, printed as typed.</summary>
    public Task<CliResult> VerifyAsync(CancellationToken cancellationToken) =>
        RunAsync(
            ["verify", "--color", "always"],
            "custody verify --color always",
            cancellationToken
        );

    /// <summary><c>custody checkpoint</c>: the job the worker runs on a schedule, run once now.</summary>
    public Task<CliResult> CheckpointAsync(CancellationToken cancellationToken) =>
        RunAsync(["checkpoint"], "custody checkpoint", cancellationToken);

    /// <summary>Runs <paramref name="args"/>; prints <paramref name="shown"/> as the command.</summary>
    public async Task<CliResult> RunAsync(
        IReadOnlyList<string> args,
        string shown,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(args);
        Terminal.Command(shown);

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Binary);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        start.Environment["DOTNET_NOLOGO"] = "1";
        using var process =
            Process.Start(start)
            ?? throw new InvalidOperationException("could not start custody");
        var lines = new List<string>();
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            Console.WriteLine($"  {line}");
            lines.Add(Terminal.Plain(line));
        }

        await process.WaitForExitAsync(cancellationToken);
        foreach (var line in (await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            Terminal.Bad(line.TrimEnd());
        }

        Terminal.Note($"exit code {process.ExitCode}");
        return new CliResult(process.ExitCode, lines);
    }
}
