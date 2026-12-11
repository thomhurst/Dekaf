using System.Diagnostics;
using System.Reflection;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

// Drives the real producer span code to pin which work a propagation-only span skips.
[NotInParallel("ActivityListener")]
public sealed class ProducerActivityTests
{
    [Test]
    public async Task StartPublishActivity_PropagationOnlySampling_InjectsContextWithoutTags()
    {
        using ActivityListener listener = CreateListener(ActivitySamplingResult.PropagationData);
        await using KafkaProducer<int, string> producer = CreateProducer();

        Activity? activity = StartPublishActivity(producer, key: 42, out Headers? headers);
        using (activity)
        {
            // Head sampling declined: the trace context still propagates, but the span exports
            // no attributes, so the key is never formatted and no tag is stored.
            await Assert.That(activity).IsNotNull();
            await Assert.That(activity!.IsAllDataRequested).IsFalse();
            await Assert.That(activity.TagObjects.Any()).IsFalse();
            await Assert.That(headers?.GetFirstAsString(TraceContextPropagator.TraceparentHeader)).IsNotNull();
        }
    }

    [Test]
    public async Task StartPublishActivity_AllDataSampling_SetsTags()
    {
        using ActivityListener listener = CreateListener(ActivitySamplingResult.AllData);
        await using KafkaProducer<int, string> producer = CreateProducer();

        Activity? activity = StartPublishActivity(producer, key: 42, out _);
        using (activity)
        {
            await Assert.That(activity).IsNotNull();
            await Assert.That(activity!.GetTagItem(DekafDiagnostics.MessagingSystem)).IsEqualTo("kafka");
            await Assert.That(activity.GetTagItem(DekafDiagnostics.MessagingDestinationName)).IsEqualTo("orders");
            await Assert.That(activity.GetTagItem(DekafDiagnostics.MessagingMessageKey)).IsEqualTo("42");
        }
    }

    [Test]
    [Arguments(ActivitySamplingResult.PropagationData, false)]
    [Arguments(ActivitySamplingResult.AllData, true)]
    public async Task AwaitWithActivity_Success_TagsPartitionAndOffsetOnlyForRecordedSpans(
        ActivitySamplingResult sampling,
        bool expectTags)
    {
        using ActivityListener listener = CreateListener(sampling);
        Activity activity = DekafDiagnostics.Source.StartActivity("send orders", ActivityKind.Producer)!;
        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> completion = pool.Rent();
        completion.TrySetResult(new RecordMetadata
        {
            Topic = "orders",
            Partition = 3,
            Offset = 42,
            Timestamp = DateTimeOffset.UtcNow
        });

        RecordMetadata metadata = await InvokeAwaitWithActivity(completion, activity, "orders");

        await Assert.That(metadata.Offset).IsEqualTo(42L);
        await Assert.That(activity.GetTagItem(DekafDiagnostics.MessagingKafkaOffset) is not null).IsEqualTo(expectTags);
        await Assert.That(activity.GetTagItem(DekafDiagnostics.MessagingDestinationPartitionId) is not null).IsEqualTo(expectTags);
    }

    private static ActivityListener CreateListener(ActivitySamplingResult sampling)
    {
        // TUnit's span tracker samples every span parented under the test's activity, which
        // would override this listener's decision. Start the spans as roots instead.
        Activity.Current = null;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => sampling
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static KafkaProducer<int, string> CreateProducer()
    {
        return new KafkaProducer<int, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "producer-activity-test"
            },
            Serializers.Int32,
            Serializers.String);
    }

    private static Activity? StartPublishActivity(
        KafkaProducer<int, string> producer,
        int key,
        out Headers? headers)
    {
        return typeof(KafkaProducer<int, string>)
            .GetMethod("StartPublishActivity", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<StartPublishActivityDelegate>(producer)(
                new ProducerMessage<int, string> { Topic = "orders", Key = key, Value = "value" },
                out headers);
    }

    private static async ValueTask<RecordMetadata> InvokeAwaitWithActivity(
        PooledValueTaskSource<RecordMetadata> completion,
        Activity activity,
        string topic)
    {
        MethodInfo method = typeof(KafkaProducer<int, string>).GetMethod(
            "AwaitWithActivity",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (ValueTask<RecordMetadata>)method.Invoke(
            null,
            [completion, activity, topic, CancellationToken.None])!;
        return await result;
    }

    private delegate Activity? StartPublishActivityDelegate(ProducerMessage<int, string> message, out Headers? headers);
}
