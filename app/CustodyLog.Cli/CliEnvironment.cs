namespace CustodyLog.Cli;

/// <summary>What the CLI touches outside its arguments, so tests can run it in-process.</summary>
/// <param name="Out">Standard output: the report lines only.</param>
/// <param name="Error">Standard error: usage and could-not-run messages. Never connection strings or keys.</param>
/// <param name="GetVariable">Environment variable lookup.</param>
/// <param name="OutputIsTerminal">True when standard output is a terminal (colors in <c>--color auto</c>).</param>
/// <param name="Time">Clock for <c>signedAt</c>.</param>
internal sealed record CliEnvironment(
    TextWriter Out,
    TextWriter Error,
    Func<string, string?> GetVariable,
    bool OutputIsTerminal,
    TimeProvider Time
)
{
    /// <summary>The real console, process environment and system clock.</summary>
    public static CliEnvironment FromConsole() =>
        new(
            Console.Out,
            Console.Error,
            Environment.GetEnvironmentVariable,
            !Console.IsOutputRedirected,
            TimeProvider.System
        );
}
