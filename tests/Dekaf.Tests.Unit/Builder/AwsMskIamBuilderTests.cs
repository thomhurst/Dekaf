using System.Reflection;
using Dekaf.Producer;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Builder;

public sealed class AwsMskIamBuilderTests
{
    [Test]
    public async Task Producer_WithAwsMskIam_SetsMechanismAndConfig()
    {
        AwsMskIamConfig config = CreateConfig();
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithSaslScramSha256DelegationToken("token-id", "token-hmac");

        ProducerBuilder<string, string> result = builder.WithAwsMskIam(config);

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.AwsMskIam);
        await Assert.That(GetAwsMskIamConfig(builder)).IsSameReferenceAs(config);
        await Assert.That(GetSaslScramTokenAuth(builder)).IsFalse();
    }

    [Test]
    public async Task Consumer_WithAwsMskIam_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithSaslScramSha256DelegationToken("token-id", "token-hmac");

        ConsumerBuilder<string, string> result = builder.WithAwsMskIam(CreateConfig());

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.AwsMskIam);
        await Assert.That(GetSaslScramTokenAuth(builder)).IsFalse();
    }

    [Test]
    public async Task ShareConsumer_WithAwsMskIam_ReturnsSameBuilder()
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>()
            .WithSaslScram256DelegationToken("token-id", "token-hmac");

        ShareConsumerBuilder<string, string> result = builder.WithAwsMskIam(CreateConfig());

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.AwsMskIam);
        await Assert.That(GetSaslScramTokenAuth(builder)).IsFalse();
    }

    [Test]
    public async Task ShareConsumer_WithSaslScramSha256DelegationToken_SetsTokenAuth()
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();

        ShareConsumerBuilder<string, string> result = builder.WithSaslScramSha256DelegationToken("token-id", "token-hmac");

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.ScramSha256);
        await Assert.That(GetSaslUsername(builder)).IsEqualTo("token-id");
        await Assert.That(GetSaslPassword(builder)).IsEqualTo("token-hmac");
        await Assert.That(GetSaslScramTokenAuth(builder)).IsTrue();
    }

    [Test]
    public async Task ShareConsumer_WithSaslScramSha512DelegationToken_SetsTokenAuth()
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();

        ShareConsumerBuilder<string, string> result = builder.WithSaslScramSha512DelegationToken("token-id", "token-hmac");

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.ScramSha512);
        await Assert.That(GetSaslUsername(builder)).IsEqualTo("token-id");
        await Assert.That(GetSaslPassword(builder)).IsEqualTo("token-hmac");
        await Assert.That(GetSaslScramTokenAuth(builder)).IsTrue();
    }

    [Test]
    public async Task AdminClient_WithAwsMskIam_ReturnsSameBuilder()
    {
        Dekaf.Admin.AdminClientBuilder builder = Kafka.CreateAdminClient()
            .WithSaslScramSha256DelegationToken("token-id", "token-hmac");

        Dekaf.Admin.AdminClientBuilder result = builder.WithAwsMskIam(CreateConfig());

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.AwsMskIam);
        await Assert.That(GetSaslScramTokenAuth(builder)).IsFalse();
    }

    [Test]
    public async Task KafkaClient_WithAwsMskIam_ReturnsSameBuilder()
    {
        KafkaClientBuilder builder = Kafka.Connect()
            .WithSaslScramSha256DelegationToken("token-id", "token-hmac");

        KafkaClientBuilder result = builder.WithAwsMskIam(CreateConfig());

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.AwsMskIam);
        await Assert.That(GetSaslScramTokenAuth(builder)).IsFalse();
    }

    [Test]
    public async Task Producer_Build_WithAwsMskIam_PreservesConfig()
    {
        AwsMskIamConfig config = CreateConfig();

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAwsMskIam(config)
            .Build();

        ProducerOptions options = GetField<ProducerOptions>(producer, "_options");

        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.AwsMskIam);
        await Assert.That(options.AwsMskIamConfig).IsSameReferenceAs(config);
    }

    [Test]
    public async Task KafkaClient_CreatedBuilders_RejectAwsMskIamOverrides()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");

        await Assert.That(() => client.CreateProducer<string, string>().WithAwsMskIam())
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateConsumer<string, string>().WithAwsMskIam())
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateShareConsumer<string, string>().WithAwsMskIam())
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithAwsMskIam())
            .Throws<InvalidOperationException>();
    }

    private static AwsMskIamConfig CreateConfig()
    {
        return new()
        {
            Region = "us-east-1",
            CredentialsProvider = new StaticAwsCredentialsProvider(new AwsCredentials("access", "secret"))
        };
    }

    private static SaslMechanism GetSaslMechanism(object builder)
    {
        return GetField<SaslMechanism>(builder, "_saslMechanism");
    }

    private static AwsMskIamConfig? GetAwsMskIamConfig(object builder)
    {
        return GetField<AwsMskIamConfig?>(builder, "_awsMskIamConfig");
    }

    private static string? GetSaslUsername(object builder)
    {
        return GetField<string?>(builder, "_saslUsername");
    }

    private static string? GetSaslPassword(object builder)
    {
        return GetField<string?>(builder, "_saslPassword");
    }

    private static bool GetSaslScramTokenAuth(object builder)
    {
        return GetField<bool>(builder, "_saslScramTokenAuth");
    }

    private static T GetField<T>(object instance, string name)
    {
        FieldInfo field = instance.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{name} field not found");

        return (T)field.GetValue(instance)!;
    }
}
