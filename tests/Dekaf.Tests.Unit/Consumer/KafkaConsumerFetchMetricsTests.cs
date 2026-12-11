using System.Diagnostics.Metrics;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Diagnostics;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class KafkaConsumerFetchMetricsTests
{
    [Test]
    [NotInParallel("MeterListener")]
    public async Task RecordFetchDuration_WhenEnabled_ReusesBoxedBrokerId()
    {
        int expectedBrokerId = BitConverter.ToInt32(Guid.NewGuid().ToByteArray());
        List<object> brokerIds = [];

        using MeterListener listener = StartFetchDurationListener((tags) =>
        {
            if (GetTag(tags, DekafDiagnostics.DekafBrokerId) is int metricBrokerId &&
                metricBrokerId == expectedBrokerId)
            {
                brokerIds.Add(GetTag(tags, DekafDiagnostics.DekafBrokerId)!);
            }
        });

        await Assert.That(DekafMetrics.FetchDuration.Enabled).IsTrue();

        long started = InvokeStartFetchDuration();
        InvokeRecordFetchDuration(started, expectedBrokerId);
        InvokeRecordFetchDuration(started, expectedBrokerId);

        await Assert.That(started).IsNotEqualTo(0L);
        await Assert.That(brokerIds.Count).IsEqualTo(2);
        // The broker id is boxed once per broker, not once per fetch.
        await Assert.That(ReferenceEquals(brokerIds[0], brokerIds[1])).IsTrue();
        await Assert.That(ReferenceEquals(brokerIds[0], BrokerMetrics.BrokerIdTagValue(expectedBrokerId))).IsTrue();
    }

    [Test]
    [NotInParallel("MeterListener")]
    public async Task RecordFetchDuration_WithoutStartTimestamp_RecordsNothing()
    {
        // A listener that subscribes mid-fetch must not record a duration measured from 0.
        int expectedBrokerId = BitConverter.ToInt32(Guid.NewGuid().ToByteArray());
        int recorded = 0;

        using MeterListener listener = StartFetchDurationListener((tags) =>
        {
            if (GetTag(tags, DekafDiagnostics.DekafBrokerId) is int metricBrokerId &&
                metricBrokerId == expectedBrokerId)
            {
                recorded++;
            }
        });

        InvokeRecordFetchDuration(0, expectedBrokerId);

        await Assert.That(recorded).IsEqualTo(0);
    }

    private delegate void TagsCallback(ReadOnlySpan<KeyValuePair<string, object?>> tags);

    private static MeterListener StartFetchDurationListener(TagsCallback onMeasurement)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == DekafDiagnostics.MeterName &&
                instrument.Name == "dekaf.consumer.fetch.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name == "dekaf.consumer.fetch.duration")
            {
                onMeasurement(tags);
            }
        });
        listener.Start();
        return listener;
    }

    private static long InvokeStartFetchDuration()
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "StartFetchDuration",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("StartFetchDuration method not found.");

        return (long)method.Invoke(null, null)!;
    }

    private static void InvokeRecordFetchDuration(long started, int brokerId)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "RecordFetchDuration",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("RecordFetchDuration method not found.");

        method.Invoke(null, [started, brokerId]);
    }

    private static object? GetTag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (tag.Key == key)
            {
                return tag.Value;
            }
        }

        return null;
    }
}
