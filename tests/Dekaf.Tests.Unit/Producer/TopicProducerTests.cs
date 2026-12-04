using Dekaf.Producer;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

public class TopicProducerTests
{
    [Test]
    public async Task ForTopic_ReturnsTopicProducer_WithCorrectTopic()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        mockProducer.ForTopic("my-topic").Returns(callInfo =>
            new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false));

        // Act
        ITopicProducer<string, string> topicProducer = mockProducer.ForTopic("my-topic");

        // Assert
        await Assert.That(topicProducer.Topic).IsEqualTo("my-topic");
    }

    [Test]
    public async Task Topic_ReturnsConfiguredTopic()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var topicProducer = new TopicProducer<string, string>(mockProducer, "test-topic", ownsProducer: false);

        // Assert
        await Assert.That(topicProducer.Topic).IsEqualTo("test-topic");
    }

    [Test]
    public async Task ProduceAsync_KeyValue_DelegatesToInnerProducer_WithTopic()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var expectedMetadata = new RecordMetadata
        {
            Topic = "my-topic",
            Partition = 0,
            Offset = 42,
            Timestamp = DateTimeOffset.UtcNow
        };
        mockProducer.ProduceAsync("my-topic", "key", "value", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(expectedMetadata));

        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);

        // Act
        RecordMetadata result = await topicProducer.ProduceAsync("key", "value", CancellationToken.None);

        // Assert
        await Assert.That(result.Topic).IsEqualTo("my-topic");
        await Assert.That(result.Offset).IsEqualTo(42);
        await mockProducer.Received(1).ProduceAsync("my-topic", "key", "value", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ProduceAsync_WithHeaders_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var expectedMetadata = new RecordMetadata
        {
            Topic = "my-topic",
            Partition = 0,
            Offset = 42,
            Timestamp = DateTimeOffset.UtcNow
        };
        mockProducer.ProduceAsync(Arg.Any<ProducerMessage<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(expectedMetadata));

        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        var headers = Headers.Create("header-key", "header-value");

        // Act
        RecordMetadata result = await topicProducer.ProduceAsync("key", "value", headers, CancellationToken.None);

        // Assert
        await Assert.That(result.Offset).IsEqualTo(42);
        await mockProducer.Received(1).ProduceAsync(
            Arg.Is<ProducerMessage<string, string>>(m =>
                m != null && m.Topic == "my-topic" &&
                m.Key == "key" &&
                m.Value == "value" &&
                m.Headers != null),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task PreservingComponentSend_ForwardsTombstoneHeadersAndCancellationToCustomProducer()
    {
        IKafkaProducer<string, string?> inner = Substitute.For<IKafkaProducer<string, string?>>();
        await using var bound = new TopicProducer<string, string?>(inner, "events", ownsProducer: false);
        var headers = Headers.Create("tracestate", "vendor=stored");
        using var cancellation = new CancellationTokenSource();

        await bound.ProduceAsync("order", null, preserveTraceHeaders: true, headers, partition: 2, cancellation.Token);

        await inner.Received(1).ProduceAsync(Arg.Is<ProducerMessage<string, string?>>(m =>
            m.Topic == "events" && m.Value == null && m.Key == "order" && m.Partition == 2
            && m.PreserveTraceHeaders && m.Headers == headers), cancellation.Token);
    }

    [Test]
    public async Task PreservingBatch_ForwardsIndividualHeadersToCustomTopicProducer()
    {
        ITopicProducer<string, string?> bound = Substitute.For<ITopicProducer<string, string?>>();
        TopicProducerMessage<string, string?>[] captured = [];
        bound.ProduceAllAsync(Arg.Any<IEnumerable<TopicProducerMessage<string, string?>>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<IEnumerable<TopicProducerMessage<string, string?>>>().ToArray();
                return Task.FromResult(Array.Empty<RecordMetadata>());
            });
        var headers = Headers.Create("traceparent", "stored");
        (string? Key, string? Value, Headers? Headers)[] messages = [("first", null, headers), ("second", "value", null)];

        await bound.ProduceAllAsync(messages, preserveTraceHeaders: true);

        await Assert.That(captured.Length).IsEqualTo(2);
        await Assert.That(captured[0].PreserveTraceHeaders && captured[1].PreserveTraceHeaders).IsTrue();
        await Assert.That(captured[0].Headers).IsSameReferenceAs(headers);
        await Assert.That(captured[0].Value).IsNull();
        await Assert.That(captured[1].Headers).IsNull();
        await Assert.That(captured[1].Key).IsEqualTo("second");
    }

    [Test]
    public async Task ProduceAsync_WithHeaders_UsesInnerFastPath_WhenAvailable()
    {
        var innerProducer = new FastPathProducerSpy<string, string>();
        var topicProducer = new TopicProducer<string, string>(innerProducer, "my-topic", ownsProducer: false);
        var headers = Headers.Create("header-key", "header-value");

        RecordMetadata result = await topicProducer.ProduceAsync("key", "value", headers, CancellationToken.None);

        await Assert.That(result.Offset).IsEqualTo(42);
        await Assert.That(innerProducer.FastPathCalls).IsEqualTo(1);
        await Assert.That(innerProducer.MessageCalls).IsEqualTo(0);
        await Assert.That(innerProducer.CapturedTopic).IsEqualTo("my-topic");
        await Assert.That(innerProducer.CapturedKey).IsEqualTo("key");
        await Assert.That(innerProducer.CapturedValue).IsEqualTo("value");
        await Assert.That(innerProducer.CapturedHeaders).IsSameReferenceAs(headers);
        await Assert.That(innerProducer.CapturedPartition).IsNull();
    }

    [Test]
    public async Task ProduceAsync_WithPartition_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var expectedMetadata = new RecordMetadata
        {
            Topic = "my-topic",
            Partition = 2,
            Offset = 42,
            Timestamp = DateTimeOffset.UtcNow
        };
        mockProducer.ProduceAsync(Arg.Any<ProducerMessage<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(expectedMetadata));

        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);

        // Act
        RecordMetadata result = await topicProducer.ProduceAsync(partition: 2, "key", "value");

        // Assert
        await Assert.That(result.Partition).IsEqualTo(2);
        await mockProducer.Received(1).ProduceAsync(
            Arg.Is<ProducerMessage<string, string>>(m =>
                m != null && m.Topic == "my-topic" &&
                m.Partition == 2),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ProduceAsync_WithPartition_UsesInnerFastPath_WhenAvailable()
    {
        var innerProducer = new FastPathProducerSpy<string, string>();
        var topicProducer = new TopicProducer<string, string>(innerProducer, "my-topic", ownsProducer: false);

        RecordMetadata result = await topicProducer.ProduceAsync(partition: 2, "key", "value");

        await Assert.That(result.Offset).IsEqualTo(42);
        await Assert.That(innerProducer.FastPathCalls).IsEqualTo(1);
        await Assert.That(innerProducer.MessageCalls).IsEqualTo(0);
        await Assert.That(innerProducer.CapturedTopic).IsEqualTo("my-topic");
        await Assert.That(innerProducer.CapturedKey).IsEqualTo("key");
        await Assert.That(innerProducer.CapturedValue).IsEqualTo("value");
        await Assert.That(innerProducer.CapturedHeaders).IsNull();
        await Assert.That(innerProducer.CapturedPartition).IsEqualTo(2);
    }

    [Test]
    public async Task ProduceAsync_WithTopicProducerMessage_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var expectedMetadata = new RecordMetadata
        {
            Topic = "my-topic",
            Partition = 1,
            Offset = 100,
            Timestamp = DateTimeOffset.UtcNow
        };
        mockProducer.ProduceAsync(Arg.Any<ProducerMessage<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(expectedMetadata));

        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow.AddHours(-1);
        var message = new TopicProducerMessage<string, string>
        {
            Key = "key",
            Value = "value",
            Partition = 1,
            Timestamp = timestamp
        };

        // Act
        RecordMetadata result = await topicProducer.ProduceAsync(message);

        // Assert
        await Assert.That(result.Offset).IsEqualTo(100);
        await mockProducer.Received(1).ProduceAsync(
            Arg.Is<ProducerMessage<string, string>>(m =>
                m != null && m.Topic == "my-topic" &&
                m.Partition == 1 &&
                m.Timestamp == timestamp),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ProduceAsync_WithTopicProducerMessage_UsesInnerFastPath_WhenAvailable()
    {
        var innerProducer = new FastPathProducerSpy<string, string>();
        var topicProducer = new TopicProducer<string, string>(innerProducer, "my-topic", ownsProducer: false);
        var headers = Headers.Create("header-key", "header-value");
        DateTimeOffset timestamp = DateTimeOffset.UtcNow.AddMinutes(-5);
        var message = new TopicProducerMessage<string, string>
        {
            Key = "key",
            Value = "value",
            Headers = headers,
            Partition = 1,
            Timestamp = timestamp
        };

        RecordMetadata result = await topicProducer.ProduceAsync(message);

        await Assert.That(result.Offset).IsEqualTo(42);
        await Assert.That(innerProducer.FastPathCalls).IsEqualTo(1);
        await Assert.That(innerProducer.MessageCalls).IsEqualTo(0);
        await Assert.That(innerProducer.CapturedTopic).IsEqualTo("my-topic");
        await Assert.That(innerProducer.CapturedKey).IsEqualTo("key");
        await Assert.That(innerProducer.CapturedValue).IsEqualTo("value");
        await Assert.That(innerProducer.CapturedHeaders).IsSameReferenceAs(headers);
        await Assert.That(innerProducer.CapturedPartition).IsEqualTo(1);
        await Assert.That(innerProducer.CapturedTimestamp).IsEqualTo(timestamp);
    }

    [Test]
    public async Task ProduceAsync_FireAndForget_KeyValue_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        mockProducer.FireAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>())
            .Returns(default(ValueTask));
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);

        // Act
        await topicProducer.FireAsync("key", "value");

        // Assert — delegates to the zero-allocation (topic, key, value) overload
        await mockProducer.Received(1).FireAsync("my-topic", "key", "value");
    }

    [Test]
    public async Task ProduceAsync_FireAndForget_WithHeaders_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        mockProducer.FireAsync(Arg.Any<ProducerMessage<string, string>>())
            .Returns(default(ValueTask));
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        var headers = Headers.Create("key", "value");

        // Act
        await topicProducer.FireAsync("key", "value", headers);

        // Assert
        await mockProducer.Received(1).FireAsync(
            Arg.Is<ProducerMessage<string, string>>(m =>
                m != null && m.Topic == "my-topic" &&
                m.Headers != null));
    }

    [Test]
    public async Task ProduceAsync_FireAndForget_WithCallback_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        mockProducer.FireAsync(Arg.Any<ProducerMessage<string, string>>(), Arg.Any<Action<RecordMetadata, Exception?>>())
            .Returns(default(ValueTask));
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        Action<RecordMetadata, Exception?> callback = (_, _) =>
        {
        };

        // Act
        await topicProducer.FireAsync("key", "value", callback);

        // Assert
        await mockProducer.Received(1).FireAsync(
            Arg.Is<ProducerMessage<string, string>>(m => m != null && m.Topic == "my-topic"),
            Arg.Any<Action<RecordMetadata, Exception?>>());
    }

    [Test]
    public async Task ProduceAllAsync_Tuples_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        RecordMetadata[] expectedResults = new[]
        {
            new RecordMetadata { Topic = "my-topic", Partition = 0, Offset = 0, Timestamp = DateTimeOffset.UtcNow },
            new RecordMetadata { Topic = "my-topic", Partition = 0, Offset = 1, Timestamp = DateTimeOffset.UtcNow }
        };
        mockProducer.ProduceAllAsync("my-topic", Arg.Any<IEnumerable<(string?, string)>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(expectedResults));

        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        var messages = new (string?, string)[] { ("key1", "value1"), ("key2", "value2") };

        // Act
        RecordMetadata[] results = await topicProducer.ProduceAllAsync(messages);

        // Assert
        await Assert.That(results).Count().IsEqualTo(2);
        await mockProducer.Received(1).ProduceAllAsync(
            "my-topic",
            Arg.Any<IEnumerable<(string?, string)>>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ProduceAllAsync_Messages_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        RecordMetadata[] expectedResults = new[]
        {
            new RecordMetadata { Topic = "my-topic", Partition = 0, Offset = 0, Timestamp = DateTimeOffset.UtcNow },
            new RecordMetadata { Topic = "my-topic", Partition = 0, Offset = 1, Timestamp = DateTimeOffset.UtcNow }
        };
        mockProducer.ProduceAllAsync(Arg.Any<IEnumerable<ProducerMessage<string, string>>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(expectedResults));

        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        TopicProducerMessage<string, string>[] messages = new[]
        {
            new TopicProducerMessage<string, string> { Key = "key1", Value = "value1" },
            new TopicProducerMessage<string, string> { Key = "key2", Value = "value2" }
        };

        // Act
        RecordMetadata[] results = await topicProducer.ProduceAllAsync(messages);

        // Assert
        await Assert.That(results).Count().IsEqualTo(2);
        await mockProducer.Received(1).ProduceAllAsync(
            Arg.Is<IEnumerable<ProducerMessage<string, string>>>(msgs =>
                msgs != null && msgs.All(m => m.Topic == "my-topic")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ProduceAllAsync_Messages_UsesBatchFastPathWhenAvailable()
    {
        var innerProducer = new FastPathProducerSpy<string, string>();
        var topicProducer = new TopicProducer<string, string>(innerProducer, "my-topic", ownsProducer: false);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        var headers = new Headers { { "header", [1, 2, 3] } };
        using var cts = new CancellationTokenSource();
        TopicProducerMessage<string, string>[] messages = new[]
        {
            new TopicProducerMessage<string, string> { Key = "key1", Value = "value1" },
            new TopicProducerMessage<string, string>
            {
                Key = "key2",
                Value = "value2",
                Headers = headers,
                Partition = 2,
                Timestamp = timestamp,
            },
        };

        RecordMetadata[] results = await topicProducer.ProduceAllAsync(messages, cts.Token);

        await Assert.That(results).Count().IsEqualTo(2);
        await Assert.That(results[0].Offset).IsEqualTo(0);
        await Assert.That(results[1].Offset).IsEqualTo(1);
        await Assert.That(innerProducer.CapturedBatchKeys[0]).IsEqualTo("key1");
        await Assert.That(innerProducer.CapturedBatchKeys[1]).IsEqualTo("key2");
        await Assert.That(innerProducer.BatchFastPathCalls).IsEqualTo(1);
        await Assert.That(innerProducer.FastPathCalls).IsEqualTo(2);
        await Assert.That(innerProducer.MessageCalls).IsEqualTo(0);
        await Assert.That(innerProducer.CapturedTopic).IsEqualTo("my-topic");
        await Assert.That(innerProducer.CapturedKey).IsEqualTo("key2");
        await Assert.That(innerProducer.CapturedValue).IsEqualTo("value2");
        await Assert.That(innerProducer.CapturedHeaders).IsSameReferenceAs(headers);
        await Assert.That(innerProducer.CapturedPartition).IsEqualTo(2);
        await Assert.That(innerProducer.CapturedTimestamp).IsEqualTo(timestamp);
        await Assert.That(innerProducer.CapturedCancellationToken).IsEqualTo(cts.Token);
    }

    [Test]
    public async Task FlushAsync_DelegatesToInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        mockProducer.FlushAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);

        // Act
        await topicProducer.FlushAsync();

        // Assert
        await mockProducer.Received(1).FlushAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Dispose_WhenOwnsProducer_DisposesInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        mockProducer.DisposeAsync().Returns(ValueTask.CompletedTask);
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: true);

        // Act
        await topicProducer.DisposeAsync();

        // Assert
        await mockProducer.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Dispose_WhenNotOwnsProducer_DoesNotDisposeInnerProducer()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);

        // Act
        await topicProducer.DisposeAsync();

        // Assert
        await mockProducer.DidNotReceive().DisposeAsync();
    }

    [Test]
    public async Task Dispose_CalledMultipleTimes_OnlyDisposesOnce()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        mockProducer.DisposeAsync().Returns(ValueTask.CompletedTask);
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: true);

        // Act
        await topicProducer.DisposeAsync();
        await topicProducer.DisposeAsync();
        await topicProducer.DisposeAsync();

        // Assert
        await mockProducer.Received(1).DisposeAsync();
    }

    [Test]
    public async Task FireAsync_AfterDispose_ThrowsObjectDisposedException_Awaited()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        await topicProducer.DisposeAsync();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await topicProducer.FireAsync("key", "value"));
    }

    [Test]
    public async Task FireAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        await topicProducer.DisposeAsync();

        // Act & Assert - FireAsync throws synchronously before returning ValueTask
        await Assert.That(() =>
        {
            topicProducer.FireAsync("key", "value");
        }).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task FlushAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();
        var topicProducer = new TopicProducer<string, string>(mockProducer, "my-topic", ownsProducer: false);
        await topicProducer.DisposeAsync();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await topicProducer.FlushAsync());
    }

    [Test]
    public async Task Constructor_NullProducer_ThrowsArgumentNullException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
        {
            _ = new TopicProducer<string, string>(null!, "topic", ownsProducer: false);
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task Constructor_NullTopic_ThrowsArgumentNullException()
    {
        // Arrange
        IKafkaProducer<string, string> mockProducer = Substitute.For<IKafkaProducer<string, string>>();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
        {
            _ = new TopicProducer<string, string>(mockProducer, null!, ownsProducer: false);
            return Task.CompletedTask;
        });
    }
}

public class TopicProducerMessageTests
{
    [Test]
    public async Task Create_KeyValue_SetsProperties()
    {
        // Act
        var message = TopicProducerMessage<string, string>.Create("key", "value");

        // Assert
        await Assert.That(message.Key).IsEqualTo("key");
        await Assert.That(message.Value).IsEqualTo("value");
        await Assert.That(message.Headers).IsNull();
        await Assert.That(message.Partition).IsNull();
        await Assert.That(message.Timestamp).IsNull();
    }

    [Test]
    public async Task Create_WithHeaders_SetsProperties()
    {
        // Arrange
        var headers = Headers.Create("h1", "v1");

        // Act
        var message = TopicProducerMessage<string, string>.Create("key", "value", headers);

        // Assert
        await Assert.That(message.Key).IsEqualTo("key");
        await Assert.That(message.Value).IsEqualTo("value");
        await Assert.That(message.Headers).IsNotNull();
    }

    [Test]
    public async Task Create_WithPartition_SetsProperties()
    {
        // Act
        var message = TopicProducerMessage<string, string>.Create(partition: 5, "key", "value");

        // Assert
        await Assert.That(message.Key).IsEqualTo("key");
        await Assert.That(message.Value).IsEqualTo("value");
        await Assert.That(message.Partition).IsEqualTo(5);
    }

    [Test]
    public async Task InitSyntax_AllProperties_SetsCorrectly()
    {
        // Arrange
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        var headers = Headers.Create("h", "v");

        // Act
        var message = new TopicProducerMessage<string, string>
        {
            Key = "key",
            Value = "value",
            Headers = headers,
            Partition = 3,
            Timestamp = timestamp
        };

        // Assert
        await Assert.That(message.Key).IsEqualTo("key");
        await Assert.That(message.Value).IsEqualTo("value");
        await Assert.That(message.Headers).IsSameReferenceAs(headers);
        await Assert.That(message.Partition).IsEqualTo(3);
        await Assert.That(message.Timestamp).IsEqualTo(timestamp);
    }
}
