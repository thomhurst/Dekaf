using Dekaf.Consumer;
using Dekaf.ShareConsumer;
using NSubstitute;

namespace Dekaf.Tests.Unit.Builder;

public class ConsumerBuilderValidationTests
{
    #region Build Validation

    [Test]
    public async Task Build_WithoutBootstrapServers_ThrowsInvalidOperationException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<IKafkaConsumer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Build_WithBootstrapServers_Succeeds()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task Build_WithUnsupportedKeyType_ThrowsInvalidOperationException()
    {
        ConsumerBuilder<DateTime, string> builder = Kafka.CreateConsumer<DateTime, string>()
            .WithBootstrapServers("localhost:9092");

        Func<IKafkaConsumer<DateTime, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("key deserializer")
            .And.HasMessageContaining("WithKeyDeserializer");
    }

    [Test]
    public async Task Build_WithUnsupportedValueType_ThrowsInvalidOperationException()
    {
        ConsumerBuilder<string, DateTime> builder = Kafka.CreateConsumer<string, DateTime>()
            .WithBootstrapServers("localhost:9092");

        Func<IKafkaConsumer<string, DateTime>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("value deserializer")
            .And.HasMessageContaining("WithValueDeserializer");
    }

    #endregion

    #region Chaining Tests

    [Test]
    public async Task WithBootstrapServers_String_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithBootstrapServers("localhost:9092");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithBootstrapServers_Array_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithBootstrapServers("host1:9092", "host2:9092");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithClientId_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithClientId("my-client");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithGroupId_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithGroupId("my-group");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithGroupInstanceId_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithGroupInstanceId("my-instance");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithClientRack_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithClientRack("rack-a");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithClientRack_SetsOptions()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithClientRack("rack-a")
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.ClientRack).IsEqualTo("rack-a");
    }

    [Test]
    public async Task SubscribeTo_Single_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.SubscribeTo("my-topic");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task SubscribeTo_Multiple_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.SubscribeTo("topic1", "topic2");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAutoCommitInterval_Milliseconds_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithAutoCommitInterval(TimeSpan.FromMilliseconds(1000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAutoCommitInterval_TimeSpan_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithAutoCommitInterval(TimeSpan.FromSeconds(1));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(0.5)]
    public async Task WithAutoCommitInterval_LessThanOneMillisecond_ThrowsArgumentOutOfRangeException(double milliseconds)
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        await Assert.That(() => builder.WithAutoCommitInterval(TimeSpan.FromMilliseconds(milliseconds)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithOffsetCommitMode_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithOffsetCommitMode(OffsetCommitMode.Manual);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAutoOffsetStore_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithAutoOffsetStore(false);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAutoOffsetStore_DisablesOption()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAutoOffsetStore(false)
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.EnableAutoOffsetStore).IsFalse();
    }

    [Test]
    public async Task WithAtLeastOnceProcessing_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        ConsumerBuilder<string, string> result = builder.WithAtLeastOnceProcessing();

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAtLeastOnceProcessing_ConfiguresCommitIntent()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .WithOffsetStoreTiming(OffsetStoreTiming.OnDelivery)
            .WithAtLeastOnceProcessing()
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        var commitConfiguration = (IConsumerCommitConfiguration)consumer;
        var offsetStoreConfiguration = (IConsumerOffsetStoreTimingConfiguration)consumer;

        await Assert.That(options.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Auto);
        await Assert.That(options.EnableAutoOffsetStore).IsTrue();
        await Assert.That(options.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.AfterProcessing);
        await Assert.That(commitConfiguration.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Auto);
        await Assert.That(commitConfiguration.EnableAutoOffsetStore).IsTrue();
        await Assert.That(commitConfiguration.HasConsumerGroup).IsTrue();
        await Assert.That(offsetStoreConfiguration.StoresOffsetsOnDelivery).IsFalse();
    }

    [Test]
    public async Task WithAtLeastOnceProcessing_MatchesDefaults()
    {
        await using IKafkaConsumer<string, string> defaultConsumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await using IKafkaConsumer<string, string> explicitConsumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAtLeastOnceProcessing()
            .Build();

        ConsumerOptions defaultOptions = GetConsumerOptions(defaultConsumer);
        ConsumerOptions explicitOptions = GetConsumerOptions(explicitConsumer);

        await Assert.That(defaultOptions.OffsetCommitMode).IsEqualTo(explicitOptions.OffsetCommitMode);
        await Assert.That(defaultOptions.EnableAutoOffsetStore).IsEqualTo(explicitOptions.EnableAutoOffsetStore);
        await Assert.That(defaultOptions.OffsetStoreTiming).IsEqualTo(explicitOptions.OffsetStoreTiming);
        await Assert.That(defaultOptions.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.AfterProcessing);
    }

    [Test]
    public async Task WithAtMostOnceProcessing_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        ConsumerBuilder<string, string> result = builder.WithAtMostOnceProcessing();

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAtMostOnceProcessing_ConfiguresOnDeliveryStaging()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .WithAtMostOnceProcessing()
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        var offsetStoreConfiguration = (IConsumerOffsetStoreTimingConfiguration)consumer;

        await Assert.That(options.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Auto);
        await Assert.That(options.EnableAutoOffsetStore).IsTrue();
        await Assert.That(options.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.OnDelivery);
        await Assert.That(offsetStoreConfiguration.StoresOffsetsOnDelivery).IsTrue();
    }

    [Test]
    public async Task WithOffsetStoreTiming_SetsOption()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithOffsetStoreTiming(OffsetStoreTiming.OnDelivery)
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.OnDelivery);
    }

    [Test]
    public async Task WithAutoOffsetReset_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithAutoOffsetReset(AutoOffsetReset.Earliest);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAutoOffsetResetByDuration_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithAutoOffsetResetByDuration(TimeSpan.FromHours(24));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAutoOffsetResetByDuration_SetsOptions()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAutoOffsetResetByDuration(TimeSpan.FromHours(24))
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.ByDuration);
        await Assert.That(options.AutoOffsetResetDuration).IsEqualTo(TimeSpan.FromHours(24));
    }

    [Test]
    public async Task WithAutoOffsetReset_ByDuration_ThrowsArgumentException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        await Assert.That(() => builder.WithAutoOffsetReset(AutoOffsetReset.ByDuration))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task WithAutoOffsetResetByDuration_NegativeDuration_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        await Assert.That(() => builder.WithAutoOffsetResetByDuration(TimeSpan.FromSeconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithAutoOffsetResetNewPartitions_SetsOptions()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("orders-group")
            .WithAutoOffsetResetNewPartitions(AutoOffsetReset.Earliest)
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.AutoOffsetResetNewPartitions).IsEqualTo(AutoOffsetReset.Earliest);
        await Assert.That(options.AutoOffsetResetNewPartitionsDuration).IsNull();
    }

    [Test]
    public async Task WithAutoOffsetResetNewPartitionsByDuration_SetsOptions()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("orders-group")
            .WithAutoOffsetResetNewPartitionsByDuration(TimeSpan.FromMinutes(5))
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.AutoOffsetResetNewPartitions).IsEqualTo(AutoOffsetReset.ByDuration);
        await Assert.That(options.AutoOffsetResetNewPartitionsDuration).IsEqualTo(TimeSpan.FromMinutes(5));
    }

    [Test]
    public async Task WithAutoOffsetResetNewPartitions_None_ThrowsArgumentException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        await Assert.That(() => builder.WithAutoOffsetResetNewPartitions(AutoOffsetReset.None))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task AutoOffsetResetNewPartitions_ManualAssignment_ThrowsInvalidOperationException()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("orders-group")
            .WithAutoOffsetResetNewPartitions(AutoOffsetReset.Earliest)
            .Build();

        await Assert.That(() => consumer.Assign(new TopicPartition("orders", 0)))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithMaxPollRecords_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithMaxPollRecords(100);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithMaxPollRecords_LessThan1_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        await Assert.That(() => builder.WithMaxPollRecords(0))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ShareConsumer_WithMaxPollRecords_ReturnsSameBuilder()
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();
        ShareConsumerBuilder<string, string> result = builder.WithMaxPollRecords(100);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ShareConsumer_WithMaxPollRecords_LessThan1_ThrowsArgumentOutOfRangeException()
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();
        await Assert.That(() => builder.WithMaxPollRecords(0))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(nameof(ShareConsumerOptions.FetchMinBytes), 0)]
    [Arguments(nameof(ShareConsumerOptions.FetchMinBytes), -1)]
    [Arguments(nameof(ShareConsumerOptions.FetchMaxBytes), 0)]
    [Arguments(nameof(ShareConsumerOptions.FetchMaxBytes), -1)]
    [Arguments(nameof(ShareConsumerOptions.MaxPartitionFetchBytes), 0)]
    [Arguments(nameof(ShareConsumerOptions.MaxPartitionFetchBytes), -1)]
    [Arguments(nameof(ShareConsumerOptions.FetchMaxWaitMs), -1)]
    [Arguments(nameof(ShareConsumerOptions.SessionTimeoutMs), 0)]
    [Arguments(nameof(ShareConsumerOptions.SessionTimeoutMs), -1)]
    [Arguments(nameof(ShareConsumerOptions.HeartbeatIntervalMs), 0)]
    [Arguments(nameof(ShareConsumerOptions.HeartbeatIntervalMs), -1)]
    [Arguments(nameof(ShareConsumerOptions.RequestTimeoutMs), 0)]
    [Arguments(nameof(ShareConsumerOptions.RequestTimeoutMs), -1)]
    public async Task ShareConsumer_SettingBelowMinimum_ThrowsArgumentOutOfRangeException(string setting, int value)
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();
        await Assert.That(() => SetShareConsumerSetting(builder, setting, value))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(nameof(ShareConsumerOptions.FetchMinBytes), 1)]
    [Arguments(nameof(ShareConsumerOptions.FetchMaxBytes), 1)]
    [Arguments(nameof(ShareConsumerOptions.MaxPartitionFetchBytes), 1)]
    [Arguments(nameof(ShareConsumerOptions.FetchMaxWaitMs), 0)]
    [Arguments(nameof(ShareConsumerOptions.SessionTimeoutMs), 1)]
    [Arguments(nameof(ShareConsumerOptions.HeartbeatIntervalMs), 1)]
    [Arguments(nameof(ShareConsumerOptions.RequestTimeoutMs), 1)]
    public async Task ShareConsumer_SettingAtMinimum_IsApplied(string setting, int value)
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group");

        ShareConsumerBuilder<string, string> result = SetShareConsumerSetting(builder, setting, value);

        ShareConsumerOptions options = builder.BuildOptions();
        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(typeof(ShareConsumerOptions).GetProperty(setting)!.GetValue(options)).IsEqualTo(value);
    }

    private static ShareConsumerBuilder<string, string> SetShareConsumerSetting(
        ShareConsumerBuilder<string, string> builder,
        string setting,
        int value)
    {
        return setting switch
        {
            nameof(ShareConsumerOptions.FetchMinBytes) => builder.WithFetchMinBytes(value),
            nameof(ShareConsumerOptions.FetchMaxBytes) => builder.WithFetchMaxBytes(value),
            nameof(ShareConsumerOptions.MaxPartitionFetchBytes) => builder.WithMaxPartitionFetchBytes(value),
            nameof(ShareConsumerOptions.FetchMaxWaitMs) => builder.WithFetchMaxWaitMs(value),
            nameof(ShareConsumerOptions.SessionTimeoutMs) => builder.WithSessionTimeoutMs(value),
            nameof(ShareConsumerOptions.HeartbeatIntervalMs) => builder.WithHeartbeatIntervalMs(value),
            nameof(ShareConsumerOptions.RequestTimeoutMs) => builder.WithRequestTimeoutMs(value),
            _ => throw new ArgumentException($"Unknown setting '{setting}'.", nameof(setting))
        };
    }

    [Test]
    public async Task WithFetchSessions_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithFetchSessions(false);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithFetchSessions_DisablesOption()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithFetchSessions(false)
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.EnableFetchSessions).IsFalse();
    }

    private static ConsumerOptions GetConsumerOptions<TKey, TValue>(IKafkaConsumer<TKey, TValue> consumer)
    {
        System.Reflection.FieldInfo field = consumer.GetType().GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (ConsumerOptions)field.GetValue(consumer)!;
    }

    [Test]
    public async Task WithSessionTimeout_Milliseconds_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithSessionTimeout(TimeSpan.FromMilliseconds(10000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSessionTimeout_TimeSpan_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithSessionTimeout(TimeSpan.FromSeconds(10));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSessionTimeout_OutsideMillisecondRange_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        await Assert.That(() => builder.WithSessionTimeout(TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithSessionTimeout(TimeSpan.FromMilliseconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithSessionTimeout(TimeSpan.FromTicks(1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithSessionTimeout(TimeSpan.FromMilliseconds((double)int.MaxValue + 1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task WithSessionTimeout_ValidBoundary_SetsOptions(int milliseconds)
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithSessionTimeout(TimeSpan.FromMilliseconds(milliseconds))
            .Build();

        await Assert.That(GetConsumerOptions(consumer).SessionTimeoutMs).IsEqualTo(milliseconds);
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task WithMaxPollIntervalAndRebalanceTimeout_ValidBoundary_SetOptions(int milliseconds)
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMaxPollInterval(TimeSpan.FromMilliseconds(milliseconds))
            .WithRebalanceTimeout(TimeSpan.FromMilliseconds(milliseconds))
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.MaxPollIntervalMs).IsEqualTo(milliseconds);
        await Assert.That(options.RebalanceTimeoutMs).IsEqualTo(milliseconds);
    }

    [Test]
    public async Task WithoutMaxPollIntervalOrRebalanceTimeout_KeepsTheDefaults()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.MaxPollIntervalMs).IsEqualTo(300_000);
        await Assert.That(options.RebalanceTimeoutMs).IsEqualTo(60_000);
    }

    [Test]
    public async Task WithMaxPollIntervalAndRebalanceTimeout_OutsideMillisecondRange_ThrowArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        TimeSpan[] outOfRange = [TimeSpan.Zero, TimeSpan.FromMilliseconds(-1), TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds((double)int.MaxValue + 1)];
        foreach (TimeSpan value in outOfRange)
        {
            await Assert.That(() => builder.WithMaxPollInterval(value)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => builder.WithRebalanceTimeout(value)).Throws<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task WithRequestTimeout_ValidBoundary_SetsOptions(int milliseconds)
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(milliseconds))
            .Build();

        await Assert.That(GetConsumerOptions(consumer).RequestTimeoutMs).IsEqualTo(milliseconds);
    }

    [Test]
    public async Task WithRequestTimeout_OutsideMillisecondRange_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        TimeSpan[] outOfRange = [TimeSpan.Zero, TimeSpan.FromMilliseconds(-1), TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds((double)int.MaxValue + 1)];
        foreach (TimeSpan value in outOfRange)
        {
            await Assert.That(() => builder.WithRequestTimeout(value)).Throws<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    [Arguments(0, 0)]
    [Arguments(65_536, 1_048_576)]
    public async Task WithSocketBufferBytes_ValidValues_SetOptions(int sendBytes, int receiveBytes)
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithSocketSendBufferBytes(sendBytes)
            .WithSocketReceiveBufferBytes(receiveBytes)
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(sendBytes);
        await Assert.That(options.SocketReceiveBufferBytes).IsEqualTo(receiveBytes);
    }

    [Test]
    public async Task WithSocketBufferBytes_Negative_ThrowArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        await Assert.That(() => builder.WithSocketSendBufferBytes(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithSocketReceiveBufferBytes(-1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithoutRequestTimeoutOrSocketBufferBytes_KeepsTheDefaults()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(30_000);
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(0);
        await Assert.That(options.SocketReceiveBufferBytes).IsEqualTo(0);
    }

    [Test]
    public async Task WithDefaultApiTimeout_SetsOptions()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithDefaultApiTimeout(TimeSpan.FromSeconds(12))
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.DefaultApiTimeoutMs).IsEqualTo(12000);
    }

    [Test]
    public async Task WithDefaultApiTimeout_OutsideMillisecondRange_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        await Assert.That(() => builder.WithDefaultApiTimeout(TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithDefaultApiTimeout(TimeSpan.FromMilliseconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithDefaultApiTimeout(TimeSpan.FromTicks(1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithDefaultApiTimeout(TimeSpan.FromMilliseconds((double)int.MaxValue + 1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithPartitionStopTimeout_SetsOptions()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithPartitionStopTimeout(TimeSpan.FromSeconds(12))
            .Build();

        ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.PartitionStopTimeout).IsEqualTo(TimeSpan.FromSeconds(12));
    }

    [Test]
    public async Task WithPartitionStopTimeout_OutsideMillisecondRange_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        await Assert.That(() => builder.WithPartitionStopTimeout(TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithPartitionStopTimeout(TimeSpan.FromMilliseconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithPartitionStopTimeout(TimeSpan.FromTicks(1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithPartitionStopTimeout(TimeSpan.FromMilliseconds((double)int.MaxValue + 1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddRebalanceListener_AccumulatesWithoutReplacingConfiguredListener()
    {
        IRebalanceListener configured = Substitute.For<IRebalanceListener>();
        IRebalanceListener first = Substitute.For<IRebalanceListener>();
        IRebalanceListener second = Substitute.For<IRebalanceListener>();
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRebalanceListener(configured);

        ConsumerBuilder<string, string> result = builder
            .AddRebalanceListener(first)
            .AddRebalanceListener(second);
        await using IKafkaConsumer<string, string> consumer = result.Build();
        ConsumerOptions options = GetConsumerOptions(consumer);

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(options.RebalanceListener).IsSameReferenceAs(configured);
        await Assert.That(options.AdditionalRebalanceListeners).Count().IsEqualTo(2);
        await Assert.That(options.AdditionalRebalanceListeners![0]).IsSameReferenceAs(first);
        await Assert.That(options.AdditionalRebalanceListeners[1]).IsSameReferenceAs(second);
    }

    [Test]
    public async Task AddRebalanceListener_Null_ThrowsArgumentNullException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        await Assert.That(() => builder.AddRebalanceListener(null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task UseTls_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.UseTls();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSaslPlain_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithSaslPlain("user", "pass");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithPartitionEof_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithPartitionEof();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithQueuedMinMessages_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithQueuedMinMessages(1000);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithQueuedMinMessages_LessThan1_Throws()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithQueuedMinMessages(0);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    #endregion

    #region Preset Methods

    [Test]
    public async Task ForHighThroughput_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.ForHighThroughput();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ForLowLatency_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.ForLowLatency();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ForHighThroughput_ThenBuild_Succeeds()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task ForHighThroughput_DisablesCheckCrcs()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .Build();

        ConsumerOptions options = ((KafkaConsumer<string, string>)consumer).Options;

        await Assert.That(options.CheckCrcs).IsFalse();
    }

    [Test]
    public async Task ForHighThroughput_StartsWithTwoFetchConnections()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .Build();

        ConsumerOptions options = ((KafkaConsumer<string, string>)consumer).Options;

        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(3);
        await Assert.That(options.EnableAdaptiveConnections).IsTrue();
        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(4);
    }

    [Test]
    public async Task ForHighThroughput_PreservesConnectionInvariantAfterLowerAdaptiveMaximum()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAdaptiveConnections(2)
            .ForHighThroughput()
            .Build();

        ConsumerOptions options = ((KafkaConsumer<string, string>)consumer).Options;

        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(3);
        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(3);
    }

    [Test]
    public async Task ForHighThroughput_ThenConnectionOverride_UsesOverride()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .WithConnectionsPerBroker(2)
            .Build();

        ConsumerOptions options = ((KafkaConsumer<string, string>)consumer).Options;

        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(2);
    }

    [Test]
    public async Task ForHighThroughput_AdaptiveFloorsMatchPresetFetchSizes()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .Build();

        AdaptiveFetchSizingOptions options = ((KafkaConsumer<string, string>)consumer).Options.AdaptiveFetchSizingOptions!;

        await Assert.That(options.MinPartitionFetchBytes).IsEqualTo(4 * 1024 * 1024);
        await Assert.That(options.MinFetchMaxBytes).IsEqualTo(100 * 1024 * 1024);
    }

    [Test]
    public async Task ForHighThroughput_SizesFetchBufferForFullAdaptivePipeline()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .Build();

        ConsumerOptions options = ((KafkaConsumer<string, string>)consumer).Options;

        await Assert.That(options.FetchBufferMemoryBytes).IsEqualTo(1000L * 1024 * 1024);
    }

    [Test]
    public async Task WithFetchBufferMemory_ConfiguresAggregateLimit()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithFetchBufferMemory(200L * 1024 * 1024)
            .Build();

        ConsumerOptions options = ((KafkaConsumer<string, string>)consumer).Options;

        await Assert.That(options.FetchBufferMemoryBytes).IsEqualTo(200L * 1024 * 1024);
    }

    [Test]
    public async Task Build_FetchBufferBelowFetchMaximum_Throws()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithFetchMaxBytes(64 * 1024 * 1024)
            .WithFetchBufferMemory(32 * 1024 * 1024);

        await Assert.That(() => builder.Build())
            .Throws<ArgumentOutOfRangeException>()
            .WithMessageContaining("Fetch buffer memory");
    }

    [Test]
    public async Task ForHighThroughput_FetchOverridesUpdateAdaptiveBounds()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .WithMaxPartitionFetchBytes(1024 * 1024)
            .WithFetchMaxBytes(8 * 1024 * 1024)
            .Build();

        AdaptiveFetchSizingOptions options = ((KafkaConsumer<string, string>)consumer).Options.AdaptiveFetchSizingOptions!;

        await Assert.That(options.MinPartitionFetchBytes).IsEqualTo(1024 * 1024);
        await Assert.That(options.InitialPartitionFetchBytes).IsEqualTo(1024 * 1024);
        await Assert.That(options.MaxPartitionFetchBytes).IsEqualTo(4 * 1024 * 1024);
        await Assert.That(options.MinFetchMaxBytes).IsEqualTo(8 * 1024 * 1024);
        await Assert.That(options.InitialFetchMaxBytes).IsEqualTo(8 * 1024 * 1024);
        await Assert.That(options.MaxFetchMaxBytes).IsEqualTo(16 * 1024 * 1024);
    }

    [Test]
    public async Task ForHighThroughput_TotalAdaptiveBoundsCoverOnePartition()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .WithFetchMaxBytes(8 * 1024 * 1024)
            .WithMaxPartitionFetchBytes(64 * 1024 * 1024)
            .Build();

        AdaptiveFetchSizingOptions options = ((KafkaConsumer<string, string>)consumer).Options.AdaptiveFetchSizingOptions!;

        await Assert.That(options.MinFetchMaxBytes).IsEqualTo(64 * 1024 * 1024);
        await Assert.That(options.InitialFetchMaxBytes).IsEqualTo(64 * 1024 * 1024);
        await Assert.That(options.MaxFetchMaxBytes).IsEqualTo(256 * 1024 * 1024);
    }

    [Test]
    [Arguments(1)]
    [Arguments(512 * 1024)]
    [Arguments(1024 * 1024)]
    [Arguments(16 * 1024 * 1024)]
    [Arguments(32 * 1024 * 1024)]
    [Arguments(int.MaxValue)]
    public async Task WithAdaptiveFetchSizing_NullOptions_AcceptsPartitionFetchSize(int maxPartitionFetchBytes)
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMaxPartitionFetchBytes(maxPartitionFetchBytes)
            .WithAdaptiveFetchSizing()
            .Build();

        ConsumerDiagnosticSnapshot snapshot = ((KafkaConsumer<string, string>)consumer).CaptureDiagnosticSnapshot();

        await Assert.That(snapshot.AdaptivePartitionFetchBytes).IsEqualTo(maxPartitionFetchBytes);
    }

    [Test]
    [Arguments(1)]
    [Arguments(512 * 1024)]
    [Arguments(1024 * 1024)]
    [Arguments(100 * 1024 * 1024)]
    [Arguments(200 * 1024 * 1024)]
    [Arguments(int.MaxValue)]
    public async Task WithAdaptiveFetchSizing_NullOptions_AcceptsTotalFetchSize(int fetchMaxBytes)
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithFetchMaxBytes(fetchMaxBytes)
            .WithFetchBufferMemory(int.MaxValue)
            .WithAdaptiveFetchSizing()
            .Build();

        ConsumerDiagnosticSnapshot snapshot = ((KafkaConsumer<string, string>)consumer).CaptureDiagnosticSnapshot();

        await Assert.That(snapshot.AdaptiveFetchMaxBytes).IsEqualTo(fetchMaxBytes);
    }

    [Test]
    public async Task WithAdaptiveFetchSizing_ExplicitOptionsOutOfRange_Throws()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAdaptiveFetchSizing(new AdaptiveFetchSizingOptions
            {
                InitialPartitionFetchBytes = 512 * 1024
            });

        await Assert.That(() => builder.Build())
            .Throws<ArgumentException>()
            .WithMessageContaining("MinPartitionFetchBytes");
    }

    [Test]
    public async Task ForHighThroughput_ThenWithCheckCrcs_OverridesPreset()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .WithCheckCrcs(true)
            .Build();

        ConsumerOptions options = ((KafkaConsumer<string, string>)consumer).Options;

        await Assert.That(options.CheckCrcs).IsTrue();
    }

    [Test]
    public async Task ForLowLatency_ThenBuild_Succeeds()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForLowLatency()
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    #endregion
}
