using Dekaf.Producer;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Builder;

public sealed class ProducerBuilderEdgeCaseTests
{
    [Test]
    public async Task WithTopicMetadataPropagationTimeout_Negative_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithTopicMetadataPropagationTimeout(TimeSpan.FromMilliseconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    #region WithMaxBlock Validation

    [Test]
    public async Task WithMaxBlock_Zero_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMaxBlock(TimeSpan.Zero);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithMaxBlock_Negative_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMaxBlock(TimeSpan.FromSeconds(-1));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithMaxBlock_Positive_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithMaxBlock(TimeSpan.FromSeconds(30));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    #endregion

    #region WithMetadataMaxAge Validation

    [Test]
    public async Task WithMetadataMaxAge_Zero_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.Zero);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithMetadataMaxAge_Negative_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMinutes(-1));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithMetadataMaxAge_Positive_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithMetadataMaxAge(TimeSpan.FromMinutes(5));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    #endregion

    #region WithGssapi Validation

    [Test]
    public async Task WithGssapi_Null_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithGssapi(null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region WithOAuthBearer Validation

    [Test]
    public async Task WithOAuthBearer_NullConfig_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithOAuthBearer((OAuthBearerConfig)null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task WithOAuthBearer_NullTokenProvider_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithOAuthBearer((Func<CancellationToken, ValueTask<OAuthBearerToken>>)null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region AddInterceptor Validation

    [Test]
    public async Task AddInterceptor_Null_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.AddInterceptor(null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region Builder Reuse Does Not Mutate Previous Options

    [Test]
    public async Task Build_ThenWithBootstrapServers_DoesNotMutatePreviousOptions()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("broker1:9092,broker2:9092");

        await using IKafkaProducer<string, string> first = builder.Build();

        // Mutate the builder after building
        builder.WithBootstrapServers("broker3:9092");

        // The first producer's options should be unchanged
        ProducerOptions options = GetProducerOptions(first);
        await Assert.That(options.BootstrapServers.Count).IsEqualTo(2);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
    }

    [Test]
    public async Task WithBootstrapServers_ParamsOverload_ArrayMutationAfterBuild_DoesNotAffectClient()
    {
        string[] servers = new[] { "broker1:9092", "broker2:9092" };
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(servers);

        await using IKafkaProducer<string, string> producer = builder.Build();

        // Mutate the original array after Build()
        servers[0] = "evil:1234";

        ProducerOptions options = GetProducerOptions(producer);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
    }

    private static ProducerOptions GetProducerOptions<TKey, TValue>(IKafkaProducer<TKey, TValue> producer)
    {
        System.Reflection.FieldInfo field = producer.GetType().GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (ProducerOptions)field.GetValue(producer)!;
    }

    #endregion
}

public sealed class ConsumerBuilderEdgeCaseTests
{
    #region WithMetadataMaxAge Validation

    [Test]
    public async Task WithMetadataMaxAge_Zero_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.Zero);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithMetadataMaxAge_Negative_ThrowsArgumentOutOfRangeException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithMetadataMaxAge(TimeSpan.FromMinutes(-1));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    #endregion

    #region WithGssapi Validation

    [Test]
    public async Task WithGssapi_Null_ThrowsArgumentNullException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithGssapi(null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region WithOAuthBearer Validation

    [Test]
    public async Task WithOAuthBearer_NullConfig_ThrowsArgumentNullException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithOAuthBearer((OAuthBearerConfig)null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task WithOAuthBearer_NullTokenProvider_ThrowsArgumentNullException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithOAuthBearer((Func<CancellationToken, ValueTask<OAuthBearerToken>>)null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region WithGroupRemoteAssignor Validation

    [Test]
    public async Task WithGroupRemoteAssignor_Null_ThrowsArgumentNullException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.WithGroupRemoteAssignor(null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region AddInterceptor Validation

    [Test]
    public async Task AddInterceptor_Null_ThrowsArgumentNullException()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        Func<ConsumerBuilder<string, string>> act = () => builder.AddInterceptor(null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region Builder Reuse Does Not Mutate Previous Options

    [Test]
    public async Task Build_ThenWithBootstrapServers_DoesNotMutatePreviousOptions()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("broker1:9092,broker2:9092");

        await using Dekaf.Consumer.IKafkaConsumer<string, string> first = builder.Build();

        // Mutate the builder after building
        builder.WithBootstrapServers("broker3:9092");

        // The first consumer's options should be unchanged
        Dekaf.Consumer.ConsumerOptions options = GetConsumerOptions(first);
        await Assert.That(options.BootstrapServers.Count).IsEqualTo(2);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
    }

    [Test]
    public async Task WithBootstrapServers_ParamsOverload_ArrayMutationAfterBuild_DoesNotAffectClient()
    {
        string[] servers = new[] { "broker1:9092", "broker2:9092" };
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(servers);

        await using Dekaf.Consumer.IKafkaConsumer<string, string> consumer = builder.Build();

        // Mutate the original array after Build()
        servers[0] = "evil:1234";

        Dekaf.Consumer.ConsumerOptions options = GetConsumerOptions(consumer);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
    }

    private static Dekaf.Consumer.ConsumerOptions GetConsumerOptions<TKey, TValue>(Dekaf.Consumer.IKafkaConsumer<TKey, TValue> consumer)
    {
        System.Reflection.FieldInfo field = consumer.GetType().GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (Dekaf.Consumer.ConsumerOptions)field.GetValue(consumer)!;
    }

    #endregion
}
