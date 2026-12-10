using System.Collections.Concurrent;
using System.Threading.Channels;
using Dekaf.Diagnostics;
using Dekaf.Errors;

namespace Dekaf.Tests.Unit.Diagnostics;

/// <summary>
/// Records <see cref="IClientStateListener"/> notifications as short strings, in delivery order,
/// for example <c>"7 Disconnected PeerClosed"</c>, <c>"all down"</c> or <c>"fatal"</c>.
/// </summary>
internal sealed class RecordingClientStateListener : IClientStateListener
{
    private readonly Channel<string> _notifications = Channel.CreateUnbounded<string>();

    public ConcurrentQueue<BrokerStateChange> BrokerChanges
    {
        get;
    } = new();

    public ConcurrentQueue<KafkaException> FatalErrors
    {
        get;
    } = new();

    /// <summary>Runs before each notification is recorded; may block or throw.</summary>
    public Action<string>? OnNotification
    {
        get; set;
    }

    public void OnBrokerStateChanged(BrokerStateChange change)
    {
        BrokerChanges.Enqueue(change);
        Record(change.DisconnectReason is { } reason
            ? $"{change.BrokerId} {change.Kind} {reason}"
            : $"{change.BrokerId} {change.Kind}");
    }

    public void OnConnectivityChanged(ClientConnectivityChange change)
    {
        Record(change.AllBrokersDown ? "all down" : "recovered");
    }

    public void OnFatalError(KafkaException exception)
    {
        FatalErrors.Enqueue(exception);
        Record("fatal");
    }

    /// <summary>Waits for the next <paramref name="count"/> notifications.</summary>
    public async Task<string[]> TakeAsync(int count, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string[] taken = new string[count];
        for (int i = 0; i < count; i++)
        {
            taken[i] = await _notifications.Reader.ReadAsync(timeout.Token);
        }

        return taken;
    }

    /// <summary>Returns the notifications already delivered and not yet taken.</summary>
    public string[] Drain()
    {
        var drained = new List<string>();
        while (_notifications.Reader.TryRead(out string? notification))
        {
            drained.Add(notification);
        }

        return [.. drained];
    }

    private void Record(string notification)
    {
        OnNotification?.Invoke(notification);
        _notifications.Writer.TryWrite(notification);
    }
}
