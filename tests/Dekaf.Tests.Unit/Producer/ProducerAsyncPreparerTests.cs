using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks.Sources;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;

namespace Dekaf.Tests.Unit.Producer;

// Drives the real KafkaProducer async produce path with a serializer that implements
// IAsyncSerializerPreparer<T>, exercising the preparer gate in ProduceAsyncCore. Uses a
// process-wide ActivityListener, so it must not run alongside other listener tests.
[NotInParallel("ActivityListener")]
public class ProducerAsyncPreparerTests
{
    private const string Topic = "prepare-topic";
    private const string PublishActivityName = "send " + Topic;

    [Test]
    public async Task ActivityListener_IgnoresOtherDekafOperations()
    {
        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> stopped, ActivityListener listener) = ListenForActivities();
        using (listener)
        {
            using (Activity? unrelated = DekafDiagnostics.Source.StartActivity(
                       "send other-topic", ActivityKind.Producer))
            {
                await Assert.That(unrelated).IsNotNull();
            }

            await Assert.That(started).IsEmpty();
            await Assert.That(stopped).IsEmpty();
        }
    }

    [Test]
    public async Task ActivityListener_CapturesConcurrentPublishOperations()
    {
        const int OperationCount = 10_000;
        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> stopped, ActivityListener listener) = ListenForActivities();
        using (listener)
        {
            Parallel.For(0, OperationCount, _ =>
            {
                using Activity? activity = DekafDiagnostics.Source.StartActivity(
                    PublishActivityName, ActivityKind.Producer);
                if (activity is null)
                {
                    throw new InvalidOperationException("Publish activity was not sampled.");
                }
            });

            await Assert.That(started.Count).IsEqualTo(OperationCount);
            await Assert.That(stopped.Count).IsEqualTo(OperationCount);
        }
    }

    // --- Activity lifecycle when preparation faults (regression: a faulting preparer must still
    //     stop and error-tag the started span, matching every other completion path). ---

    [Test]
    public async Task ProduceAsync_PreparerFaultsAsynchronously_StopsAndErrorTagsActivity()
    {
        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> stopped, ActivityListener listener) = ListenForActivities();
        using (listener)
        {
            var valueSerializer = new PreparingSerializer(_ => new ValueTask(Task.FromException(
                new InvalidOperationException("schema registry unreachable"))));

            await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, valueSerializer);
            await ReadyProducerAsync(producer);

            await Assert.That(async () => await producer.ProduceAsync(NewMessage()))
                .Throws<InvalidOperationException>();

            await Assert.That(started.Count).IsGreaterThan(0);
            // No leaked span: every started activity was also stopped.
            await Assert.That(stopped.Count).IsEqualTo(started.Count);
            await Assert.That(started.First().Status).IsEqualTo(ActivityStatusCode.Error);
        }
    }

    [Test]
    public async Task ProduceAsync_PreparerThrowsSynchronously_StopsAndErrorTagsActivity()
    {
        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> stopped, ActivityListener listener) = ListenForActivities();
        using (listener)
        {
            var valueSerializer = new PreparingSerializer(
                _ => throw new InvalidOperationException("schema resolution failed"));

            await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, valueSerializer);
            await ReadyProducerAsync(producer);

            await Assert.That(async () => await producer.ProduceAsync(NewMessage()))
                .Throws<InvalidOperationException>();

            await Assert.That(started.Count).IsGreaterThan(0);
            await Assert.That(stopped.Count).IsEqualTo(started.Count);
            await Assert.That(started.First().Status).IsEqualTo(ActivityStatusCode.Error);
        }
    }

    [Test]
    public async Task ProduceAsync_NullValue_TagsTombstoneOnPublishSpan()
    {
        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> stopped, ActivityListener listener) = ListenForActivities();
        using (listener)
        {
            // Key preparer faults so the produce short-circuits after the span starts —
            // the tombstone tag is set in StartPublishActivity, before preparation.
            var keySerializer = new PreparingSerializer(
                _ => throw new InvalidOperationException("stop before append"));

            await using KafkaProducer<string, string> producer = CreateProducer(keySerializer, Serializers.String);
            await ReadyProducerAsync(producer);

            var message = new ProducerMessage<string, string> { Topic = Topic, Key = "k", Value = null! };
            await Assert.That(async () => await producer.ProduceAsync(message))
                .Throws<InvalidOperationException>();

            await Assert.That(started.Count).IsGreaterThan(0);
            await Assert.That(stopped.Count).IsEqualTo(started.Count);
            await Assert.That((bool?)started.First().GetTagItem("kafka.message.tombstone"))
                .IsTrue();
        }
    }

    [Test]
    public async Task ProduceAsync_NonNullValue_DoesNotTagTombstone()
    {
        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> _, ActivityListener listener) = ListenForActivities();
        using (listener)
        {
            var keySerializer = new PreparingSerializer(
                _ => throw new InvalidOperationException("stop before append"));

            await using KafkaProducer<string, string> producer = CreateProducer(keySerializer, Serializers.String);
            await ReadyProducerAsync(producer);

            await Assert.That(async () => await producer.ProduceAsync(NewMessage()))
                .Throws<InvalidOperationException>();

            await Assert.That(started.Count).IsGreaterThan(0);
            await Assert.That(started.First().GetTagItem("kafka.message.tombstone")).IsNull();
        }
    }

    // --- Both preparers observed even when one faults first (regression: the value preparer must
    //     not be left unawaited/unobserved when the key preparer faults). ---

    [Test]
    public async Task ProduceAsync_KeyPreparerFaultsFirst_StillAwaitsValuePreparer()
    {
        var keyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var valueGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keySerializer = new PreparingSerializer(_ => new ValueTask(keyGate.Task));
        var valueSerializer = new PreparingSerializer(_ => new ValueTask(valueGate.Task));

        await using KafkaProducer<string, string> producer = CreateProducer(keySerializer, valueSerializer);
        await ReadyProducerAsync(producer);

        Task<RecordMetadata> produce = producer.ProduceAsync(NewMessage()).AsTask();

        // Key preparation fails first while value preparation is still in flight.
        keyGate.SetException(new InvalidOperationException("key schema failed"));

        // A sequential "await key; await value" would surface the key fault and complete the produce
        // right here, leaving the value preparer unobserved. Give that path ample time to appear;
        // awaiting both keeps the produce pending until the value preparer also completes.
        for (int i = 0; i < 100 && !produce.IsCompleted; i++)
        {
            await Task.Delay(10);
        }

        await Assert.That(produce.IsCompleted).IsFalse();

        valueGate.SetException(new InvalidOperationException("value schema failed"));

        await Assert.That(async () => await produce).Throws<Exception>();
    }

    // --- A preparer's ValueTask is consumed exactly once before serialization, on both the
    //     synchronously-completed and the asynchronous branch (regression: the synchronous
    //     branch dropped it, so a pooled IValueTaskSource never had GetResult called). ---

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ProduceAsync_ConsumesPreparationValueTaskExactlyOnceBeforeSerialization(
        bool keyPreparer,
        bool completesAfterStatusCheck)
    {
        var source = new TrackingValueTaskSource();
        if (!completesAfterStatusCheck)
        {
            source.Complete();
        }

        var serializer = new ConsumptionObservingSerializer(source);
        await using KafkaProducer<string, string> producer = keyPreparer
            ? CreateProducer(serializer, Serializers.String)
            : CreateProducer(Serializers.String, serializer);
        await ReadyProducerAsync(producer);
        SeedProducerMetadata(producer);

        Task<RecordMetadata> produce = producer.ProduceAsync(NewMessage()).AsTask();
        if (completesAfterStatusCheck)
        {
            await Assert.That(produce.IsCompleted).IsFalse();
            await Assert.That(source.GetResultCount).IsEqualTo(0);
            source.Complete();
        }

        await Assert.That(async () => await produce).Throws<ObservedSerializationException>();

        await Assert.That(serializer.GetResultCountAtSerialize).IsEqualTo(1);
        await Assert.That(source.GetResultCount).IsEqualTo(1);
    }

    // --- A synchronously throwing value preparer must not abandon key preparation that is already
    //     in flight (regression: the sync throw bypassed AwaitBothAsync, leaving the key unobserved). ---

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_ValuePreparerThrowsSynchronouslyWhileKeyPending_AwaitsKeyPreparer(bool admission)
    {
        var keyGate = new TaskCompletionSource<SerializerPreparationAdmission>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ISerializer<string> keySerializer = admission
            ? new GatedAdmissionSerializer(() => new ValueTask<SerializerPreparationAdmission>(keyGate.Task))
            : new PreparingSerializer(_ => new ValueTask(keyGate.Task));
        ISerializer<string> valueSerializer = admission
            ? new GatedAdmissionSerializer(() => throw new InvalidOperationException("value schema failed"))
            : new PreparingSerializer(_ => throw new InvalidOperationException("value schema failed"));

        await using KafkaProducer<string, string> producer = CreateProducer(keySerializer, valueSerializer);
        await ReadyProducerAsync(producer);

        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> stopped, ActivityListener listener) = ListenForActivities();
        using ActivityListener _ = listener;
        Task<RecordMetadata> produce = producer.ProduceAsync(NewMessage()).AsTask();

        // The value fault must wait for the in-flight key preparation instead of surfacing at once.
        await Assert.That(produce.IsCompleted).IsFalse();

        keyGate.SetException(new InvalidOperationException("key schema failed"));

        await Assert.That(async () => await produce).Throws<InvalidOperationException>();
        await Assert.That(producer.RecordAccumulator.BufferedBytes).IsEqualTo(0L);

        await Assert.That(started.Count).IsGreaterThan(0);
        await Assert.That(stopped.Count).IsEqualTo(started.Count);
        await Assert.That(started.First().Status).IsEqualTo(ActivityStatusCode.Error);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_ValuePreparerThrowsSynchronouslyAfterKeyFaulted_ObservesBothFaults(bool admission)
    {
        Task<SerializerPreparationAdmission> keyFault = Task.FromException<SerializerPreparationAdmission>(
            new InvalidOperationException("key schema failed"));
        ISerializer<string> keySerializer = admission
            ? new GatedAdmissionSerializer(() => new ValueTask<SerializerPreparationAdmission>(keyFault))
            : new PreparingSerializer(_ => new ValueTask(keyFault));
        ISerializer<string> valueSerializer = admission
            ? new GatedAdmissionSerializer(() => throw new InvalidOperationException("value schema failed"))
            : new PreparingSerializer(_ => throw new InvalidOperationException("value schema failed"));

        await using KafkaProducer<string, string> producer = CreateProducer(keySerializer, valueSerializer);
        await ReadyProducerAsync(producer);

        (ConcurrentQueue<Activity> started, ConcurrentQueue<Activity> stopped, ActivityListener listener) = ListenForActivities();
        using ActivityListener _ = listener;

        // AwaitBothAsync surfaces the key fault first; the value fault escaping synchronously would not.
        await Assert.That(async () => await producer.ProduceAsync(NewMessage()))
            .Throws<InvalidOperationException>()
            .WithMessage("key schema failed");
        await Assert.That(producer.RecordAccumulator.BufferedBytes).IsEqualTo(0L);

        await Assert.That(started.Count).IsGreaterThan(0);
        await Assert.That(stopped.Count).IsEqualTo(started.Count);
        await Assert.That(started.First().Status).IsEqualTo(ActivityStatusCode.Error);
    }

    // --- Cancellation during preparation is "pre-append": it throws and nothing is buffered. ---

    [Test]
    public async Task ProduceAsync_CancelledDuringPreparation_ThrowsAndDoesNotAppend()
    {
        using var cts = new CancellationTokenSource();
        var valueSerializer = new PreparingSerializer(ct => new ValueTask(Task.Delay(Timeout.Infinite, ct)));

        await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, valueSerializer);
        await ReadyProducerAsync(producer);

        Task<RecordMetadata> produce = producer.ProduceAsync(NewMessage(), cts.Token).AsTask();
        await Task.Yield();
        await Assert.That(produce.IsCompleted).IsFalse();

        cts.Cancel();

        await Assert.That(async () => await produce).Throws<OperationCanceledException>();
        // Pre-append semantics: the message never reached the accumulator.
        await Assert.That(producer.RecordAccumulator.BufferedBytes).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_UsesExactPreparationAdmission(bool componentwise)
    {
        var valueSerializer = new AdmittedPreparingSerializer();
        await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, valueSerializer);
        await ReadyProducerAsync(producer);
        SeedProducerMetadata(producer);

        await Assert.That(async () =>
                await (componentwise
                    ? producer.ProduceAsync(Topic, "k", "v")
                    : producer.ProduceAsync(NewMessage())))
            .Throws<AdmittedSerializationException>();

        await Assert.That(valueSerializer.PrepareForSerializationCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializePreparedCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializeCount).IsEqualTo(0);
        await Assert.That(valueSerializer.ObservedSchemaId).IsEqualTo(17);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_MixedAsyncSerializerUsesPreparationAdmission(bool componentwise)
    {
        var valueSerializer = new AdmittedPreparingSerializer();
        await using KafkaProducer<string, string> producer = CreateProducer(new CompletedAsyncSerializer(), valueSerializer);
        await ReadyProducerAsync(producer);
        SeedProducerMetadata(producer);

        await Assert.That(async () =>
                await (componentwise
                    ? producer.ProduceAsync(Topic, "k", "v")
                    : producer.ProduceAsync(NewMessage())))
            .Throws<AdmittedSerializationException>();

        await Assert.That(valueSerializer.PrepareForSerializationCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializePreparedCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializeCount).IsEqualTo(0);
        await Assert.That(valueSerializer.ObservedSchemaId).IsEqualTo(17);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task FireAsync_UsesExactPreparationAdmission(int overload)
    {
        var valueSerializer = new AdmittedPreparingSerializer();
        await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, valueSerializer);
        await ReadyProducerAsync(producer);
        SeedProducerMetadata(producer);

        switch (overload)
        {
            case 0:
                await producer.FireAsync(NewMessage());
                break;
            case 1:
                await producer.FireAsync(Topic, "k", "v");
                break;
            default:
                await producer.FireAsync(NewMessage(), static (_, _) =>
                {
                });
                break;
        }

        await Assert.That(valueSerializer.PrepareForSerializationCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializePreparedCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializeCount).IsEqualTo(0);
        await Assert.That(valueSerializer.ObservedSchemaId).IsEqualTo(17);
    }

    // The producer keeps per-thread state (cached topic, cached timestamp). A FireAsync call that
    // finishes on another thread must not touch the state of the thread that started it, because
    // that thread can be producing to another topic at the same time.
    [Test]
    public async Task FireAsync_CompletesOnAnotherThread_DoesNotChangeTheCallersThreadCache()
    {
        var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var valueSerializer = new PreparingSerializer(_ => new ValueTask(preparation.Task));
        await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, valueSerializer);
        await ReadyProducerAsync(producer);
        SeedProducerMetadata(producer);

        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callersCache = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finished = new ManualResetEventSlim();

        // A dedicated thread starts with an empty cache and, because it blocks until the record is
        // appended, cannot run the continuation itself.
        var caller = new Thread(() =>
        {
            try
            {
                started.SetResult(producer.FireAsync(NewMessage()).AsTask());
                finished.Wait();
                callersCache.SetResult(GetThreadCache());
            }
            catch (Exception exception)
            {
                started.TrySetException(exception);
                callersCache.TrySetException(exception);
            }
        })
        {
            IsBackground = true
        };
        caller.Start();

        bool pendingBeforePreparation;
        try
        {
            Task fire = await started.Task;
            pendingBeforePreparation = !fire.IsCompleted;
            preparation.SetResult();
            await fire;
        }
        finally
        {
            finished.Set();
        }

        object cache = (await callersCache.Task)!;
        await Assert.That(pendingBeforePreparation).IsTrue();
        await Assert.That(producer.RecordAccumulator.BufferedBytes).IsGreaterThan(0L);
        await Assert.That(GetField<string?>(cache, "CachedTopicName")).IsNull();
        await Assert.That(GetField<long>(cache, "CachedTimestampMs")).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_RoutedSerializerUsesChildPreparationAdmission(bool routeByType)
    {
        var valueSerializer = new AdmittedPreparingSerializer();
        ISerializer<string> router = routeByType
            ? new TypeRoutingSerializer<string>().Register(valueSerializer).Freeze()
            : new TopicRoutingSerializer<string>().Register(Topic, valueSerializer).Freeze();
        await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, router);
        await ReadyProducerAsync(producer);
        SeedProducerMetadata(producer);

        await Assert.That(async () => await producer.ProduceAsync(NewMessage()))
            .Throws<AdmittedSerializationException>();

        await Assert.That(valueSerializer.PrepareForSerializationCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializePreparedCount).IsEqualTo(1);
        await Assert.That(valueSerializer.SerializeCount).IsEqualTo(0);
        await Assert.That(valueSerializer.ObservedSchemaId).IsEqualTo(17);
    }

    [Test]
    public async Task ProduceAsync_RoutedSerializerCancelledDuringPreparation_ThrowsAndDoesNotAppend()
    {
        using var cts = new CancellationTokenSource();
        var valueSerializer = new PreparingSerializer(ct => new ValueTask(Task.Delay(Timeout.Infinite, ct)));
        TopicRoutingSerializer<string> router = new TopicRoutingSerializer<string>()
            .Register(Topic, valueSerializer)
            .Freeze();

        await using KafkaProducer<string, string> producer = CreateProducer(Serializers.String, router);
        await ReadyProducerAsync(producer);

        Task<RecordMetadata> produce = producer.ProduceAsync(NewMessage(), cts.Token).AsTask();
        await Task.Yield();
        await Assert.That(produce.IsCompleted).IsFalse();

        cts.Cancel();

        await Assert.That(async () => await produce).Throws<OperationCanceledException>();
        await Assert.That(producer.RecordAccumulator.BufferedBytes).IsEqualTo(0L);
    }

    private static ProducerMessage<string, string> NewMessage()
    {
        return new()
        {
            Topic = Topic,
            Key = "k",
            Value = "v"
        };
    }

    private static (ConcurrentQueue<Activity> Started, ConcurrentQueue<Activity> Stopped, ActivityListener Listener)
        ListenForActivities()
    {
        var started = new ConcurrentQueue<Activity>();
        var stopped = new ConcurrentQueue<Activity>();
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity => CaptureActivity(started, activity),
            ActivityStopped = activity => CaptureActivity(stopped, activity)
        };
        ActivitySource.AddActivityListener(listener);
        return (started, stopped, listener);
    }

    private static void CaptureActivity(ConcurrentQueue<Activity> activities, Activity activity)
    {
        if (activity.OperationName == PublishActivityName)
        {
            activities.Enqueue(activity);
        }
    }

    private static KafkaProducer<string, string> CreateProducer(
        ISerializer<string> keySerializer,
        ISerializer<string> valueSerializer)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "prepare-test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 4096,
            LingerMs = 10,
            RequestTimeoutMs = 500,
            DeliveryTimeoutMs = 1000,
            CloseTimeoutMs = 1000
        };

        return new KafkaProducer<string, string>(options, keySerializer, valueSerializer);
    }

    private static KafkaProducer<string, string> CreateProducer(
        IAsyncSerializer<string> keySerializer,
        ISerializer<string> valueSerializer)
    {
        return (KafkaProducer<string, string>)Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithClientId("prepare-test-producer")
            .WithBufferMemory(ulong.MaxValue)
            .WithBatchSize(4096)
            .WithLinger(TimeSpan.FromMilliseconds(10))
            .WithRequestTimeout(TimeSpan.FromMilliseconds(500))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(1))
            .WithCloseTimeout(TimeSpan.FromSeconds(1))
            .WithKeySerializer(keySerializer)
            .WithValueSerializer(valueSerializer)
            .Build();
    }

    // Stops the background loops (so nothing tries to reach a broker) and marks the producer
    // initialized, so ProduceAsync reaches the preparer gate instead of the not-initialized guard.
    private static async Task ReadyProducerAsync(KafkaProducer<string, string> producer)
    {
        await producer.StopSenderLoopsForTestingAsync();

        SetField(producer, "_initialized", true);
    }

    private static void SeedProducerMetadata(KafkaProducer<string, string> producer)
    {
        MetadataManager metadataManager = GetField<MetadataManager>(producer, "_metadataManager");
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata
                {
                    NodeId = 0,
                    Host = "localhost",
                    Port = 9092
                }
            ],
            ClusterId = "test-cluster",
            ControllerId = 0,
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 0,
                            ReplicaNodes = [0],
                            IsrNodes = [0]
                        }
                    ]
                }
            ]
        });
    }

    private static object? GetThreadCache()
    {
        return typeof(KafkaProducer<string, string>)
            .GetField("s_threadCache", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null);
    }

    private static T GetField<T>(object target, string name)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        return (T)target.GetType().GetField(name, Flags)!.GetValue(target)!;
    }

    private static void SetField<T>(object target, string name, T value)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        target.GetType().GetField(name, Flags)!.SetValue(target, value);
    }

    // A serializer with a configurable async prerequisite, so a test can make preparation complete,
    // fault, or block on cancellation. Serialization itself defers to the real string serializer.
    private sealed class PreparingSerializer(Func<CancellationToken, ValueTask> prepare)
        : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        public ValueTask PrepareAsync(string value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return prepare(cancellationToken);
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    // A preparer whose ValueTask is backed by an IValueTaskSource, so a test can observe whether
    // the producer consumed it, and how many times, before serialization ran.
    private sealed class ConsumptionObservingSerializer(TrackingValueTaskSource source)
        : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        public int GetResultCountAtSerialize
        {
            get; private set;
        } = -1;

        public ValueTask PrepareAsync(string value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            return new(source, 0);
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            GetResultCountAtSerialize = source.GetResultCount;
            throw new ObservedSerializationException();
        }
    }

    private sealed class TrackingValueTaskSource : IValueTaskSource
    {
        private Action<object?>? _continuation;
        private object? _state;
        private volatile bool _completed;
        private int _getResultCount;

        public int GetResultCount => Volatile.Read(ref _getResultCount);

        public void Complete()
        {
            _completed = true;
            Interlocked.Exchange(ref _continuation, null)?.Invoke(_state);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _completed ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _state = state;
            Volatile.Write(ref _continuation, continuation);
            if (_completed)
            {
                Interlocked.Exchange(ref _continuation, null)?.Invoke(state);
            }
        }

        public void GetResult(short token)
        {
            Interlocked.Increment(ref _getResultCount);
        }
    }

    private sealed class ObservedSerializationException : Exception;

    // An admission serializer whose preparation result is supplied by the test, so key admission can
    // be left pending or faulted and value admission can throw synchronously.
    private sealed class GatedAdmissionSerializer(Func<ValueTask<SerializerPreparationAdmission>> prepare) :
        ISerializer<string>,
        IAsyncSerializerPreparationAdmission<string>
    {
        public ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Producer must request an operation admission.");
        }

        public ValueTask<SerializerPreparationAdmission> PrepareForSerializationAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return prepare();
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            Serializers.String.Serialize(value, ref destination, context);
        }

        public void SerializePrepared<TWriter>(
            string value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class AdmittedPreparingSerializer :
        ISerializer<string>,
        IAsyncSerializerPreparationAdmission<string>
    {
        private static readonly object s_preparedSchema = new();

        public int PrepareForSerializationCount
        {
            get; private set;
        }
        public int SerializePreparedCount
        {
            get; private set;
        }
        public int SerializeCount
        {
            get; private set;
        }
        public int ObservedSchemaId
        {
            get; private set;
        }

        public ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Producer must request an operation admission.");
        }

        public ValueTask<SerializerPreparationAdmission> PrepareForSerializationAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            PrepareForSerializationCount++;
            return new ValueTask<SerializerPreparationAdmission>(
                new SerializerPreparationAdmission("subject-v1", 17, s_preparedSchema));
        }

        public void Serialize<TWriter>(
            string value,
            ref TWriter destination,
            SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            SerializeCount++;
            throw new InvalidOperationException("Invalidated cache path was used.");
        }

        public void SerializePrepared<TWriter>(
            string value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            SerializePreparedCount++;
            ObservedSchemaId = admission.SchemaId;
            throw new AdmittedSerializationException();
        }
    }

    private sealed class CompletedAsyncSerializer : IAsyncSerializer<string>
    {
        public ValueTask SerializeAsync(
            string value,
            IBufferWriter<byte> destination,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            destination.Write("key"u8);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AdmittedSerializationException : Exception;
}
