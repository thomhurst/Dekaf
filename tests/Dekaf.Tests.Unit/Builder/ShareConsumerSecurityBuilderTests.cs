using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.Builder;

public sealed class ShareConsumerSecurityBuilderTests
{
    [Test]
    public async Task WithTlsConfig_EnablesTlsAndPreservesConfig()
    {
        var config = new TlsConfig();

        ShareConsumerOptions options = CreateBuilder().WithTlsConfig(config).BuildOptions();

        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(options.TlsConfig).IsSameReferenceAs(config);
    }

    [Test]
    public async Task WithGssapiConfig_SelectsGssapiAndPreservesConfig()
    {
        var config = new GssapiConfig();

        ShareConsumerOptions options = CreateBuilder().WithGssapiConfig(config).BuildOptions();

        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.Gssapi);
        await Assert.That(options.GssapiConfig).IsSameReferenceAs(config);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WithSaslScram512DelegationToken_ReplacesPreviousSource(bool useProvider)
    {
        ShareConsumerBuilder<string, string> builder = useProvider
            ? CreateBuilder().WithSaslScram512(ProvideCredentials)
            : CreateBuilder().WithSaslPlain("old-user", "old-password");

        ShareConsumerOptions options = builder
            .WithSaslScram512DelegationToken("token-id", "token-hmac")
            .BuildOptions();

        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha512);
        await Assert.That((Delegate?)options.SaslCredentialProvider).IsNull();
        await Assert.That(options.SaslUsername).IsEqualTo("token-id");
        await Assert.That(options.SaslPassword).IsEqualTo("token-hmac");
        await Assert.That(options.SaslScramTokenAuth).IsTrue();
    }

    [Test]
    [Arguments(SaslMechanism.ScramSha256, true)]
    [Arguments(SaslMechanism.ScramSha256, false)]
    [Arguments(SaslMechanism.ScramSha512, true)]
    [Arguments(SaslMechanism.ScramSha512, false)]
    public async Task WithSaslScram_ProviderReplacesPreviousSource(SaslMechanism mechanism, bool useToken)
    {
        Func<CancellationToken, ValueTask<SaslCredentials>> provider = ProvideCredentials;

        ShareConsumerBuilder<string, string> builder = useToken
            ? CreateBuilder().WithSaslScram512DelegationToken("token-id", "token-hmac")
            : CreateBuilder().WithSaslPlain("old-user", "old-password");

        ShareConsumerOptions options = (mechanism == SaslMechanism.ScramSha256
            ? builder.WithSaslScram256(provider)
            : builder.WithSaslScram512(provider)).BuildOptions();

        await Assert.That(options.SaslMechanism).IsEqualTo(mechanism);
        await Assert.That((Delegate?)options.SaslCredentialProvider).IsSameReferenceAs(provider);
        await Assert.That(options.SaslUsername).IsNull();
        await Assert.That(options.SaslPassword).IsNull();
        await Assert.That(options.SaslScramTokenAuth).IsFalse();
    }

    [Test]
    [Arguments(SaslMechanism.ScramSha256, true)]
    [Arguments(SaslMechanism.ScramSha256, false)]
    [Arguments(SaslMechanism.ScramSha512, true)]
    [Arguments(SaslMechanism.ScramSha512, false)]
    public async Task WithSaslScram_StaticCredentialsReplacePreviousSource(SaslMechanism mechanism, bool useToken)
    {
        ShareConsumerBuilder<string, string> builder = useToken
            ? CreateBuilder().WithSaslScram512DelegationToken("token-id", "token-hmac")
            : CreateBuilder().WithSaslPlain(ProvideCredentials);

        ShareConsumerOptions options = (mechanism == SaslMechanism.ScramSha256
            ? builder.WithSaslScram256("user", "password")
            : builder.WithSaslScram512("user", "password")).BuildOptions();

        await Assert.That(options.SaslMechanism).IsEqualTo(mechanism);
        await Assert.That((Delegate?)options.SaslCredentialProvider).IsNull();
        await Assert.That(options.SaslUsername).IsEqualTo("user");
        await Assert.That(options.SaslPassword).IsEqualTo("password");
        await Assert.That(options.SaslScramTokenAuth).IsFalse();
    }

    private static ShareConsumerBuilder<string, string> CreateBuilder()
    {
        return Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group");
    }

    private static ValueTask<SaslCredentials> ProvideCredentials(CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(new SaslCredentials("provided-user", "provided-password"));
    }
}
