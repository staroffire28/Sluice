using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Sluice.Portal.Tests.Fakes;

// Captura todos los logs de la app (de cualquier categoría, incluidos los de IHttpClientFactory) para
// comprobar que un secreto no sale en ninguno.
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            provider.Messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
}
