using System.Diagnostics.Metrics;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.Producer;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerGroupMetricsTests
{
    [Test]
    public async Task GroupGauges_TrackCoordinatorAndRejoinUntilDisposal()
    {
        const string Coordinator = "dekaf.consumer.group.coordinator.id";
        const string State = "dekaf.consumer.group.state";
        string group = $"group-{Guid.NewGuid():N}";
        var values = new Dictionary<string, long>();
        using MeterListener listener = AccumulatorTestHelpers.StartMeterListener(
            [Coordinator, State], onLong: (instrument, value, tags, _) =>
            {
                if (AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingConsumerGroupName) == group &&
                    AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingClientId) == "group-client")
                {
                    values.Add(instrument.Name, value);
                }
            });

        await using (var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions { BootstrapServers = ["localhost:9092"], ClientId = "group-client", GroupId = group },
            Serializers.String, Serializers.String))
        {
            listener.RecordObservableInstruments();
            await Assert.That(values[Coordinator]).IsEqualTo(-1);
            await Assert.That(values[State]).IsEqualTo(0);

            consumer.Subscribe("topic");
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var coordinator = (ConsumerCoordinator)consumer.GetType().GetField("_coordinator", Flags)!.GetValue(consumer)!;
            typeof(ConsumerCoordinator).GetField("_coordinatorId", Flags)!.SetValue(coordinator, 42);
            FieldInfo state = typeof(ConsumerCoordinator).GetField("_state", Flags)!;
            foreach ((CoordinatorState membership, long code) in new[] { (CoordinatorState.Stable, 2L), (CoordinatorState.Joining, 1L) })
            {
                state.SetValue(coordinator, membership);
                values.Clear();
                listener.RecordObservableInstruments();
                await Assert.That(values[Coordinator]).IsEqualTo(42);
                await Assert.That(values[State]).IsEqualTo(code);
            }

            state.SetValue(coordinator, CoordinatorState.Unjoined);
        }

        values.Clear();
        listener.RecordObservableInstruments();
        await Assert.That(values.Count).IsEqualTo(0);
    }
}
