using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer.DeadLetter;

public class DeadLetterHeadersTests
{
    [Test]
    public async Task BuildHeaders_IncludesSourceTopic()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 2, 100);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 1, includeException: true);

        await Assert.That(headers.GetFirstAsString("dlq.source.topic")).IsEqualTo("orders");
    }

    [Test]
    public async Task BuildHeaders_IncludesSourcePartition()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 2, 100);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 1, includeException: true);

        await Assert.That(headers.GetFirstAsString("dlq.source.partition")).IsEqualTo("2");
    }

    [Test]
    public async Task BuildHeaders_IncludesSourceOffset()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 2, 100);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 1, includeException: true);

        await Assert.That(headers.GetFirstAsString("dlq.source.offset")).IsEqualTo("100");
    }

    [Test]
    public async Task BuildHeaders_IncludesFailureCount()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 0, 0);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 3, includeException: true);

        await Assert.That(headers.GetFirstAsString("dlq.failure.count")).IsEqualTo("3");
    }

    [Test]
    public async Task BuildHeaders_IncludesTimestamp()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 0, 0);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 1, includeException: true);

        string? timestamp = headers.GetFirstAsString("dlq.timestamp");
        await Assert.That(timestamp).IsNotNull();
        await Assert.That(DateTimeOffset.TryParse(timestamp, out _)).IsTrue();
    }

    [Test]
    public async Task BuildHeaders_WhenIncludeException_IncludesErrorMessage()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 0, 0);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("something went wrong"), 1, includeException: true);

        await Assert.That(headers.GetFirstAsString("dlq.error.message")).IsEqualTo("something went wrong");
    }

    [Test]
    public async Task BuildHeaders_WhenIncludeException_IncludesErrorType()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 0, 0);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 1, includeException: true);

        await Assert.That(headers.GetFirstAsString("dlq.error.type")).IsEqualTo("InvalidOperationException");
    }

    [Test]
    public async Task BuildHeaders_WhenExcludeException_OmitsErrorHeaders()
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 0, 0);
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 1, includeException: false);

        await Assert.That(headers.GetFirst("dlq.error.message")).IsNull();
        await Assert.That(headers.GetFirst("dlq.error.type")).IsNull();
    }

    [Test]
    public async Task BuildHeaders_PreservesOriginalHeaders()
    {
        Headers originalHeaders = new Headers()
            .Add("trace-id", "abc123")
            .Add("correlation-id", "xyz");
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 0, 0, originalHeaders.ToList());
        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 1, includeException: true);

        await Assert.That(headers.GetFirstAsString("trace-id")).IsEqualTo("abc123");
        await Assert.That(headers.GetFirstAsString("correlation-id")).IsEqualTo("xyz");
    }

    [Test]
    public async Task BuildHeaders_FromRetryTopic_UsesOriginalSourceMetadata()
    {
        Headers retryHeaders = new Headers()
            .Add(RetryTopicHeaders.SourceTopicKey, "orders")
            .Add(RetryTopicHeaders.SourcePartitionKey, "3")
            .Add(RetryTopicHeaders.SourceOffsetKey, "99");
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders-retry-5s", 0, 7, retryHeaders.ToList());

        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("bad"), 2, includeException: true);

        await Assert.That(headers.GetFirstAsString(DeadLetterHeaders.SourceTopicKey)).IsEqualTo("orders");
        await Assert.That(headers.GetFirstAsString(DeadLetterHeaders.SourcePartitionKey)).IsEqualTo("3");
        await Assert.That(headers.GetFirstAsString(DeadLetterHeaders.SourceOffsetKey)).IsEqualTo("99");
    }

    [Test]
    public async Task BuildHeaders_FromDeserializationException_PreservesFailedRecordContext()
    {
        var exception = new RecordDeserializationException(
            DeserializationExceptionOrigin.Value,
            new TopicPartition("orders", 3),
            99,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            TimestampType.CreateTime,
            keyData: null,
            valueData: new byte[] { 1, 2, 3 },
            headers: [new Header("trace-id", "abc123"u8.ToArray())],
            new InvalidDataException("bad value"));

        Headers headers = DeadLetterHeaders.Build(exception, 2, includeException: true);

        await Assert.That(headers.GetFirstAsString("trace-id")).IsEqualTo("abc123");
        await Assert.That(headers.GetFirstAsString(DeadLetterHeaders.SourceTopicKey)).IsEqualTo("orders");
        await Assert.That(headers.GetFirstAsString(DeadLetterHeaders.SourcePartitionKey)).IsEqualTo("3");
        await Assert.That(headers.GetFirstAsString(DeadLetterHeaders.SourceOffsetKey)).IsEqualTo("99");
        await Assert.That(headers.GetFirstAsString(DeadLetterHeaders.ErrorTypeKey))
            .IsEqualTo(nameof(RecordDeserializationException));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BuildHeaders_ReplayedRecord_ReplacesEarlierDeadLetterHeaders(bool includeException)
    {
        ConsumeResult<string, string> result = CreateTestConsumeResult("orders", 2, 100, CreateReplayedHeaders());

        Headers headers = DeadLetterHeaders.Build(result, new InvalidOperationException("new failure"), 3, includeException);

        await AssertEarlierDeadLetterHeadersReplaced(
            headers, includeException, "new failure", nameof(InvalidOperationException));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BuildHeaders_ReplayedRecordFailsDeserialization_ReplacesEarlierDeadLetterHeaders(bool includeException)
    {
        var exception = new RecordDeserializationException(
            DeserializationExceptionOrigin.Value,
            new TopicPartition("orders", 2),
            100,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            TimestampType.CreateTime,
            keyData: null,
            valueData: new byte[] { 1, 2, 3 },
            headers: CreateReplayedHeaders(),
            new InvalidDataException("bad value"));

        Headers headers = DeadLetterHeaders.Build(exception, 3, includeException);

        await AssertEarlierDeadLetterHeadersReplaced(
            headers, includeException, exception.Message, nameof(RecordDeserializationException));
    }

    private static IReadOnlyList<Header> CreateReplayedHeaders()
    {
        // Application headers surround the earlier set, repeat a key, and include a "dlq." key Dekaf does not own.
        return new Headers()
            .Add("tag", "a")
            .Add(DeadLetterHeaders.SourceTopicKey, "old-topic")
            .Add(DeadLetterHeaders.SourcePartitionKey, "9")
            .Add(DeadLetterHeaders.SourceOffsetKey, "1")
            .Add("dlq.custom", "kept")
            .Add(DeadLetterHeaders.FailureCountKey, "8")
            .Add(DeadLetterHeaders.TimestampKey, "2000-01-01T00:00:00.0000000+00:00")
            .Add(DeadLetterHeaders.ErrorMessageKey, "old failure")
            .Add(DeadLetterHeaders.ErrorTypeKey, "OldException")
            .Add("tag", "b")
            .ToList();
    }

    private static async Task AssertEarlierDeadLetterHeadersReplaced(
        Headers headers, bool includeException, string errorMessage, string errorType)
    {
        var actual = headers
            .Where(header => header.Key != DeadLetterHeaders.TimestampKey)
            .Select(header => $"{header.Key}={header.GetValueAsString()}")
            .ToList();
        List<string> expected =
        [
            "tag=a",
            "dlq.custom=kept",
            "tag=b",
            "dlq.source.topic=orders",
            "dlq.source.partition=2",
            "dlq.source.offset=100",
            "dlq.failure.count=3",
        ];

        if (includeException)
        {
            expected.Add($"dlq.error.message={errorMessage}");
            expected.Add($"dlq.error.type={errorType}");
        }

        await Assert.That(string.Join('\n', actual)).IsEqualTo(string.Join('\n', expected));

        Header timestamp = headers.Single(header => header.Key == DeadLetterHeaders.TimestampKey);
        await Assert.That(timestamp.GetValueAsString()).DoesNotStartWith("2000-");
    }

    private static ConsumeResult<string, string> CreateTestConsumeResult(
        string topic = "test", int partition = 0, long offset = 0,
        IReadOnlyList<Header>? headers = null)
    {
        return new ConsumeResult<string, string>(
            topic: topic,
            partition: partition,
            offset: offset,
            keyData: default,
            isKeyNull: true,
            valueData: default,
            isValueNull: true,
            headers: headers,
            timestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            timestampType: TimestampType.CreateTime,
            leaderEpoch: null,
            keyDeserializer: null,
            valueDeserializer: null);
    }
}
