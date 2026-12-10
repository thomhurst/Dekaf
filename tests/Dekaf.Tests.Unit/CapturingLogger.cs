using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit;

/// <summary>
/// Thread-safe ILogger that records every entry for assertion. Shared so tests stop
/// carrying private copies (several older test files still do — consolidate onto this
/// when touching them).
/// </summary>
internal sealed class CapturingLogger : ILogger
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Messages
    {
        get;
    } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return true;
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Messages.Enqueue((logLevel, formatter(state, exception)));
    }
}

/// <summary>
/// <see cref="CapturingLogger"/> for a constructor that takes an <see cref="ILogger{TCategoryName}"/>.
/// </summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly CapturingLogger _inner = new();

    public ConcurrentQueue<(LogLevel Level, string Message)> Messages => _inner.Messages;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return _inner.BeginScope(state);
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return _inner.IsEnabled(logLevel);
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}

/// <summary>
/// Logger factory that hands every category the same <see cref="CapturingLogger"/>.
/// </summary>
internal sealed class CapturingLoggerFactory(CapturingLogger logger) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName)
    {
        return logger;
    }

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }
}
