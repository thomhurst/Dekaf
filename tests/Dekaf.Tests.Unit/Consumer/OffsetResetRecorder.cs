using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Diagnostics;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Records <c>dekaf.consumer.offset_resets</c> measurements of the current test. The meter is shared
/// by the process, so an <see cref="AsyncLocal{T}"/> leaves out the consumers of tests that run in parallel.
/// </summary>
internal sealed class OffsetResetRecorder : IDisposable
{
    private static readonly AsyncLocal<OffsetResetRecorder?> s_current = new();
    private readonly ConcurrentQueue<OffsetReset> _resets = new();
    private readonly MeterListener _listener;
    private readonly bool _throwOnMeasurement;

    public OffsetResetRecorder(bool throwOnMeasurement = false)
    {
        _throwOnMeasurement = throwOnMeasurement;
        s_current.Value = this;
        _listener = new MeterListener
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName
                    && instrument.Name == "dekaf.consumer.offset_resets")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        _listener.SetMeasurementEventCallback<long>(Record);
        _listener.Start();
    }

    public OffsetReset[] Resets => _resets.ToArray();

    public void Dispose()
    {
        _listener.Dispose();
        s_current.Value = null;
    }

    private void Record(
        Instrument instrument,
        long value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        if (s_current.Value != this)
        {
            return;
        }

        var values = new Dictionary<string, object?>();
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            values.Add(tag.Key, tag.Value);
        }

        _resets.Enqueue(new OffsetReset(
            (string)values["messaging.destination.name"]!,
            (string)values["messaging.destination.partition.id"]!,
            (string?)values["messaging.consumer.group.name"],
            (string)values["dekaf.consumer.offset_reset.reason"]!,
            (string?)values.GetValueOrDefault("dekaf.consumer.offset_reset.policy"),
            value));

        if (_throwOnMeasurement)
        {
            throw new InvalidOperationException("listener failure");
        }
    }
}

internal sealed record OffsetReset(
    string Topic,
    string Partition,
    string? Group,
    string Reason,
    string? Policy,
    long Count = 1);
