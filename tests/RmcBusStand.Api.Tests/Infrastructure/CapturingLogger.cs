using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace RmcBusStand.Api.Tests.Infrastructure;

/// <summary>Records every log call (level, rendered message, structured values) for assertions.</summary>
public sealed class CapturingLogger<T> : ILogger<T>
{
    public sealed record Line(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Values, Exception? Exception);

    private readonly ConcurrentQueue<Line> _lines = new();

    public IReadOnlyList<Line> Lines => _lines.ToList();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.ToDictionary(p => p.Key, p => p.Value)
            : new Dictionary<string, object?>();
        _lines.Enqueue(new Line(logLevel, formatter(state, exception), values, exception));
    }
}
