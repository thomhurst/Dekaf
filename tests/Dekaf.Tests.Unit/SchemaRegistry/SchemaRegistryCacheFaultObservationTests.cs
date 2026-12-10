using Avro.Generic;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Avro;
using Dekaf.SchemaRegistry.Avro.Poco;
using Dekaf.SchemaRegistry.Protobuf;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.SchemaRegistry.ProtobufFixtures;
using NSubstitute;

namespace Dekaf.Tests.Unit.SchemaRegistry;

/// <summary>
/// A cached schema fetch keeps running after its waiters cancel. When it then fails, the failure
/// must not reach <see cref="TaskScheduler.UnobservedTaskException"/>.
/// </summary>
public sealed class SchemaRegistryCacheFaultObservationTests
{
    private const string Topic = "fault-observation";

    [Test]
    public async Task AvroWriterSchemaCache_FailureAfterWaitersCancel_IsObserved()
    {
        var failure = new SchemaRegistryException(50001, "late writer schema failure");
        using var probe = new UnobservedTaskExceptionProbe(failure);

        bool waitersCancelled = false;
        bool unobserved = await probe.RunAndCollectAsync(async () =>
        {
            var gate = new TaskCompletionSource<Schema>();
            ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
            registry.GetSchemaAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(gate.Task);
            await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(registry);
            using var cancellation = new CancellationTokenSource();

            Task<Avro.Schema> warmup = deserializer.WarmupAsync(1, cancellation.Token);
            waitersCancelled = await CancelAndFailAsync(warmup, cancellation, gate, failure);
        });

        await Assert.That(waitersCancelled).IsTrue();
        await Assert.That(unobserved).IsFalse();
    }

    [Test]
    public async Task AvroGuidSchemaCache_FailureAfterWaitersCancel_IsObserved()
    {
        var failure = new SchemaRegistryException(50001, "late Avro GUID failure");
        using var probe = new UnobservedTaskExceptionProbe(failure);

        bool waitersCancelled = false;
        bool unobserved = await probe.RunAndCollectAsync(async () =>
        {
            (ISchemaRegistryClient registry, TaskCompletionSource<Schema> gate) = CreateGuidRegistry();
            await using var deserializer = new AvroSchemaRegistryDeserializer<GenericRecord>(
                registry,
                new AvroDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header });

            waitersCancelled = await PrepareCancelAndFailAsync(deserializer, [], gate, failure);
        });

        await Assert.That(waitersCancelled).IsTrue();
        await Assert.That(unobserved).IsFalse();
    }

    [Test]
    public async Task AvroPocoGuidSchemaCache_FailureAfterWaitersCancel_IsObserved()
    {
        var failure = new SchemaRegistryException(50001, "late Avro POCO GUID failure");
        using var probe = new UnobservedTaskExceptionProbe(failure);

        bool waitersCancelled = false;
        bool unobserved = await probe.RunAndCollectAsync(async () =>
        {
            (ISchemaRegistryClient registry, TaskCompletionSource<Schema> gate) = CreateGuidRegistry();
            await using AvroPocoSchemaRegistryDeserializer<PocoNullableStructRecord, PocoNullableStructRecord.AvroCodec> deserializer = PocoNullableStructRecord.CreateAvroDeserializer(
                registry,
                new AvroDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header });

            waitersCancelled = await PrepareCancelAndFailAsync(deserializer, [], gate, failure);
        });

        await Assert.That(waitersCancelled).IsTrue();
        await Assert.That(unobserved).IsFalse();
    }

    [Test]
    public async Task ProtobufGuidSchemaCache_FailureAfterWaitersCancel_IsObserved()
    {
        var failure = new SchemaRegistryException(50001, "late Protobuf GUID failure");
        using var probe = new UnobservedTaskExceptionProbe(failure);

        bool waitersCancelled = false;
        bool unobserved = await probe.RunAndCollectAsync(async () =>
        {
            (ISchemaRegistryClient registry, TaskCompletionSource<Schema> gate) = CreateGuidRegistry();
            await using var deserializer = new ProtobufSchemaRegistryDeserializer<TestMessage>(
                registry,
                new ProtobufDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header });

            waitersCancelled = await PrepareCancelAndFailAsync(deserializer, [0], gate, failure);
        });

        await Assert.That(waitersCancelled).IsTrue();
        await Assert.That(unobserved).IsFalse();
    }

    [Test]
    public async Task JsonGuidSchemaCache_FailureAfterWaitersCancel_IsObserved()
    {
        var failure = new SchemaRegistryException(50001, "late JSON GUID failure");
        using var probe = new UnobservedTaskExceptionProbe(failure);

        bool waitersCancelled = false;
        bool unobserved = await probe.RunAndCollectAsync(async () =>
        {
            (ISchemaRegistryClient registry, TaskCompletionSource<Schema> gate) = CreateGuidRegistry();
            await using var deserializer = new JsonSchemaRegistryDeserializer<int>(
                registry,
                jsonOptions: null,
                new SchemaRegistryDeserializerConfig { SchemaIdStrategy = SchemaIdDeserializerStrategy.Header });

            waitersCancelled = await PrepareCancelAndFailAsync(deserializer, [], gate, failure);
        });

        await Assert.That(waitersCancelled).IsTrue();
        await Assert.That(unobserved).IsFalse();
    }

    private static (ISchemaRegistryClient Registry, TaskCompletionSource<Schema> Gate) CreateGuidRegistry()
    {
        var gate = new TaskCompletionSource<Schema>();
        ISchemaRegistryClient registry = Substitute.For<ISchemaRegistryClient>();
        registry.GetSchemaByGuidAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(gate.Task);
        return (registry, gate);
    }

    private static async Task<bool> PrepareCancelAndFailAsync<T>(
        IDeserializer<T> deserializer,
        byte[] messageIndexes,
        TaskCompletionSource<Schema> gate,
        Exception failure)
    {
        byte[] frame = SchemaIdentityFraming.CreateSchemaGuidFrame(Guid.NewGuid());
        byte[] header = [.. frame, .. messageIndexes];
        var context = new SerializationContext
        {
            Topic = Topic,
            Component = SerializationComponent.Value,
            Headers = new Headers(1).Add(SchemaIdentityHeaderNames.Value, header)
        };
        using var cancellation = new CancellationTokenSource();

        Task preparation = ((IAsyncDeserializerPreparer<T>)deserializer)
            .PrepareAsync("{}"u8.ToArray(), context, cancellation.Token)
            .AsTask();
        return await CancelAndFailAsync(preparation, cancellation, gate, failure);
    }

    private static async Task<bool> CancelAndFailAsync(
        Task waiter,
        CancellationTokenSource cancellation,
        TaskCompletionSource<Schema> gate,
        Exception failure)
    {
        // Plain checks and a synchronous Cancel only: a TUnit assertion on the waiter, or resuming
        // on another thread after CancelAsync, kept the cached fetch task reachable past the
        // collection that should surface the unobserved fault, so the test passed without the fix.
        bool pendingBeforeCancel = !waiter.IsCompleted;
        cancellation.Cancel();
        await Task.WhenAny(waiter);
        bool cancelled = waiter.IsCanceled;

        // Every waiter has gone; the shared fetch now fails with nobody awaiting it.
        gate.SetException(failure);
        return pendingBeforeCancel && cancelled;
    }
}
