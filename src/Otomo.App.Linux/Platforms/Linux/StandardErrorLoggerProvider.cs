using Microsoft.Extensions.Logging;

namespace Otomo.App.Linux;

/// <summary>
/// Writes the app's log to standard error, where a desktop session's journal or a terminal picks it up. The GTK4 head
/// has no other log sink; no package is needed for it. Messages never carry secrets (callers log hosts, not URLs).
/// </summary>
internal sealed class StandardErrorLoggerProvider(LogLevel minimum) : ILoggerProvider
{
    private static readonly Lock WriteLock = new();

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, minimum);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, LogLevel minimum) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }
            var line = $"{Level(logLevel)}: {category}: {formatter(state, exception)}";
            lock (WriteLock)
            {
                Console.Error.WriteLine(exception is null ? line : $"{line}{Environment.NewLine}{exception}");
            }
        }

        private static string Level(LogLevel level) => level switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            _ => "crit",
        };
    }
}
