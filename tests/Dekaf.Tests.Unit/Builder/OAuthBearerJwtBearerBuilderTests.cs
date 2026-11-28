using System.Reflection;
using System.Security.Cryptography;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Builder;

public sealed class OAuthBearerJwtBearerBuilderTests
{
    [Test]
    public async Task Producer_WithOAuthBearerJwtBearer_ReturnsSameBuilder()
    {
        using var rsa = RSA.Create(2048);
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ProducerBuilder<string, string> result = builder.WithOAuthBearerJwtBearer(CreateOptions(rsa));

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task Producer_WithOAuthBearerJwtBearerAction_ReturnsSameBuilder()
    {
        using var rsa = RSA.Create(2048);
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ProducerBuilder<string, string> result = builder.WithOAuthBearerJwtBearer(options =>
        {
            options.TokenEndpoint = "https://auth.example.test/token";
            options.ClientId = "client";
            options.PrivateKey = rsa;
            options.Audience = "kafka";
            options.Scopes = ["kafka"];
        });

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task Consumer_WithOAuthBearerJwtBearer_ReturnsSameBuilder()
    {
        using var rsa = RSA.Create(2048);
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        ConsumerBuilder<string, string> result = builder.WithOAuthBearerJwtBearer(CreateOptions(rsa));

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ShareConsumer_WithOAuthBearerJwtBearer_ReturnsSameBuilder()
    {
        using var rsa = RSA.Create(2048);
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();

        ShareConsumerBuilder<string, string> result = builder.WithOAuthBearerJwtBearer(CreateOptions(rsa));

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClient_WithOAuthBearerJwtBearer_ReturnsSameBuilder()
    {
        using var rsa = RSA.Create(2048);
        Dekaf.Admin.AdminClientBuilder builder = Kafka.CreateAdminClient();

        Dekaf.Admin.AdminClientBuilder result = builder.WithOAuthBearerJwtBearer(CreateOptions(rsa));

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task KafkaClient_WithOAuthBearerJwtBearer_ReturnsSameBuilder()
    {
        using var rsa = RSA.Create(2048);
        KafkaClientBuilder builder = Kafka.Connect();

        KafkaClientBuilder result = builder.WithOAuthBearerJwtBearer(CreateOptions(rsa));

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithOAuthBearerClientAssertion_ConfiguresEveryClientBuilder()
    {
        using var rsa = RSA.Create(2048);
        OAuthBearerClientAssertionOptions options = CreateClientAssertionOptions(rsa);
        ProducerBuilder<string, string> producer = Kafka.CreateProducer<string, string>();
        ConsumerBuilder<string, string> consumer = Kafka.CreateConsumer<string, string>();
        ShareConsumerBuilder<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>();
        Dekaf.Admin.AdminClientBuilder admin = Kafka.CreateAdminClient();
        KafkaClientBuilder client = Kafka.Connect();

        await Assert.That(producer.WithOAuthBearerClientAssertion(options)).IsSameReferenceAs(producer);
        await Assert.That(consumer.WithOAuthBearerClientAssertion(options)).IsSameReferenceAs(consumer);
        await Assert.That(shareConsumer.WithOAuthBearerClientAssertion(options)).IsSameReferenceAs(shareConsumer);
        await Assert.That(admin.WithOAuthBearerClientAssertion(options)).IsSameReferenceAs(admin);
        await Assert.That(client.WithOAuthBearerClientAssertion(options)).IsSameReferenceAs(client);

        foreach (object builder in new object[] { producer, consumer, shareConsumer, admin, client })
        {
            await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.OAuthBearer);
            await Assert.That(GetOAuthConfig(builder)!.ClientAssertion).IsNotNull();
        }
    }

    [Test]
    public async Task Producer_WithOAuthBearerClientAssertionAction_ReturnsSameBuilder()
    {
        using var rsa = RSA.Create(2048);
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ProducerBuilder<string, string> result = builder.WithOAuthBearerClientAssertion(options =>
        {
            options.TokenEndpoint = "https://auth.example.test/token";
            options.ClientId = "client";
            options.PrivateKey = rsa;
            options.Audience = "https://auth.example.test/token";
        });

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithOAuthBearerClientAssertion_WhenValidationFails_DoesNotChangeExistingSaslMechanism()
    {
        var invalidOptions = new OAuthBearerClientAssertionOptions();

        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateProducer<string, string>().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerClientAssertion(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateConsumer<string, string>().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerClientAssertion(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateShareConsumer<string, string>().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerClientAssertion(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateAdminClient().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerClientAssertion(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.Connect().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerClientAssertion(invalidOptions));
    }

    [Test]
    [Arguments("grant_type")]
    [Arguments("client_id")]
    [Arguments("client_secret")]
    [Arguments("client_assertion_type")]
    [Arguments("client_assertion")]
    public async Task Producer_WithOAuthBearerClientAssertion_ReservedFormParameterThrows(string parameterName)
    {
        using var rsa = RSA.Create(2048);
        OAuthBearerClientAssertionOptions options = CreateClientAssertionOptions(rsa);
        options.AdditionalParameters = new Dictionary<string, string>
        {
            [parameterName] = "override"
        };

        await Assert.That(() => Kafka.CreateProducer<string, string>()
                .WithOAuthBearerClientAssertion(options))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("reserved");
    }

    [Test]
    public async Task Producer_WithOAuthBearerAzureImds_ReturnsSameBuilderAndConfiguresGrant()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ProducerBuilder<string, string> result = builder.WithOAuthBearerAzureImds(CreateAzureImdsOptions());

        await Assert.That(result).IsSameReferenceAs(builder);
        await Assert.That(GetSaslMechanism(builder)).IsEqualTo(SaslMechanism.OAuthBearer);
        await Assert.That(GetOAuthConfig(builder)!.GrantType).IsEqualTo(OAuthBearerGrantType.AzureImds);
    }

    [Test]
    public async Task Producer_WithOAuthBearerAzureImdsAction_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ProducerBuilder<string, string> result = builder.WithOAuthBearerAzureImds(options =>
        {
            options.Resource = "api://kafka";
            options.ClientId = "managed-identity-client";
        });

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task Consumer_WithOAuthBearerAzureImds_ReturnsSameBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        ConsumerBuilder<string, string> result = builder.WithOAuthBearerAzureImds(CreateAzureImdsOptions());

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ShareConsumer_WithOAuthBearerAzureImds_ReturnsSameBuilder()
    {
        ShareConsumerBuilder<string, string> builder = Kafka.CreateShareConsumer<string, string>();

        ShareConsumerBuilder<string, string> result = builder.WithOAuthBearerAzureImds(CreateAzureImdsOptions());

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClient_WithOAuthBearerAzureImds_ReturnsSameBuilder()
    {
        Dekaf.Admin.AdminClientBuilder builder = Kafka.CreateAdminClient();

        Dekaf.Admin.AdminClientBuilder result = builder.WithOAuthBearerAzureImds(CreateAzureImdsOptions());

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task KafkaClient_WithOAuthBearerAzureImds_ReturnsSameBuilder()
    {
        KafkaClientBuilder builder = Kafka.Connect();

        KafkaClientBuilder result = builder.WithOAuthBearerAzureImds(CreateAzureImdsOptions());

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task Producer_WithOAuthBearerAzureImds_MissingResource_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithOAuthBearerAzureImds(new OAuthBearerAzureImdsOptions { Resource = string.Empty }))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Producer_WithOAuthBearerJwtBearer_NullOptions_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithOAuthBearerJwtBearer((OAuthBearerJwtBearerOptions)null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Producer_WithOAuthBearerJwtBearer_NullConfigure_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithOAuthBearerJwtBearer((Action<OAuthBearerJwtBearerOptions>)null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Producer_WithOAuthBearerJwtBearer_MissingRequiredOptions_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithOAuthBearerJwtBearer(new OAuthBearerJwtBearerOptions()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithOAuthBearerJwtBearer_WhenValidationFails_DoesNotChangeExistingSaslMechanism()
    {
        var invalidOptions = new OAuthBearerJwtBearerOptions();

        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateProducer<string, string>().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerJwtBearer(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateConsumer<string, string>().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerJwtBearer(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateShareConsumer<string, string>().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerJwtBearer(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.CreateAdminClient().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerJwtBearer(invalidOptions));
        await AssertInvalidOAuthOptionsDoNotChangeSaslMechanism(
            Kafka.Connect().WithSaslPlain("user", "pass"),
            builder => builder.WithOAuthBearerJwtBearer(invalidOptions));
    }

    private static OAuthBearerJwtBearerOptions CreateOptions(AsymmetricAlgorithm privateKey)
    {
        return new()
        {
            TokenEndpoint = "https://auth.example.test/token",
            ClientId = "client",
            PrivateKey = privateKey,
            Audience = "kafka"
        };
    }

    private static OAuthBearerAzureImdsOptions CreateAzureImdsOptions()
    {
        return new()
        {
            Resource = "api://kafka",
            ClientId = "managed-identity-client"
        };
    }

    private static OAuthBearerClientAssertionOptions CreateClientAssertionOptions(
        AsymmetricAlgorithm privateKey)
    {
        return new()
        {
            TokenEndpoint = "https://auth.example.test/token",
            ClientId = "client",
            PrivateKey = privateKey,
            Audience = "https://auth.example.test/token"
        };
    }

    private static async Task AssertInvalidOAuthOptionsDoNotChangeSaslMechanism<TBuilder>(
        TBuilder builder,
        Action<TBuilder> configure)
    {
        await Assert.That(GetSaslMechanism(builder!)).IsEqualTo(SaslMechanism.Plain);
        await Assert.That(() => configure(builder)).Throws<InvalidOperationException>();
        await Assert.That(GetSaslMechanism(builder!)).IsEqualTo(SaslMechanism.Plain);
    }

    private static SaslMechanism GetSaslMechanism(object builder)
    {
        FieldInfo field = builder.GetType()
            .GetField("_saslMechanism", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_saslMechanism field not found");

        return (SaslMechanism)field.GetValue(builder)!;
    }

    private static OAuthBearerConfig? GetOAuthConfig(object builder)
    {
        FieldInfo field = builder.GetType()
            .GetField("_oauthConfig", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_oauthConfig field not found");

        return (OAuthBearerConfig?)field.GetValue(builder);
    }
}
