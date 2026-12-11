using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Dekaf.Diagnostics;
using Dekaf.Outbox;
using Dekaf.Producer;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Outbox;

[NotInParallel("ActivityListener")]
public sealed class OutboxTraceContextTests
{
    private const string HeaderName = "x-outbox-message-id";
    private const string StoredTraceparent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static RecordMetadata Metadata
    {
        get;
    } = new()
    {
        Topic = "topic",
        Partition = 0,
        Offset = 1,
        Timestamp = DateTimeOffset.UnixEpoch
    };

    [Test]
    public async Task Create_WithCurrentActivity_StoresTraceContextHeaders()
    {
        using Activity activity = new Activity("enqueue").SetIdFormat(ActivityIdFormat.W3C);
        activity.TraceStateString = "vendor=value";
        activity.Start();

        var message = OutboxMessage.Create("topic", "key", "value", Serializers.String, Serializers.String);

        Headers headers = OutboxHeaderCodec.Decode(message.Headers)!;
        await Assert.That(headers.GetFirstAsString("traceparent")).IsEqualTo(activity.Id);
        await Assert.That(headers.GetFirstAsString("tracestate")).IsEqualTo("vendor=value");
    }

    [Test]
    public async Task Create_WithoutCurrentActivity_StoresNoHeaders()
    {
        // TUnit runs each test under its own Activity.
        Activity.Current = null;

        var message = OutboxMessage.Create("topic", "key", "value", Serializers.String, Serializers.String);

        await Assert.That(message.Headers).IsNull();
    }

    [Test]
    public async Task Create_WithCallerTraceparent_KeepsCallerContextAndHeaders()
    {
        using Activity activity = new Activity("enqueue").SetIdFormat(ActivityIdFormat.W3C).Start();
        Headers callerHeaders = new Headers().Add("traceparent", StoredTraceparent);

        var message = OutboxMessage.Create(
            "topic", "key", "value", Serializers.String, Serializers.String, callerHeaders);

        Headers headers = OutboxHeaderCodec.Decode(message.Headers)!;
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers.GetFirstAsString("traceparent")).IsEqualTo(StoredTraceparent);
    }

    [Test]
    public async Task Create_WithCurrentActivity_DoesNotModifyCallerHeaders()
    {
        using Activity activity = new Activity("enqueue").SetIdFormat(ActivityIdFormat.W3C).Start();
        Headers callerHeaders = new Headers().Add("tenant", "a");

        var message = OutboxMessage.Create(
            "topic", "key", "value", Serializers.String, Serializers.String, callerHeaders);

        await Assert.That(callerHeaders.Count).IsEqualTo(1);
        Headers headers = OutboxHeaderCodec.Decode(message.Headers)!;
        await Assert.That(headers.GetFirstAsString("tenant")).IsEqualTo("a");
        await Assert.That(headers.GetFirstAsString("traceparent")).IsEqualTo(activity.Id);
    }

    [Test]
    public async Task Publish_WithListener_ParentsRelaySpanToStoredContextAndPreservesStoredHeadersUntilInjection()
    {
        OutboxMessage row = Row(new Headers()
            .Add("traceparent", StoredTraceparent)
            .Add("tracestate", "vendor=value")
            .Add("tenant", "a"));
        var stopped = new ConcurrentQueue<Activity>();
        using ActivityListener listener = ListenForStoppedRelaySpans(row, stopped);

        Activity? currentDuringProduce = null;
        ActivityContext sendParentDuringProduce = default;
        Headers? producedHeaders = null;
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                currentDuringProduce = Activity.Current;
                sendParentDuringProduce = DekafDiagnostics.SendParentContext.Value;
                producedHeaders = callInfo.Arg<ProducerMessage<byte[]?, byte[]?>>()!.Headers;
                return new ValueTask<RecordMetadata>(Metadata);
            });
        await using var publisher = new DekafOutboxPublisher(producer, ownsProducer: false);

        Activity? callerActivity = Activity.Current;

        OutboxPublishResult result = await publisher.PublishAsync([row], HeaderName);

        await Assert.That(result.AckedCount).IsEqualTo(1);
        await Assert.That(Activity.Current).IsEqualTo(callerActivity);
        await Assert.That(currentDuringProduce).IsNotNull();
        Activity relay = currentDuringProduce!;
        await Assert.That(relay.OperationName).IsEqualTo("outbox relay topic");
        await Assert.That(relay.TraceId.ToHexString()).IsEqualTo("0af7651916cd43dd8448eb211c80319c");
        await Assert.That(relay.ParentSpanId.ToHexString()).IsEqualTo("b7ad6b7169203331");
        await Assert.That(relay.TraceStateString).IsEqualTo("vendor=value");
        await Assert.That(relay.GetTagItem("messaging.system.name")).IsEqualTo("kafka");
        await Assert.That(relay.GetTagItem("messaging.message.id")).IsEqualTo(row.MessageId.ToString("D"));
        // Successful spans leave the status unset, per the OTel span-status guidance.
        await Assert.That(relay.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(stopped).Contains(relay);

        // The send span parents to the relay span explicitly, not only through Activity.Current.
        await Assert.That(sendParentDuringProduce == relay.Context).IsTrue();
        await Assert.That(DekafDiagnostics.SendParentContext.Value == default).IsTrue();

        // Keep the fallback until the producer actually creates a replacement send span.
        await Assert.That(producedHeaders!.GetFirstAsString("traceparent")).IsEqualTo(StoredTraceparent);
        await Assert.That(producedHeaders.GetFirstAsString("tracestate")).IsEqualTo("vendor=value");
        await Assert.That(producedHeaders.GetFirstAsString("tenant")).IsEqualTo("a");
    }

    [Test]
    public async Task Publish_WithListener_DuplicateStoredHeaders_UsesLastLikeConsumers()
    {
        const string LastTraceparent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        ActivityContext sendParentDuringProduce = default;
        Activity? currentDuringProduce = null;
        Headers? producedHeaders = null;
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                currentDuringProduce = Activity.Current;
                sendParentDuringProduce = DekafDiagnostics.SendParentContext.Value;
                producedHeaders = callInfo.Arg<ProducerMessage<byte[]?, byte[]?>>()!.Headers;
                return new ValueTask<RecordMetadata>(Metadata);
            });
        await using var publisher = new DekafOutboxPublisher(producer, ownsProducer: false);

        OutboxPublishResult result = await publisher.PublishAsync(
            [Row(new Headers()
                .Add("traceparent", "garbage")
                .Add("tracestate", "first=1")
                .Add("traceparent", LastTraceparent)
                .Add("tracestate", "last=2"))],
            HeaderName);

        await Assert.That(result.AckedCount).IsEqualTo(1);
        Activity relay = currentDuringProduce!;
        await Assert.That(relay.TraceId.ToHexString()).IsEqualTo("4bf92f3577b34da6a3ce929d0e0e4736");
        await Assert.That(relay.ParentSpanId.ToHexString()).IsEqualTo("00f067aa0ba902b7");
        await Assert.That(relay.TraceStateString).IsEqualTo("last=2");
        await Assert.That(sendParentDuringProduce == relay.Context).IsTrue();
        await Assert.That(producedHeaders!.GetAll("traceparent").Last().GetValueAsString()).IsEqualTo(LastTraceparent);
        await Assert.That(producedHeaders.GetAll("tracestate").Last().GetValueAsString()).IsEqualTo("last=2");
    }

    [Test]
    public async Task Publish_WithListener_FailedProduce_RecordsErrorOnRelaySpan()
    {
        OutboxMessage row = Row(new Headers().Add("traceparent", StoredTraceparent));
        var stopped = new ConcurrentQueue<Activity>();
        using ActivityListener listener = ListenForStoppedRelaySpans(row, stopped);

        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<RecordMetadata>(new InvalidOperationException("rejected")));
        await using var publisher = new DekafOutboxPublisher(producer, ownsProducer: false);

        OutboxPublishResult result = await publisher.PublishAsync([row], HeaderName);

        await Assert.That(result.AckedCount).IsEqualTo(0);
        Activity relay = stopped.Single();
        await Assert.That(relay.OperationName).IsEqualTo("outbox relay topic");
        await Assert.That(relay.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(relay.GetTagItem("error.type")).IsEqualTo(typeof(InvalidOperationException).FullName);
    }

    [Test]
    public async Task Publish_WithListener_SynchronousShutdownCancellation_DoesNotRecordErrorOnRelaySpan()
    {
        OutboxMessage row = Row(new Headers().Add("traceparent", StoredTraceparent));
        var stopped = new ConcurrentQueue<Activity>();
        using ActivityListener listener = ListenForStoppedRelaySpans(row, stopped);

        using var cts = new CancellationTokenSource();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask<RecordMetadata> (call) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(call.Arg<CancellationToken>());
            });
        await using var publisher = new DekafOutboxPublisher(producer, ownsProducer: false);

        OutboxPublishResult result = await publisher.PublishAsync([row], HeaderName, cts.Token);

        await Assert.That(result.AckedCount).IsEqualTo(0);
        await Assert.That(result.FirstError).IsNull();
        Activity relay = stopped.Single();
        await Assert.That(relay.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(relay.GetTagItem("error.type")).IsNull();
    }

    [Test]
    public async Task Publish_WithListener_InvalidStoredTraceparent_PublishesHeadersUnchanged()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        Activity? currentDuringProduce = null;
        Headers? producedHeaders = null;
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                currentDuringProduce = Activity.Current;
                producedHeaders = callInfo.Arg<ProducerMessage<byte[]?, byte[]?>>()!.Headers;
                return new ValueTask<RecordMetadata>(Metadata);
            });
        await using var publisher = new DekafOutboxPublisher(producer, ownsProducer: false);
        Activity.Current = null;

        OutboxPublishResult result = await publisher.PublishAsync([Row(new Headers().Add("traceparent", "garbage"))], HeaderName);

        await Assert.That(result.AckedCount).IsEqualTo(1);
        await Assert.That(currentDuringProduce).IsNull();
        await Assert.That(producedHeaders!.GetFirstAsString("traceparent")).IsEqualTo("garbage");
    }

    [Test]
    [Arguments(ActivitySamplingResult.None, ActivitySamplingResult.None, false)]
    [Arguments(ActivitySamplingResult.AllDataAndRecorded, ActivitySamplingResult.None, false)]
    [Arguments(ActivitySamplingResult.None, ActivitySamplingResult.AllDataAndRecorded, false)]
    [Arguments(ActivitySamplingResult.AllDataAndRecorded, ActivitySamplingResult.AllDataAndRecorded, false)]
    [Arguments(ActivitySamplingResult.AllDataAndRecorded, ActivitySamplingResult.AllDataAndRecorded, true)]
    // ActivityListenerIsolation detaches TUnit's process-wide listener, changing sampling for
    // every ActivitySource (including TUnit's per-test activities) while it is detached.
    [NotInParallel]
    public async Task Publish_ReplacesStoredHeadersOnlyWhenSendActivityExists(
        ActivitySamplingResult relaySampling, ActivitySamplingResult sendSampling, bool removeListener)
    {
        using var isolation = new ActivityListenerIsolation();
        Headers callerHeaders = new Headers()
            .Add("traceparent", "invalid-earlier-parent")
            .Add("tracestate", "earlier=value")
            .Add("traceparent", StoredTraceparent)
            .Add("tracestate", "vendor=value")
            .Add("tenant", "a");
        OutboxMessage row = Row(callerHeaders);
        byte[] originalBlob = row.Headers!.ToArray();
        Activity? relay = null;
        Activity? send = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Kind == ActivityKind.Producer ? sendSampling : relaySampling
        };
        listener.ActivityStarted = activity =>
        {
            if (activity.Kind == ActivityKind.Internal)
            {
                relay = activity;
                if (removeListener)
                {
                    listener.Dispose();
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        await using var realProducer = (KafkaProducer<byte[]?, byte[]?>)Kafka.CreateProducer<byte[]?, byte[]?>()
            .WithBootstrapServers("localhost:9092").Build();
        StartPublishActivityDelegate start = typeof(KafkaProducer<byte[]?, byte[]?>)
            .GetMethod("StartPublishActivity", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<StartPublishActivityDelegate>(realProducer);
        Headers? published = null;
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                send = start(call.Arg<ProducerMessage<byte[]?, byte[]?>>(), out published);
                send?.Stop();
                return new ValueTask<RecordMetadata>(Metadata);
            });
        await using var publisher = new DekafOutboxPublisher(producer, ownsProducer: false);
        Activity? callerActivity = Activity.Current;

        OutboxPublishResult result = await publisher.PublishAsync([row], HeaderName);

        await Assert.That(result.FirstError).IsNull();
        await Assert.That(result.AckedCount).IsEqualTo(1);
        await Assert.That(Activity.Current).IsEqualTo(callerActivity);
        await Assert.That(DekafDiagnostics.SendParentContext.Value == default).IsTrue();
        await Assert.That(row.Headers!.SequenceEqual(originalBlob)).IsTrue();
        await Assert.That(callerHeaders.Count).IsEqualTo(5);
        await Assert.That(callerHeaders.GetAll("traceparent").Last().GetValueAsString()).IsEqualTo(StoredTraceparent);
        await Assert.That(published!.GetFirstAsString("tenant")).IsEqualTo("a");
        if (sendSampling != ActivitySamplingResult.None && !removeListener)
        {
            await Assert.That(send).IsNotNull();
            await Assert.That(send!.ParentSpanId).IsEqualTo(relay?.SpanId ?? ActivitySpanId.CreateFromString("b7ad6b7169203331"));
            await Assert.That(send.TraceId.ToHexString()).IsEqualTo("0af7651916cd43dd8448eb211c80319c");
            await Assert.That(published.GetAll("traceparent").Count()).IsEqualTo(1);
            await Assert.That(published.GetAll("tracestate").Count()).IsEqualTo(1);
            await Assert.That(published.GetFirstAsString("traceparent")).IsEqualTo(send.Id);
            await Assert.That(published.GetFirstAsString("tracestate")).IsEqualTo("vendor=value");
        }
        else
        {
            await Assert.That(send).IsNull();
            await Assert.That(published.GetAll("traceparent").Count()).IsEqualTo(2);
            await Assert.That(published.GetAll("traceparent").Last().GetValueAsString()).IsEqualTo(StoredTraceparent);
            await Assert.That(published.GetAll("tracestate").Last().GetValueAsString()).IsEqualTo("vendor=value");
        }
    }

    private delegate Activity? StartPublishActivityDelegate(
        ProducerMessage<byte[]?, byte[]?> message, out Headers? headers);

    private static OutboxMessage Row(Headers headers)
    {
        return new()
        {
            Id = 1,
            MessageId = Guid.NewGuid(),
            Bucket = 0,
            Topic = "topic",
            Key = [1],
            Value = [2],
            Headers = OutboxHeaderCodec.Encode(headers),
            CreatedAtUtc = new DateTimeOffset(2026, 7, 22, 0, 0, 0, TimeSpan.Zero)
        };
    }

    // Completion callbacks can stop spans on background threads. Keep only this row's
    // relay span in a thread-safe collection.
    private static ActivityListener ListenForStoppedRelaySpans(OutboxMessage row, ConcurrentQueue<Activity> stopped)
    {
        string messageId = row.MessageId.ToString("D");
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem(DekafDiagnostics.MessagingMessageId), messageId))
                {
                    stopped.Enqueue(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
