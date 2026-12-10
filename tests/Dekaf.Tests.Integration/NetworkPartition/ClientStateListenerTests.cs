using System.Collections.Concurrent;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.NetworkPartition;

/// <summary>
/// The client state listener reports a broker that goes silent and comes back, without polling.
/// </summary>
[Category("NetworkPartition")]
[NotInParallel("NetworkPartitionKafkaContainer")]
[ClassDataSource<NetworkPartitionKafkaContainer>(Shared = SharedType.PerTestSession)]
public class ClientStateListenerTests(NetworkPartitionKafkaContainer kafka)
{
    [Test]
    [Timeout(180_000)]
    public async Task Producer_BrokerPausedThenResumed_ReportsAllBrokersDownThenRecovered(
        CancellationToken cancellationToken)
    {
        string topic = await kafka.CreateTestTopicAsync();
        var listener = new WaitingClientStateListener();
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("test-client-state-listener")
            .WithAcks(Acks.All)
            .WithRequestTimeout(TimeSpan.FromSeconds(3))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(120))
            .WithMetadataMaxAge(TimeSpan.FromSeconds(3))
            .WithClientStateListener(listener)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);

        await producer.ProduceAsync(topic, "before", "before", cancellationToken);
        await listener.WaitForAsync(
            static c => c is BrokerStateChange { Kind: BrokerStateChangeKind.Connected },
            cancellationToken);

        await kafka.PauseAsync();
        Task<RecordMetadata> duringPause;
        try
        {
            // A request the silent broker never answers times its connection out.
            duringPause = producer.ProduceAsync(topic, "during", "during", cancellationToken).AsTask();
            await listener.WaitForAsync(
                static c => c is ClientConnectivityChange { AllBrokersDown: true },
                cancellationToken);
        }
        finally
        {
            await kafka.TryUnpauseAsync();
        }

        await listener.WaitForAsync(
            static c => c is ClientConnectivityChange { AllBrokersDown: false },
            cancellationToken);
        RecordMetadata delivered = await duringPause;

        await Assert.That(delivered.Offset).IsGreaterThanOrEqualTo(0);
        await Assert.That(listener.Notifications.OfType<BrokerStateChange>()
            .Any(static c => c.Kind is BrokerStateChangeKind.Disconnected or BrokerStateChangeKind.ConnectionFailed))
            .IsTrue();
        await Assert.That(listener.Notifications.OfType<KafkaException>()).IsEmpty();
    }

    private sealed class WaitingClientStateListener : IClientStateListener
    {
        private readonly SemaphoreSlim _received = new(0);

        public ConcurrentQueue<object> Notifications
        {
            get;
        } = new();

        public void OnBrokerStateChanged(BrokerStateChange change)
        {
            Record(change);
        }

        public void OnConnectivityChanged(ClientConnectivityChange change)
        {
            Record(change);
        }

        public void OnFatalError(KafkaException exception)
        {
            Record(exception);
        }

        public async Task WaitForAsync(Func<object, bool> predicate, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            while (!Notifications.Any(predicate))
            {
                await _received.WaitAsync(timeout.Token);
            }
        }

        private void Record(object notification)
        {
            Notifications.Enqueue(notification);
            _received.Release();
        }
    }
}
