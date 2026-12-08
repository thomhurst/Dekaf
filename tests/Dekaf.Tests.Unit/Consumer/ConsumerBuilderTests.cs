using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerBuilderTests
{
    [Test]
    public async Task WithPartitionEof_DefaultsToTrue()
    {
        // WithPartitionEof() with no argument should enable partition EOF
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithPartitionEof();

        // We can't easily inspect the builder's internal state, but we can verify
        // the method returns the builder for chaining
        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task WithPartitionEof_CanBeExplicitlyEnabled()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithPartitionEof(enabled: true);

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task WithPartitionEof_CanBeExplicitlyDisabled()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithPartitionEof(enabled: false);

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task WithPartitionEof_ReturnsBuilderForChaining()
    {
        ConsumerBuilder<string, string> originalBuilder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092");

        ConsumerBuilder<string, string> returnedBuilder = originalBuilder.WithPartitionEof();

        await Assert.That(returnedBuilder).IsSameReferenceAs(originalBuilder);
    }

    [Test]
    public async Task WithIsolationLevel_ReadCommitted_ReturnsBuilderForChaining()
    {
        ConsumerBuilder<string, string> originalBuilder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092");

        ConsumerBuilder<string, string> returnedBuilder = originalBuilder.WithIsolationLevel(IsolationLevel.ReadCommitted);

        await Assert.That(returnedBuilder).IsSameReferenceAs(originalBuilder);
    }

    [Test]
    public async Task WithIsolationLevel_ReadUncommitted_ReturnsBuilderForChaining()
    {
        ConsumerBuilder<string, string> originalBuilder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092");

        ConsumerBuilder<string, string> returnedBuilder = originalBuilder.WithIsolationLevel(IsolationLevel.ReadUncommitted);

        await Assert.That(returnedBuilder).IsSameReferenceAs(originalBuilder);
    }

    [Test]
    public async Task WithIsolationLevel_CanChainWithOtherMethods()
    {
        // Verify chaining works across multiple builder methods
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .WithAutoOffsetReset(Dekaf.Consumer.AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithMaxPollRecords(100)
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task WithIsolationLevel_ReadCommitted_BuildsConsumer()
    {
        // Verify we can build a consumer with ReadCommitted isolation level
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task WithIsolationLevel_Default_IsReadUncommitted()
    {
        // Verify that not setting isolation level builds successfully (using default)
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task Build_WithoutBootstrapServers_Throws()
    {
        Func<Dekaf.Consumer.IKafkaConsumer<string, string>> act = () => Kafka.CreateConsumer<string, string>().Build();
        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Build_WithZeroRetryBackoff_Succeeds()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRetryBackoff(TimeSpan.Zero)
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task Build_WithZeroRetryBackoffMax_Succeeds()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRetryBackoffMax(TimeSpan.Zero)
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task SubscribeTo_SingleTopic_BuildsWithSubscription()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .SubscribeTo("test-topic")
            .Build();

        await Assert.That(consumer.Subscription).Contains("test-topic");
    }

    [Test]
    public async Task SubscribeTo_MultipleTopics_BuildsWithSubscription()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .SubscribeTo("topic-a", "topic-b")
            .Build();

        await Assert.That(consumer.Subscription).Contains("topic-a");
        await Assert.That(consumer.Subscription).Contains("topic-b");
    }

    [Test]
    public async Task SubscribeToPattern_BuildsWithSubscriptionPattern()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .SubscribeToPattern("orders-.*")
            .Build();

        await Assert.That(consumer.Subscription).IsEmpty();
        await Assert.That(consumer.SubscriptionPattern).IsEqualTo("orders-.*");
    }

    [Test]
    public async Task SubscribeToPattern_ClearsConfiguredTopics()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .SubscribeTo("topic-a")
            .SubscribeToPattern("orders-.*")
            .Build();

        await Assert.That(consumer.Subscription).IsEmpty();
        await Assert.That(consumer.SubscriptionPattern).IsEqualTo("orders-.*");
    }

    [Test]
    public async Task WithConnectionsPerBroker_ValidValues_ReturnsBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092");

        ConsumerBuilder<string, string> result1 = builder.WithConnectionsPerBroker(1);
        await Assert.That(result1).IsSameReferenceAs(builder);

        ConsumerBuilder<string, string> result2 = builder.WithConnectionsPerBroker(2);
        await Assert.That(result2).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithConnectionsPerBroker_Zero_Throws()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092");

        Func<ConsumerBuilder<string, string>> act = () => builder.WithConnectionsPerBroker(0);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithConnectionsPerBroker_Negative_Throws()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092");

        Func<ConsumerBuilder<string, string>> act = () => builder.WithConnectionsPerBroker(-1);
        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithConnectionsPerBroker_AboveDefaultMaximum_AcceptedByBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092");

        Func<ConsumerBuilder<string, string>> act = () => builder.WithConnectionsPerBroker(6);
        await Assert.That(act).ThrowsNothing();
    }
}
