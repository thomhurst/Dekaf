using System.Net;
using System.Net.Sockets;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Retry;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Tests.Unit.SchemaRegistry;
using NSubstitute;

namespace Dekaf.Tests.Unit.Hosting;

public sealed partial class KafkaShareConsumerServiceTests
{
    [Test]
    [Arguments(DeserializationExceptionOrigin.Key)]
    [Arguments(DeserializationExceptionOrigin.Value)]
    public async Task UndeserializableRecord_MovedOnFirstFailure_AcceptedAfterWrite_NextRecordProcessed(
        DeserializationExceptionOrigin origin)
    {
        RecordDeserializationException failure = Undeserializable(1, new FormatException("malformed"), origin);
        var consumer = new TestConsumer(Record(0), Record(1), Record(2)) { Undeserializable = { [1] = failure } };
        var delivered = new TaskCompletionSource<RecordMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource routing = Signal();
        ProducerMessage<byte[]?, byte[]?>? sent = null;
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent = call.ArgAt<ProducerMessage<byte[]?, byte[]?>>(0);
                routing.SetResult();
                return new(delivered.Task);
            });
        IRetryPolicy retry = Substitute.For<IRetryPolicy>();
        retry.GetNextDelay(Arg.Any<int>(), Arg.Any<Exception>()).Returns(TimeSpan.Zero);
        var processed = new List<long>();
        await using var service = new TestService(consumer, (record, _) =>
        {
            processed.Add(record.Offset);
            return ValueTask.CompletedTask;
        }, retryPolicy: retry, deadLetterOptions: new DeadLetterOptions
        {
            // None of these apply: the same bytes fail again.
            MaxFailures = 5,
            RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromHours(1)] }
        })
        {
            Producer = producer
        };

        await service.StartAsync(default);
        await routing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.Acknowledgements.Select(x => x.Record.Offset)).IsEquivalentTo([0L]);
        delivered.SetResult(default);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(processed).IsEquivalentTo([0L, 2L]);
        await Assert.That(consumer.Acknowledgements.Select(x => (x.Record.Offset, x.Type))).IsEquivalentTo(
            [(0L, AcknowledgeType.Accept), (1L, AcknowledgeType.Accept), (2L, AcknowledgeType.Accept)]);
        await Assert.That(sent!.Topic).IsEqualTo("orders.DLQ");
        await Assert.That(sent.Key).IsSameReferenceAs(failure.KeyData);
        await Assert.That(sent.Value).IsSameReferenceAs(failure.ValueData);
        await Assert.That(HeaderValue(sent, "trace-id")).IsEqualTo("abc");
        await Assert.That(HeaderValue(sent, DeadLetterHeaders.SourceOffsetKey)).IsEqualTo("1");
        await Assert.That(HeaderValue(sent, DeadLetterHeaders.FailureCountKey)).IsEqualTo("1");
        await Assert.That(HeaderValue(sent, DeadLetterHeaders.ErrorTypeKey)).IsEqualTo(nameof(RecordDeserializationException));
        await Assert.That(service.Errors.Single()).IsSameReferenceAs(failure);
        await Assert.That(service.ErrorResults.Single()).IsNull();
    }

    [Test]
    public async Task UndeserializableRecord_WithoutDeadLetterQueue_StopsService()
    {
        RecordDeserializationException failure = Undeserializable(0, new FormatException("malformed"));
        var consumer = new TestConsumer(Record(0), Record(1)) { Undeserializable = { [0] = failure } };
        await using var service = new TestService(consumer);

        await Assert.That(async () => await RunAsync(service)).Throws<RecordDeserializationException>();

        // The consumer itself releases the record with the final commit.
        await Assert.That(consumer.Acknowledgements).IsEmpty();
        await Assert.That(consumer.PollAttempts).IsEqualTo(1);
        await Assert.That(service.Errors.Single()).IsSameReferenceAs(failure);
    }

    [Test]
    [Arguments(MessageFailureDisposition.Redeliver, AcknowledgeType.Release)]
    [Arguments(MessageFailureDisposition.Discard, AcknowledgeType.Reject)]
    public async Task UndeserializableRecord_DeadLetterWriteFails_AppliesDispositionAndContinues(
        MessageFailureDisposition disposition, AcknowledgeType expected)
    {
        RecordDeserializationException failure = Undeserializable(0, new FormatException("malformed"));
        var consumer = new TestConsumer(Record(0), Record(1)) { Undeserializable = { [0] = failure } };
        var routingError = new InvalidOperationException("broker failure");
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<RecordMetadata>(routingError));
        await using var service = new TestService(consumer, deadLetterOptions: new DeadLetterOptions())
        {
            Producer = producer,
            Disposition = disposition
        };

        await RunAsync(service);

        await Assert.That(consumer.Acknowledgements.Select(x => (x.Record.Offset, x.Type)))
            .IsEquivalentTo([(0L, expected), (1L, AcknowledgeType.Accept)]);
        await Assert.That(service.DeadLetterRoutingFailures).Count().IsEqualTo(1);
        await Assert.That(service.FailureContext!.Value.ProcessingException).IsSameReferenceAs(failure);
        await Assert.That(service.FailureContext.Value.RoutingException).IsSameReferenceAs(routingError);
        await Assert.That(service.FailureContext.Value.Stage).IsEqualTo(MessageFailureStage.DeadLetterRouting);
    }

    [Test]
    public async Task UndeserializableRecord_SlowDeadLetterWrite_RenewsAcquisition()
    {
        RecordDeserializationException failure = Undeserializable(0, new FormatException("malformed"));
        var consumer = new TestConsumer(Record(0)) { Undeserializable = { [0] = failure } };
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(_ => WriteAfterRenewalAsync());
        await using var service = new TestService(consumer, deadLetterOptions: new DeadLetterOptions(),
            options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) })
        {
            Producer = producer
        };

        await RunAsync(service);

        await Assert.That(consumer.Acknowledgements[0].Type).IsEqualTo(AcknowledgeType.Renew);
        await Assert.That(consumer.Acknowledgements[^1].Type).IsEqualTo(AcknowledgeType.Accept);

        async ValueTask<RecordMetadata> WriteAfterRenewalAsync()
        {
            await consumer.Renewed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return default;
        }
    }

    [Test]
    public async Task UndeserializableRecord_ExpiredAcquisition_IsAbandonedWithoutCopy()
    {
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            AcquisitionTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency * 2,
            AcquisitionLockTimeoutMs = 100,
            Undeserializable = { [0] = Undeserializable(0, new FormatException("malformed")) }
        };
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        await using var service = new TestService(consumer, deadLetterOptions: new DeadLetterOptions()) { Producer = producer };

        await RunAsync(service);

        await Assert.That(consumer.Abandoned).IsEquivalentTo([0L, 1L]);
        await Assert.That(consumer.Acknowledgements).IsEmpty();
        await producer.DidNotReceive().ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("unavailable", true)]
    [Arguments("refused", true)]
    [Arguments("timeout", true)]
    [Arguments("unauthorized", false)]
    [Arguments("token unavailable", true)]
    [Arguments("token rejected", false)]
    [Arguments("token html", false)]
    [Arguments("kms unavailable", true)]
    [Arguments("kms denied", false)]
    [Arguments("kms provider missing", false)]
    [Arguments("rule handler missing", false)]
    [Arguments("rule action missing", false)]
    public async Task DependencyFailure_IsNotDeadLettered_AndTransientOneRestartsPoll(string kind, bool transient)
    {
        // An unavailable schema registry would otherwise move every readable record.
        Exception cause = kind switch
        {
            "unavailable" => new SchemaRegistryException(503, "registry unavailable"),
            "refused" => new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException()),
            "timeout" => new TimeoutException("registry timed out"),
            "kms unavailable" => await SchemaRegistryKmsFailureTests.FailAwsUnwrapAsync(HttpStatusCode.ServiceUnavailable),
            "kms denied" => await SchemaRegistryKmsFailureTests.FailAwsUnwrapAsync(HttpStatusCode.Forbidden),
            "kms provider missing" => await SchemaRegistryKmsFailureTests.FailMissingProviderAsync(),
            "rule handler missing" => SchemaRegistryRuleFailureTests.FailMissingHandler(),
            "rule action missing" => SchemaRegistryRuleFailureTests.FailMissingAction(),
            "unauthorized" => new SchemaRegistryException(401, "unauthorized"),
            _ => await SchemaRegistryTokenFailureTests.GetFailureAsync(kind["token ".Length..])
        };
        RecordDeserializationException failure = Undeserializable(0, cause);
        var consumer = new TestConsumer(Record(0), Record(1)) { Undeserializable = { [0] = failure } };
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        await using var service = new TestService(consumer, deadLetterOptions: new DeadLetterOptions(),
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(1) })
        {
            Producer = producer
        };

        if (transient)
        {
            await RunAsync(service);
        }
        else
        {
            await Assert.That(async () => await RunAsync(service)).Throws<RecordDeserializationException>();
        }

        await Assert.That(consumer.PollAttempts).IsEqualTo(transient ? 2 : 1);
        await Assert.That(service.Errors.Single()).IsSameReferenceAs(failure);
        await producer.DidNotReceive().ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
    }

    public static IEnumerable<Func<(Exception Cause, bool CausedByRecord, bool Transient)>> Causes()
    {
        yield return () => (new FormatException(), true, false);
        // Google.Protobuf throws an IOException for a malformed payload.
        yield return () => (new IOException("truncated"), true, false);
        yield return () => (new AggregateException(new FormatException(), new InvalidDataException()), true, false);
        yield return () => (new SchemaRegistryException(40403, "schema not found"), true, false);
        yield return () => (new SchemaRegistryException(42201, "invalid schema"), true, false);
        yield return () => (new SchemaRegistryException(404, "wrong URL"), false, false);
        yield return () => (new SchemaRegistryException(422, "proxy"), false, false);
        yield return () => (new SchemaRegistryException(0, "no response"), false, false);
        yield return () => (new SchemaRegistryException(401, "unauthorized"), false, false);
        yield return () => (new SchemaRegistryException(403, "forbidden"), false, false);
        yield return () => (new SchemaRegistryException(40301, "forbidden"), false, false);
        yield return () => (new SchemaRegistryException(408, "request timeout"), false, true);
        yield return () => (new SchemaRegistryException(429, "too many requests"), false, true);
        yield return () => (new SchemaRegistryException(500, "internal error"), false, true);
        yield return () => (new SchemaRegistryException(503, "unavailable"), false, true);
        yield return () => (new SchemaRegistryException(50002, "operation timed out"), false, true);
        yield return () => (new FormatException("wrapper", new SchemaRegistryException(503, "unavailable")), false, true);
        yield return () => (new KafkaTimeoutException("dependency timed out"), false, true);
        yield return () => (new FormatException("wrapper", new TimeoutException()), false, true);
        yield return () => (new AggregateException(new TimeoutException(), new SocketException()), false, true);
        yield return () => (new AggregateException(new FormatException(), new TimeoutException()), false, false);
        yield return () => (new AggregateException(new TimeoutException(), new FormatException()), false, false);
        yield return () => (new HttpIOException(HttpRequestError.ResponseEnded), false, true);
        yield return () => (new HttpRequestException("refused", new SocketException()), false, true);
        yield return () => (new HttpRequestException(HttpRequestError.NameResolutionError), false, true);
        yield return () => (new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable), false, true);
        yield return () => (new HttpRequestException("denied", null, HttpStatusCode.Forbidden), false, false);
    }

    [Test]
    [MethodDataSource(nameof(Causes))]
    public async Task DeserializationFailure_ClassifiesCause(Exception cause, bool causedByRecord, bool transient)
    {
        RecordDeserializationException failure = Undeserializable(0, cause);

        await Assert.That(DeserializationFailure.IsCausedByRecord(failure)).IsEqualTo(causedByRecord);
        await Assert.That(DeserializationFailure.IsTransient(failure)).IsEqualTo(transient);
    }

    [Test]
    public async Task HttpClientTimeoutDuringPoll_RestartsPoll()
    {
        var consumer = new TestConsumer(Record(0))
        {
            PollFailure = new TaskCanceledException("HttpClient.Timeout elapsed", new TimeoutException())
        };
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(1) });

        await RunAsync(service);

        await Assert.That(consumer.PollAttempts).IsEqualTo(2);
    }

    [Test]
    public async Task UndeserializableRetryRecord_WithMaximumFailureCount_IsDeadLettered()
    {
        var retryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromHours(1)] };
        await Assert.That(retryTopics.TryGetRetryTopic("orders", 1, out string retryTopic, out _)).IsTrue();
        var failure = new RecordDeserializationException(DeserializationExceptionOrigin.Value, new TopicPartition(retryTopic, 0), 0, 0,
            TimestampType.CreateTime, null, "raw"u8.ToArray(),
            [new Header(RetryTopicHeaders.FailureCountKey, "2147483647"u8.ToArray())], new FormatException());
        var record = ShareConsumeResult<string, string>.CreateUndeserialized(failure, deliveryCount: 1, acquisitionTopic: null);
        failure.ShareRecord = record;
        var consumer = new TestConsumer(record) { Undeserializable = { [0] = failure } };
        ProducerMessage<byte[]?, byte[]?>? sent = null;
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent = call.ArgAt<ProducerMessage<byte[]?, byte[]?>>(0);
                return new ValueTask<RecordMetadata>(default(RecordMetadata));
            });
        await using var service = new TestService(consumer,
            deadLetterOptions: new DeadLetterOptions { RetryTopics = retryTopics })
        {
            Producer = producer
        };

        await RunAsync(service);

        await Assert.That(HeaderValue(sent!, DeadLetterHeaders.FailureCountKey)).IsEqualTo("2147483647");
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Accept);
    }

    private static string? HeaderValue(ProducerMessage<byte[]?, byte[]?> message, string key)
    {
        return message.Headers!.Single(header => header.Key == key).GetValueAsString();
    }

    private static RecordDeserializationException Undeserializable(
        long offset, Exception cause, DeserializationExceptionOrigin origin = DeserializationExceptionOrigin.Value)
    {
        var exception = new RecordDeserializationException(origin, new TopicPartition("orders", 0), offset, 0,
            TimestampType.CreateTime, Encoding.UTF8.GetBytes("raw-key"), Encoding.UTF8.GetBytes("raw-value"),
            [new Header("trace-id", "abc"u8.ToArray())], cause);
        exception.ShareRecord = ShareConsumeResult<string, string>.CreateUndeserialized(exception, deliveryCount: 1, acquisitionTopic: null);
        return exception;
    }
}
