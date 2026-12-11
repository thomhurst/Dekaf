using System.Diagnostics;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

// Drives the real KafkaConsumer.StartConsumeActivity to pin the semconv contract at the
// call site (span kind, tombstone, and operation), not just the constants it uses.
[NotInParallel("ActivityListener")]
public sealed class ConsumeActivityTests
{
    [Test]
    public async Task StartConsumeActivity_ProcessSpan_TombstoneRecord_SetsConsumerKindAndTombstone()
    {
        using ActivityListener listener = CreateListener();

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 0, batches: Array.Empty<RecordBatch>());

        using Activity? activity = InvokeStartConsumeActivity(
            consumer, pending, offset: 42, isTombstone: true, isProcessSpan: true);

        await Assert.That(activity).IsNotNull();
        // Streaming-path process span: brackets the caller's handling of the record,
        // so the semconv span-kind table maps it to CONSUMER.
        await Assert.That(activity!.Kind).IsEqualTo(ActivityKind.Consumer);
        await Assert.That(activity.OperationName).IsEqualTo("process orders");
        await Assert.That(activity.GetTagItem("messaging.system.name")).IsEqualTo("kafka");
        await Assert.That(activity.GetTagItem("messaging.operation.name")).IsEqualTo("process");
        await Assert.That(activity.GetTagItem("messaging.operation.type")).IsEqualTo("process");
        await Assert.That((bool?)activity.GetTagItem("kafka.message.tombstone")).IsTrue();
        await Assert.That(activity.GetTagItem("messaging.message.body.size")).IsNull();
        await Assert.That(activity.GetTagItem("kafka.offset")).IsEqualTo(42L);
    }

    [Test]
    public async Task StartConsumeActivity_ProcessSpan_RegularRecord_OmitsOptInBodySizeAndTombstone()
    {
        using ActivityListener listener = CreateListener();

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 0, batches: Array.Empty<RecordBatch>());

        using Activity? activity = InvokeStartConsumeActivity(
            consumer, pending, offset: 7, isTombstone: false, isProcessSpan: true);

        await Assert.That(activity).IsNotNull();
        await Assert.That(activity!.Kind).IsEqualTo(ActivityKind.Consumer);
        await Assert.That(activity.GetTagItem("messaging.message.body.size")).IsNull();
        await Assert.That(activity.GetTagItem("kafka.message.tombstone")).IsNull();
        await Assert.That(activity.GetTagItem("kafka.cluster.id")).IsNull();
    }

    [Test]
    public async Task StartConsumeActivity_ReceiveSpan_UsesPollNameAndClientKind()
    {
        using ActivityListener listener = CreateListener();

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 3, batches: Array.Empty<RecordBatch>());

        using Activity? activity = InvokeStartConsumeActivity(
            consumer, pending, offset: 9, isTombstone: false, isProcessSpan: false);

        await Assert.That(activity).IsNotNull();
        // ConsumeOne-path receive span: the activity ends before the record is
        // returned to the caller, so it is a "receive" operation — CLIENT kind.
        await Assert.That(activity!.Kind).IsEqualTo(ActivityKind.Client);
        await Assert.That(activity.OperationName).IsEqualTo("poll orders");
        await Assert.That(activity.GetTagItem("messaging.operation.name")).IsEqualTo("poll");
        await Assert.That(activity.GetTagItem("messaging.operation.type")).IsEqualTo("receive");
        await Assert.That(activity.GetTagItem("messaging.message.body.size")).IsNull();
        await Assert.That(activity.GetTagItem("kafka.offset")).IsEqualTo(9L);
        // The messaging semconv types messaging.destination.partition.id as a string.
        await Assert.That(activity.GetTagItem("messaging.destination.partition.id")).IsEqualTo("3");
    }

    [Test]
    public async Task StartConsumeActivity_PropagationOnlySampling_StartsSpanWithoutTags()
    {
        using ActivityListener listener = CreateListener(ActivitySamplingResult.PropagationData);

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 3, batches: Array.Empty<RecordBatch>());

        using Activity? activity = InvokeStartConsumeActivity(
            consumer, pending, offset: 9, isTombstone: true, isProcessSpan: true);

        // Head sampling declined: the span still propagates context but exports no attributes.
        await Assert.That(activity).IsNotNull();
        await Assert.That(activity!.IsAllDataRequested).IsFalse();
        await Assert.That(activity.TagObjects.Any()).IsFalse();
    }

    [Test]
    public async Task StartConsumeActivity_ProducerContext_LinksEachRecordToItsOwnProducerSpan()
    {
        using ActivityListener listener = CreateListener();

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 0, batches: Array.Empty<RecordBatch>());
        Header[] first =
        [
            new("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"u8.ToArray()),
            new("tracestate", "vendor=value"u8.ToArray())
        ];
        Header[] second = [new("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00"u8.ToArray())];

        using Activity? firstActivity = InvokeStartConsumeActivity(
            consumer, pending, first, offset: 1, isTombstone: false, isProcessSpan: false);
        using Activity? secondActivity = InvokeStartConsumeActivity(
            consumer, pending, second, offset: 2, isTombstone: false, isProcessSpan: false);

        ActivityLink firstLink = firstActivity!.Links.Single();
        ActivityLink secondLink = secondActivity!.Links.Single();
        await Assert.That(firstLink.Context.TraceId.ToHexString()).IsEqualTo("4bf92f3577b34da6a3ce929d0e0e4736");
        await Assert.That(firstLink.Context.SpanId.ToHexString()).IsEqualTo("00f067aa0ba902b7");
        await Assert.That(firstLink.Context.TraceState).IsEqualTo("vendor=value");
        await Assert.That(secondLink.Context.TraceId.ToHexString()).IsEqualTo("0af7651916cd43dd8448eb211c80319c");
        await Assert.That(secondLink.Context.TraceState).IsNull();
        // Links give the consumer span its own trace root rather than a producer parent.
        await Assert.That(firstActivity.ParentSpanId).IsEqualTo(default(ActivitySpanId));
    }

    [Test]
    public async Task StartConsumeActivity_NestedCallFromSampler_KeepsOuterProducerLink()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 0, batches: Array.Empty<RecordBatch>());
        Header[] outer = [new("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"u8.ToArray())];
        Header[] inner = [new("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"u8.ToArray())];
        Activity? innerActivity = null;
        bool nested = false;

        // A sampler that consumes on the same thread re-enters StartConsumeActivity before the
        // outer StartActivity has copied its links.
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
            {
                if (!nested)
                {
                    nested = true;
                    innerActivity = InvokeStartConsumeActivity(
                        consumer, pending, inner, offset: 2, isTombstone: false, isProcessSpan: false);
                }

                return ActivitySamplingResult.AllData;
            }
        };
        ActivitySource.AddActivityListener(listener);

        using Activity? outerActivity = InvokeStartConsumeActivity(
            consumer, pending, outer, offset: 1, isTombstone: false, isProcessSpan: false);
        using Activity? disposeInner = innerActivity;

        await Assert.That(outerActivity!.Links.Single().Context.TraceId.ToHexString())
            .IsEqualTo("4bf92f3577b34da6a3ce929d0e0e4736");
        await Assert.That(innerActivity!.Links.Single().Context.TraceId.ToHexString())
            .IsEqualTo("0af7651916cd43dd8448eb211c80319c");
    }

    [Test]
    public async Task StartConsumeActivity_WithCallerActivity_StartsRootSpanAndRestoresCurrent()
    {
        using ActivityListener listener = CreateListener();
        using var caller = new Activity("caller");
        caller.Start();

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 0, batches: Array.Empty<RecordBatch>());

        using Activity? activity = InvokeStartConsumeActivity(
            consumer, pending, offset: 1, isTombstone: false, isProcessSpan: false);

        await Assert.That(activity).IsNotNull();
        await Assert.That(activity!.Parent).IsNull();
        await Assert.That(activity.ParentSpanId).IsEqualTo(default(ActivitySpanId));
        await Assert.That(Activity.Current).IsSameReferenceAs(caller);
    }

    [Test]
    public async Task StartConsumeActivity_WithoutCallerActivity_LeavesCurrentEmpty()
    {
        using ActivityListener listener = CreateListener();
        Activity.Current = null;

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 0, batches: Array.Empty<RecordBatch>());

        using Activity? activity = InvokeStartConsumeActivity(
            consumer, pending, offset: 1, isTombstone: false, isProcessSpan: true);

        await Assert.That(activity).IsNotNull();
        await Assert.That(Activity.Current).IsNull();
    }

    [Test]
    public async Task StartConsumeActivity_ActivityStartedThrowsWithoutCallerActivity_LeavesCurrentEmpty()
    {
        // ActivityStarted runs after StartActivity has made the span current, so a throwing
        // callback leaves it there without returning it.
        // The listener is process-wide, so consumers in tests running in parallel would also hit
        // it. Throw only for spans started from this test's async flow.
        var isThisTest = new AsyncLocal<bool> { Value = true };
        Activity? startedActivity = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (!isThisTest.Value)
                {
                    return;
                }

                startedActivity = activity;
                throw new InvalidOperationException("listener failure");
            }
        };
        ActivitySource.AddActivityListener(listener);
        Activity.Current = null;

        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        using var pending = PendingFetchData.Create("orders", partitionIndex: 0, batches: Array.Empty<RecordBatch>());

        Exception? thrown = null;
        try
        {
            InvokeStartConsumeActivity(consumer, pending, offset: 1, isTombstone: false, isProcessSpan: false);
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        Activity? leftCurrent = Activity.Current;
        Activity.Current = null;
        startedActivity?.Dispose();

        await Assert.That(thrown).IsNotNull();
        await Assert.That(startedActivity).IsNotNull();
        await Assert.That(leftCurrent).IsNull();
    }

    private static ActivityListener CreateListener(
        ActivitySamplingResult sampling = ActivitySamplingResult.AllData)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => sampling
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static KafkaConsumer<string, string> CreateConsumer()
    {
        return new(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "consume-activity-test"
            },
            Serializers.String,
            Serializers.String);
    }

    private static Activity? InvokeStartConsumeActivity(
        KafkaConsumer<string, string> consumer,
        PendingFetchData pending,
        long offset,
        bool isTombstone,
        bool isProcessSpan)
    {
        return InvokeStartConsumeActivity(consumer, pending, [], offset, isTombstone, isProcessSpan);
    }

    private static Activity? InvokeStartConsumeActivity(
        KafkaConsumer<string, string> consumer,
        PendingFetchData pending,
        Header[] headers,
        long offset,
        bool isTombstone,
        bool isProcessSpan)
    {
        // The headers parameter is a ReadOnlySpan, which MethodInfo.Invoke cannot pass.
        return typeof(KafkaConsumer<string, string>)
            .GetMethod("StartConsumeActivity", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<StartConsumeActivityDelegate>(consumer)(
                pending, headers, offset, isTombstone, isProcessSpan);
    }

    private delegate Activity? StartConsumeActivityDelegate(
        PendingFetchData pending,
        ReadOnlySpan<Header> headers,
        long offset,
        bool isTombstone,
        bool isProcessSpan);
}
