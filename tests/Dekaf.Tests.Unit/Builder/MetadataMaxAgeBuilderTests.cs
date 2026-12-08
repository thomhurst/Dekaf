using Dekaf.Admin;

namespace Dekaf.Tests.Unit.Builder;

public sealed class MetadataMaxAgeBuilderTests
{
    private const long MaximumTicks = (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;

    private static readonly Func<TimeSpan, object>[] s_setters =
    [
        static interval => Kafka.CreateProducer<string, string>().WithMetadataMaxAge(interval),
        static interval => Kafka.CreateConsumer<string, string>().WithMetadataMaxAge(interval),
        static interval => Kafka.CreateShareConsumer<string, string>().WithMetadataMaxAge(interval),
        static interval => new AdminClientBuilder().WithMetadataMaxAge(interval),
        static interval => new KafkaClientBuilder().WithMetadataMaxAge(interval)
    ];

    [Test]
    [Arguments(TimeSpan.TicksPerMillisecond)]
    [Arguments(MaximumTicks)]
    public async Task WithMetadataMaxAge_RangeLimit_IsAcceptedByBuildersAndTaskDelay(long ticks)
    {
        var interval = TimeSpan.FromTicks(ticks);

        foreach (Func<TimeSpan, object> setter in s_setters)
        {
            await Assert.That(() => setter(interval)).ThrowsNothing();
        }

        using var cts = new CancellationTokenSource();
        await Assert.That(() =>
        {
            _ = Task.Delay(interval, cts.Token);
        }).ThrowsNothing();
        await cts.CancelAsync();
    }

    [Test]
    [Arguments(long.MinValue)]
    [Arguments(-TimeSpan.TicksPerMillisecond)] // Timeout.InfiniteTimeSpan
    [Arguments(0L)]
    [Arguments(TimeSpan.TicksPerMillisecond - 1)]
    [Arguments(MaximumTicks + 1)]
    [Arguments(60 * TimeSpan.TicksPerDay)]
    [Arguments(long.MaxValue)]
    public async Task WithMetadataMaxAge_OutOfRange_ThrowsArgumentOutOfRangeException(long ticks)
    {
        foreach (Func<TimeSpan, object> setter in s_setters)
        {
            ArgumentOutOfRangeException? exception = await Assert.That(() => setter(TimeSpan.FromTicks(ticks)))
                .Throws<ArgumentOutOfRangeException>();
            await Assert.That(exception!.ParamName).IsEqualTo("interval");
        }
    }

    #region ProducerBuilder

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithMetadataMaxAge(TimeSpan.FromMinutes(5));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_Milliseconds_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(300000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_Zero_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.Zero);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_Negative_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromSeconds(-1));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_ZeroMilliseconds_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(0));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_NegativeMilliseconds_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(-1000));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_ThenBuild_Succeeds()
    {
        await using Dekaf.Producer.IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataMaxAge(TimeSpan.FromMinutes(5))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_Milliseconds_ThenBuild_Succeeds()
    {
        await using Dekaf.Producer.IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataMaxAge(TimeSpan.FromMilliseconds(60000))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ProducerBuilder_WithMetadataMaxAge_ChainsWithOtherMethods()
    {
        await using Dekaf.Producer.IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithClientId("test")
            .WithMetadataMaxAge(TimeSpan.FromMinutes(5))
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    #endregion

    #region ConsumerBuilder

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithMetadataMaxAge(TimeSpan.FromMinutes(5));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_Milliseconds_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();
        ConsumerBuilder<string, string> result = builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(300000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_Zero_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.Zero);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_Negative_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromSeconds(-1));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_ZeroMilliseconds_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(0));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_NegativeMilliseconds_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(-1000));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_ThenBuild_Succeeds()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataMaxAge(TimeSpan.FromMinutes(5))
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_Milliseconds_ThenBuild_Succeeds()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataMaxAge(TimeSpan.FromMilliseconds(60000))
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_WithMetadataMaxAge_ChainsWithOtherMethods()
    {
        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .WithMetadataMaxAge(TimeSpan.FromMinutes(5))
            .WithMaxPollRecords(100)
            .Build();

        await Assert.That(consumer).IsNotNull();
    }

    #endregion

    #region AdminClientBuilder

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithMetadataMaxAge(TimeSpan.FromMinutes(5));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_Milliseconds_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(300000));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_Zero_ThrowsArgumentOutOfRangeException()
    {
        var builder = new AdminClientBuilder();

        Func<AdminClientBuilder> act = () => builder.WithMetadataMaxAge(TimeSpan.Zero);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_Negative_ThrowsArgumentOutOfRangeException()
    {
        var builder = new AdminClientBuilder();

        Func<AdminClientBuilder> act = () => builder.WithMetadataMaxAge(TimeSpan.FromSeconds(-1));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_ZeroMilliseconds_ThrowsArgumentOutOfRangeException()
    {
        var builder = new AdminClientBuilder();

        Func<AdminClientBuilder> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(0));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_NegativeMilliseconds_ThrowsArgumentOutOfRangeException()
    {
        var builder = new AdminClientBuilder();

        Func<AdminClientBuilder> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(-1000));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_ThenBuild_Succeeds()
    {
        await using IAdminClient client = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataMaxAge(TimeSpan.FromMinutes(5))
            .Build();

        await Assert.That(client).IsNotNull();
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_Milliseconds_ThenBuild_Succeeds()
    {
        await using IAdminClient client = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithMetadataMaxAge(TimeSpan.FromMilliseconds(60000))
            .Build();

        await Assert.That(client).IsNotNull();
    }

    [Test]
    public async Task AdminClientBuilder_WithMetadataMaxAge_ChainsWithOtherMethods()
    {
        await using IAdminClient client = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithClientId("test")
            .WithMetadataMaxAge(TimeSpan.FromMinutes(5))
            .Build();

        await Assert.That(client).IsNotNull();
    }

    #endregion
}
