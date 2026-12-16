using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Dekaf.Admin;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Tests.Unit.Security;

namespace Dekaf.Tests.Unit.Builder;

public class AdminClientBuilderTests
{
    #region Builder Reuse Does Not Mutate Previous Options

    [Test]
    public async Task Build_ThenWithBootstrapServers_DoesNotMutatePreviousOptions()
    {
        AdminClientBuilder builder = new AdminClientBuilder()
            .WithBootstrapServers("broker1:9092,broker2:9092");

        await using IAdminClient first = builder.Build();

        // Mutate the builder after building
        builder.WithBootstrapServers("broker3:9092");

        // The first client's options should be unchanged
        AdminClientOptions options = GetOptions(first);
        await Assert.That(options.BootstrapServers.Count).IsEqualTo(2);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
    }

    [Test]
    public async Task WithBootstrapServers_ParamsOverload_ArrayMutationAfterBuild_DoesNotAffectClient()
    {
        string[] servers = new[] { "broker1:9092", "broker2:9092" };
        AdminClientBuilder builder = new AdminClientBuilder()
            .WithBootstrapServers(servers);

        await using IAdminClient client = builder.Build();

        // Mutate the original array after Build()
        servers[0] = "mutated:1234";

        AdminClientOptions options = GetOptions(client);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
    }

    #endregion

    #region Build Validation

    [Test]
    public async Task Build_WithoutBootstrapServers_ThrowsInvalidOperationException()
    {
        var builder = new AdminClientBuilder();

        Func<IAdminClient> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Build_WithBootstrapServers_Succeeds()
    {
        await using IAdminClient client = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(client).IsNotNull();
    }

    [Test]
    public async Task Build_WithBootstrapControllers_Succeeds()
    {
        await using IAdminClient client = new AdminClientBuilder()
            .WithBootstrapControllers("controller1:9093,controller2:9093")
            .Build();

        AdminClientOptions options = GetOptions(client);

        await Assert.That(options.BootstrapServers).IsEmpty();
        await Assert.That(options.BootstrapControllers).IsEquivalentTo(["controller1:9093", "controller2:9093"]);
    }

    [Test]
    public async Task Build_WithBrokerAndControllerBootstrap_ThrowsInvalidOperationException()
    {
        AdminClientBuilder builder = new AdminClientBuilder()
            .WithBootstrapServers("broker:9092")
            .WithBootstrapControllers("controller:9093");

        await Assert.That(builder.Build).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithBootstrapControllers_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();

        AdminClientBuilder result = builder.WithBootstrapControllers("controller:9093");

        await Assert.That(result).IsSameReferenceAs(builder);
    }

    #endregion

    #region Chaining Tests

    [Test]
    public async Task WithBootstrapServers_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithBootstrapServers("localhost:9092");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithClientId_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithClientId("my-admin");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task UseTls_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.UseTls();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task UseMutualTls_WithFiles_PreservesPathsAndKeyPassword()
    {
        AdminClientBuilder builder = new AdminClientBuilder().WithBootstrapServers("localhost:9092");

        AdminClientBuilder result = builder.UseMutualTls("ca.pem", "client.pem", "client.key", "key-password");

        await Assert.That(result).IsSameReferenceAs(builder);
        await using IAdminClient client = builder.Build();
        AdminClientOptions options = GetOptions(client);
        await Assert.That(options.UseTls).IsTrue();
        TlsConfig config = await Assert.That(options.TlsConfig).IsNotNull();
        await Assert.That(config.CaCertificatePath).IsEqualTo("ca.pem");
        await Assert.That(config.ClientCertificatePath).IsEqualTo("client.pem");
        await Assert.That(config.ClientKeyPath).IsEqualTo("client.key");
        await Assert.That(config.ClientKeyPassword).IsEqualTo("key-password");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UseMutualTls_WithCertificates_PreservesClientAndOptionalCa(bool supplyCa)
    {
        using X509Certificate2 certificate = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Client");
        using X509Certificate2? ca = supplyCa ? TestCertificateHelper.CreateCaCertificate("CN=CA") : null;
        AdminClientBuilder builder = new AdminClientBuilder().WithBootstrapServers("localhost:9092");

        AdminClientBuilder result = supplyCa
            ? builder.UseMutualTls(certificate, ca)
            : builder.UseMutualTls(certificate);

        await Assert.That(result).IsSameReferenceAs(builder);
        await using IAdminClient client = builder.Build();
        AdminClientOptions options = GetOptions(client);
        await Assert.That(options.UseTls).IsTrue();
        TlsConfig config = await Assert.That(options.TlsConfig).IsNotNull();
        await Assert.That(config.ClientCertificate).IsSameReferenceAs(certificate);
        await Assert.That(config.CaCertificateObject).IsSameReferenceAs(ca);
    }

    [Test]
    public async Task UseMutualTls_WhenKafkaClientOwnsConnectionSettings_RejectsBothOverloads()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        AdminClientBuilder builder = client.CreateAdminClient();
        using X509Certificate2 certificate = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Client");

        await Assert.That(() => builder.UseMutualTls("ca.pem", "client.pem", "client.key"))
            .Throws<InvalidOperationException>();
        await Assert.That(() => builder.UseMutualTls(certificate))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithSaslPlain_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithSaslPlain("user", "pass");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSaslScramSha256_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithSaslScramSha256("user", "pass");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSaslScramSha512_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithSaslScramSha512("user", "pass");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AllMethods_CanBeChained()
    {
        await using IAdminClient client = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithClientId("admin")
            .UseTls()
            .WithSaslPlain("user", "pass")
            .Build();

        await Assert.That(client).IsNotNull();
    }

    #endregion

    #region GSSAPI / OAUTHBEARER Validation

    [Test]
    public async Task WithGssapi_NullConfig_ThrowsArgumentNullException()
    {
        var builder = new AdminClientBuilder();
        await Assert.That(() => builder.WithGssapi(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task WithOAuthBearer_NullConfig_ThrowsArgumentNullException()
    {
        var builder = new AdminClientBuilder();
        await Assert.That(() => builder.WithOAuthBearer((OAuthBearerConfig)null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task WithOAuthBearer_NullTokenProvider_ThrowsArgumentNullException()
    {
        var builder = new AdminClientBuilder();
        await Assert.That(() => builder.WithOAuthBearer((Func<CancellationToken, ValueTask<OAuthBearerToken>>)null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task WithGssapi_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithGssapi(new GssapiConfig());
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithOAuthBearer_Config_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithOAuthBearer(new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://example.test/token",
            ClientId = "client"
        });
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithOAuthBearer_TokenProvider_ReturnsSameBuilder()
    {
        var builder = new AdminClientBuilder();
        AdminClientBuilder result = builder.WithOAuthBearer(_ => new ValueTask<OAuthBearerToken>(new OAuthBearerToken
        {
            TokenValue = "t",
            Expiration = DateTimeOffset.UtcNow.AddHours(1),
            PrincipalName = "p"
        }));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    #endregion

    private static AdminClientOptions GetOptions(IAdminClient client)
    {
        FieldInfo field = typeof(AdminClient).GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (AdminClientOptions)field.GetValue(client)!;
    }
}
