using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Dekaf.Outbox;
using Dekaf.Outbox.EntityFrameworkCore;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.SchemaRegistry;
using Microsoft.EntityFrameworkCore;

namespace Dekaf.Tests.Unit.Outbox;

public sealed class OutboxMessageCreateAsyncTests
{
    private const string Topic = "orders";
    private const string ClusterId = "lkc-test";

    [Test]
    public async Task CreateAsync_AssociationBackedSerializer_PreparesAndMatchesCreate()
    {
        using MockSchemaRegistryClient client = await CreateAssociatedClientAsync();
        await using SchemaRegistrySerializer<int> serializer = CreateAssociatedSerializer(client);

        await Assert.That(() => OutboxMessage.Create(Topic, "key", 42, Serializers.String, serializer))
            .Throws<InvalidOperationException>();

        OutboxMessage message = await OutboxMessage.CreateAsync(Topic, "key", 42, Serializers.String, serializer);

        // Preparation is cached, so the synchronous method now works and gives the expected bytes.
        var expected = OutboxMessage.Create(Topic, "key", 42, Serializers.String, serializer);
        await Assert.That(message.Value!.Length).IsEqualTo(6);
        await AssertSameRecordAsync(message, expected);
    }

    [Test]
    public async Task CreateAsync_PendingAssociationLookup_DoesNotBlockTheCaller()
    {
        using MockSchemaRegistryClient client = await CreateAssociatedClientAsync();
        await using SchemaRegistrySerializer<int> serializer = CreateAssociatedSerializer(client);
        client.BlockNextAssociationLookup();

        ValueTask<OutboxMessage> creation =
            OutboxMessage.CreateAsync(Topic, "key", 42, Serializers.String, serializer);
        await client.WaitForBlockedAssociationLookupAsync();
        await Assert.That(creation.IsCompleted).IsFalse();

        client.ReleaseBlockedAssociationLookup();
        OutboxMessage message = await creation;

        await Assert.That(message.Value).IsNotNull();
    }

    [Test]
    public async Task CreateAsync_CacheInvalidatedAfterPreparation_SerializesWithThePreparedSchema()
    {
        using MockSchemaRegistryClient client = await CreateAssociatedClientAsync();
        var resolver = new AssociatedNameStrategy(
            client, new AssociatedNameStrategyOptions { KafkaClusterId = ClusterId });
        await using var inner = new SchemaRegistrySerializer<int>(
            client, WriteByte, resolver, static () => CreateSchema());
        ResolvedSchemaContext prepared = await inner.PrepareAsync(Topic, 42);
        resolver.ClearCache();
        int lookupsBefore = client.AssociationLookupCallCount;
        var serializer = new InvalidatingSerializer(inner, resolver.ClearCache);

        OutboxMessage message = await OutboxMessage.CreateAsync(Topic, "key", 42, Serializers.String, serializer);

        await Assert.That(client.AssociationLookupCallCount - lookupsBefore).IsEqualTo(1);
        await Assert.That(message.Value!.Length).IsEqualTo(6);
        await Assert.That(BinaryPrimitives.ReadInt32BigEndian(message.Value.AsSpan(1))).IsEqualTo(prepared.SchemaId);
        await Assert.That(message.Value[5]).IsEqualTo((byte)42);

        // The invalidation was effective: serialization that relies on the cache fails.
        await Assert.That(() => OutboxMessage.Create(Topic, "key", 42, Serializers.String, inner))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task CreateAsync_PreparesEachComponentBeforeSerializingIt()
    {
        var keySerializer = new PreparingSerializer();
        var valueSerializer = new PreparingSerializer();
        using var cancellation = new CancellationTokenSource();

        OutboxMessage message = await OutboxMessage.CreateAsync(
            Topic, "key", "value", keySerializer, valueSerializer, cancellationToken: cancellation.Token);

        await Assert.That(keySerializer.Calls).IsEquivalentTo(["prepare:orders:Key:key", "serialize:orders:Key:key"]);
        await Assert.That(valueSerializer.Calls)
            .IsEquivalentTo(["prepare:orders:Value:value", "serialize:orders:Value:value"]);
        await Assert.That(keySerializer.PreparationToken).IsEqualTo(cancellation.Token);
        await Assert.That(valueSerializer.PreparationToken).IsEqualTo(cancellation.Token);
        await Assert.That(message.Key!).IsEquivalentTo("key"u8.ToArray());
        await Assert.That(message.Value!).IsEquivalentTo("value"u8.ToArray());
    }

    [Test]
    public async Task CreateAsync_NullKeyAndValue_SkipsPreparation()
    {
        var keySerializer = new PreparingSerializer();
        var valueSerializer = new PreparingSerializer();

        OutboxMessage message = await OutboxMessage.CreateAsync<string, string>(
            Topic, null, null, keySerializer, valueSerializer);

        await Assert.That(keySerializer.Calls).IsEmpty();
        await Assert.That(valueSerializer.Calls).IsEmpty();
        await Assert.That(message.Key).IsNull();
        await Assert.That(message.Value).IsNull();
    }

    [Test]
    public async Task CreateAsync_SerializersWithoutPreparation_CompletesSynchronouslyAndMatchesCreate()
    {
        Headers headers = new Headers().Add("tenant", "a");

        ValueTask<OutboxMessage> creation = OutboxMessage.CreateAsync(
            Topic, "key", "value", Serializers.String, Serializers.String, headers, bucketCount: 32, partition: 3);
        await Assert.That(creation.IsCompletedSuccessfully).IsTrue();
        OutboxMessage message = await creation;

        var expected = OutboxMessage.Create(
            Topic, "key", "value", Serializers.String, Serializers.String, headers, bucketCount: 32, partition: 3);
        await AssertSameRecordAsync(message, expected);
        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CreateAsync_StoresTraceContextOfTheCaller()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serializer = new PreparingSerializer { Preparation = gate.Task };
        Headers callerHeaders = new Headers().Add("tenant", "a");
        using Activity activity = new Activity("enqueue").SetIdFormat(ActivityIdFormat.W3C);
        activity.TraceStateString = "vendor=value";
        activity.Start();

        ValueTask<OutboxMessage> creation = OutboxMessage.CreateAsync(
            Topic, "key", "value", Serializers.String, serializer, callerHeaders);
        activity.Stop();
        gate.SetResult();
        OutboxMessage message = await creation;

        Headers headers = OutboxHeaderCodec.Decode(message.Headers)!;
        await Assert.That(headers.GetFirstAsString("tenant")).IsEqualTo("a");
        await Assert.That(headers.GetFirstAsString("traceparent")).IsEqualTo(activity.Id);
        await Assert.That(headers.GetFirstAsString("tracestate")).IsEqualTo("vendor=value");
        await Assert.That(callerHeaders.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CreateAsync_AlreadyCancelled_DoesNotPrepare()
    {
        var serializer = new PreparingSerializer();

        await Assert.That(async () => await OutboxMessage.CreateAsync(
                Topic, "key", "value", serializer, serializer, cancellationToken: new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();

        await Assert.That(serializer.Calls).IsEmpty();
    }

    [Test]
    public async Task CreateAsync_InvalidArguments_ThrowsBeforeReturningATask()
    {
        await Assert.That(() =>
            {
                _ = OutboxMessage.CreateAsync(
                    Topic, "key", "value", Serializers.String, Serializers.String, bucketCount: 0);
            })
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddOutboxMessageAsync_AddsThePreparedRow()
    {
        using MockSchemaRegistryClient client = await CreateAssociatedClientAsync();
        await using SchemaRegistrySerializer<int> serializer = CreateAssociatedSerializer(client);
        await using EfCoreOutboxStoreTests.OutboxTestContext context = CreateContext();

        OutboxMessage message = await context.AddOutboxMessageAsync(
            Topic, "key", 42, Serializers.String, serializer, bucketCount: 4);

        OutboxMessage tracked = context.ChangeTracker.Entries<OutboxMessage>().Single().Entity;
        await Assert.That(tracked).IsSameReferenceAs(message);
        await AssertSameRecordAsync(
            message, OutboxMessage.Create(Topic, "key", 42, Serializers.String, serializer, bucketCount: 4));
    }

    [Test]
    public async Task AddOutboxMessageAsync_PreparationFails_AddsNoRow()
    {
        using MockSchemaRegistryClient client = await CreateAssociatedClientAsync();
        client.AssociationLookupFailuresRemaining = int.MaxValue;
        await using SchemaRegistrySerializer<int> serializer = CreateAssociatedSerializer(client);
        await using EfCoreOutboxStoreTests.OutboxTestContext context = CreateContext();

        await Assert.That(async () => await context.AddOutboxMessageAsync(
                Topic, "key", 42, Serializers.String, serializer))
            .Throws<SchemaRegistryException>();

        await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AddOutboxMessageAsync_CancelledDuringPreparation_AddsNoRow(bool preparerObservesToken)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serializer = new PreparingSerializer { Preparation = gate.Task, ObservesToken = preparerObservesToken };
        using var cancellation = new CancellationTokenSource();
        await using EfCoreOutboxStoreTests.OutboxTestContext context = CreateContext();

        Task<OutboxMessage> creation = context.AddOutboxMessageAsync(
            Topic, "key", "value", Serializers.String, serializer, cancellationToken: cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        if (!preparerObservesToken)
        {
            gate.SetResult();
        }

        await Assert.That(async () => await creation).Throws<OperationCanceledException>();
        await Assert.That(serializer.Calls).IsEquivalentTo(["prepare:orders:Value:value"]);
        await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();
    }

    private static async Task AssertSameRecordAsync(OutboxMessage actual, OutboxMessage expected)
    {
        await Assert.That(actual.Topic).IsEqualTo(expected.Topic);
        await Assert.That(actual.Key!.AsSpan().SequenceEqual(expected.Key)).IsTrue();
        await Assert.That(actual.Value!.AsSpan().SequenceEqual(expected.Value)).IsTrue();
        await Assert.That(actual.Headers.AsSpan().SequenceEqual(expected.Headers)).IsTrue();
        await Assert.That(actual.Bucket).IsEqualTo(expected.Bucket);
        await Assert.That(actual.Partition).IsEqualTo(expected.Partition);
    }

    // Tracking a row needs the model but no database, so the connection is never opened.
    private static EfCoreOutboxStoreTests.OutboxTestContext CreateContext()
    {
        return new(new DbContextOptionsBuilder<EfCoreOutboxStoreTests.OutboxTestContext>()
            .UseSqlite("DataSource=:memory:")
            .Options);
    }

    private static SchemaRegistrySerializer<int> CreateAssociatedSerializer(ISchemaRegistryClient client)
    {
        return new(
            client,
            WriteByte,
            static () => CreateSchema(),
            SubjectNameStrategy.AssociatedName);
    }

    private static void WriteByte(int value, IBufferWriter<byte> writer)
    {
        writer.GetSpan(1)[0] = (byte)value;
        writer.Advance(1);
    }

    private static Schema CreateSchema()
    {
        return new()
        {
            SchemaType = SchemaType.Json,
            SchemaString = "{\"type\":\"integer\"}"
        };
    }

    private static async Task<MockSchemaRegistryClient> CreateAssociatedClientAsync()
    {
        var client = new MockSchemaRegistryClient();
        await client.CreateAssociationAsync(new AssociationCreateOrUpdateRequest
        {
            ResourceName = Topic,
            ResourceNamespace = ClusterId,
            ResourceId = $"{ClusterId}:{Topic}",
            ResourceType = "topic",
            Associations =
            [
                new AssociationCreateOrUpdateInfo
                {
                    Subject = "orders-associated-value",
                    AssociationType = "value",
                    Lifecycle = "WEAK"
                }
            ]
        });
        return client;
    }

    // Invalidates the cache after either form of preparation, before the caller can serialize.
    private sealed class InvalidatingSerializer(SchemaRegistrySerializer<int> inner, Action invalidate) :
        ISerializer<int>,
        IAsyncSerializerPreparationAdmission<int>
    {
        private readonly IAsyncSerializerPreparationAdmission<int> _admission = inner;

        public async ValueTask PrepareAsync(
            int value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            await _admission.PrepareAsync(value, context, cancellationToken);
            invalidate();
        }

        public async ValueTask<SerializerPreparationAdmission> PrepareForSerializationAsync(
            int value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            SerializerPreparationAdmission admission =
                await _admission.PrepareForSerializationAsync(value, context, cancellationToken);
            invalidate();
            return admission;
        }

        public void Serialize<TWriter>(int value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            inner.Serialize(value, ref destination, context);
        }

        public void SerializePrepared<TWriter>(
            int value,
            ref TWriter destination,
            SerializationContext context,
            in SerializerPreparationAdmission admission)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            _admission.SerializePrepared(value, ref destination, context, in admission);
        }
    }

    private sealed class PreparingSerializer : ISerializer<string>, IAsyncSerializerPreparer<string>
    {
        public List<string> Calls
        {
            get;
        } = [];

        public Task Preparation
        {
            get; init;
        } = Task.CompletedTask;

        public bool ObservesToken
        {
            get; init;
        } = true;

        public CancellationToken PreparationToken
        {
            get; private set;
        }

        public ValueTask PrepareAsync(
            string value, SerializationContext context, CancellationToken cancellationToken = default)
        {
            Calls.Add($"prepare:{context.Topic}:{context.Component}:{value}");
            PreparationToken = cancellationToken;
            return new ValueTask(ObservesToken ? Preparation.WaitAsync(cancellationToken) : Preparation);
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : IBufferWriter<byte>, allows ref struct
        {
            Calls.Add($"serialize:{context.Topic}:{context.Component}:{value}");
            Serializers.String.Serialize(value, ref destination, context);
        }
    }
}
