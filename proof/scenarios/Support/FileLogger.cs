using Microsoft.Extensions.Logging;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>
/// Appends log lines to a file in the run's output folder (container start and stop details), so the terminal
/// shows only the story. Never given connection strings: the container library logs ids, images and ports.
/// </summary>
internal sealed class FileLogger(string path) : ILogger
{
    private readonly Lock _lock = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        ArgumentNullException.ThrowIfNull(formatter);
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var line =
            $"{TimeProvider.System.GetUtcNow():O} {logLevel}: {formatter(state, exception)}{(exception is null ? "" : " " + exception)}{Environment.NewLine}";
        lock (_lock)
        {
            File.AppendAllText(path, line);
        }
    }
}
