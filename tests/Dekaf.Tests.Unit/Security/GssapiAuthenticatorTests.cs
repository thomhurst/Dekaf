using System.Reflection;
using System.Runtime.Versioning;
using Dekaf.Errors;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security;

public class GssapiAuthenticatorTests
{
    [Test]
    public async Task ModernRuntime_SelectsManagedGssapiAsset()
    {
        TargetFrameworkAttribute? framework = typeof(GssapiAuthenticator).Assembly.GetCustomAttribute<TargetFrameworkAttribute>();
        await Assert.That(framework!.FrameworkName).IsEqualTo($".NETCoreApp,Version=v{Environment.Version.Major}.0");
        await Assert.That(UsesNetStandardGssapiShim()).IsFalse();
    }

    [Test]
    public async Task MechanismName_ReturnsGssapi()
    {
        var config = new GssapiConfig();
        using var authenticator = new GssapiAuthenticator(config, "broker.example.com");

        await Assert.That(authenticator.MechanismName).IsEqualTo("GSSAPI");
    }

    [Test]
    public async Task IsComplete_InitiallyFalse()
    {
        var config = new GssapiConfig();
        using var authenticator = new GssapiAuthenticator(config, "broker.example.com");

        await Assert.That(authenticator.IsComplete).IsFalse();
    }

    [Test]
    public async Task Constructor_ThrowsOnNullConfig()
    {
        ArgumentNullException? exception = await Assert.That(() => new GssapiAuthenticator(null!, "broker.example.com"))
            .Throws<ArgumentNullException>();

        await Assert.That(exception!.ParamName).IsEqualTo("config");
    }

    [Test]
    public async Task Constructor_ThrowsOnNullTargetHost()
    {
        var config = new GssapiConfig();

        ArgumentNullException? exception = await Assert.That(() => new GssapiAuthenticator(config, null!))
            .Throws<ArgumentNullException>();

        await Assert.That(exception!.ParamName).IsEqualTo("targetHost");
    }

    [Test]
    public async Task GetInitialResponse_ThrowsWhenCalledTwice()
    {
        var config = new GssapiConfig();
        using var authenticator = new GssapiAuthenticator(config, "broker.example.com");

        if (UsesNetStandardGssapiShim())
        {
            await Assert.That(() => authenticator.GetInitialResponse())
                .Throws<PlatformNotSupportedException>();
            return;
        }

        // First call may succeed or fail depending on Kerberos availability,
        // but we need to handle both cases
        try
        {
            authenticator.GetInitialResponse();
        }
        catch (AuthenticationException)
        {
            // Expected on systems without Kerberos configured
            // In this case, the state has still changed, so second call should throw InvalidOperationException
        }

        // Second call should always throw InvalidOperationException
        InvalidOperationException? exception = await Assert.That(() => authenticator.GetInitialResponse())
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("GetInitialResponse can only be called once");
    }

    [Test]
    public async Task EvaluateChallenge_ThrowsWhenCalledBeforeGetInitialResponse()
    {
        var config = new GssapiConfig();
        using var authenticator = new GssapiAuthenticator(config, "broker.example.com");

        if (UsesNetStandardGssapiShim())
        {
            await Assert.That(() => authenticator.EvaluateChallenge([]))
                .Throws<PlatformNotSupportedException>();
            return;
        }

        InvalidOperationException? exception = await Assert.That(() => authenticator.EvaluateChallenge([]))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("GetInitialResponse must be called before EvaluateChallenge");
    }

    [Test]
    public Task Dispose_CanBeCalledMultipleTimes()
    {
        var config = new GssapiConfig();
        var authenticator = new GssapiAuthenticator(config, "broker.example.com");

        // Dispose should not throw when called multiple times
        authenticator.Dispose();
        authenticator.Dispose();
        authenticator.Dispose();

        // Test passes if no exception thrown
        return Task.CompletedTask;
    }

    [Test]
    public Task Dispose_CanBeCalledAfterGetInitialResponse()
    {
        var config = new GssapiConfig();
        var authenticator = new GssapiAuthenticator(config, "broker.example.com");

        try
        {
            authenticator.GetInitialResponse();
        }
        catch (AuthenticationException)
        {
            // Expected on systems without Kerberos configured
        }
        catch (PlatformNotSupportedException) when (UsesNetStandardGssapiShim())
        {
            // Expected for the netstandard2.0 asset.
        }

        // Dispose should not throw even after authentication attempt
        authenticator.Dispose();

        // Test passes if no exception thrown
        return Task.CompletedTask;
    }

    private static bool UsesNetStandardGssapiShim()
    {
        return typeof(GssapiAuthenticator).GetField("_auth", BindingFlags.NonPublic | BindingFlags.Instance) is null;
    }
}

public class GssapiConfigTests
{
    [Test]
    public async Task ServiceName_DefaultsToKafka()
    {
        var config = new GssapiConfig();

        await Assert.That(config.ServiceName).IsEqualTo("kafka");
    }

    [Test]
    public async Task ServiceName_CanBeCustomized()
    {
        var config = new GssapiConfig { ServiceName = "custom-service" };

        await Assert.That(config.ServiceName).IsEqualTo("custom-service");
    }

    [Test]
    public async Task Principal_DefaultsToNull()
    {
        var config = new GssapiConfig();

        await Assert.That(config.Principal).IsNull();
    }

    [Test]
    public async Task Principal_CanBeSet()
    {
        var config = new GssapiConfig { Principal = "user@REALM.COM" };

        await Assert.That(config.Principal).IsEqualTo("user@REALM.COM");
    }

    [Test]
    public async Task KeytabPath_DefaultsToNull()
    {
        var config = new GssapiConfig();

        await Assert.That(config.KeytabPath).IsNull();
    }

    [Test]
    public async Task KeytabPath_CanBeSet()
    {
        var config = new GssapiConfig { KeytabPath = "/etc/security/keytabs/kafka.keytab" };

        await Assert.That(config.KeytabPath).IsEqualTo("/etc/security/keytabs/kafka.keytab");
    }

    [Test]
    public async Task Realm_DefaultsToNull()
    {
        var config = new GssapiConfig();

        await Assert.That(config.Realm).IsNull();
    }

    [Test]
    public async Task Realm_CanBeSet()
    {
        var config = new GssapiConfig { Realm = "EXAMPLE.COM" };

        await Assert.That(config.Realm).IsEqualTo("EXAMPLE.COM");
    }

    [Test]
    public async Task BuildSpn_IncludesRealmWhenConfigured()
    {
        var config = new GssapiConfig { Realm = "EXAMPLE.COM" };

        await Assert.That(config.BuildSpn("broker.example.com")).IsEqualTo("kafka/broker.example.com@EXAMPLE.COM");
    }

    [Test]
    public async Task CreateClientOptions_DefaultsToKafkaAuthOnly()
    {
        var config = new GssapiConfig();

        System.Net.Security.NegotiateAuthenticationClientOptions options = config.CreateClientOptions("broker.example.com");

        await Assert.That(options.Package).IsEqualTo("Kerberos");
        await Assert.That(options.TargetName).IsEqualTo("kafka/broker.example.com");
        await Assert.That(options.RequiredProtectionLevel).IsEqualTo(System.Net.Security.ProtectionLevel.Sign);
        await Assert.That(options.Credential).IsNotNull();
    }

    [Test]
    public async Task CreateClientOptions_WithPrincipal_SetsExplicitCredential()
    {
        var config = new GssapiConfig { Principal = "user@REALM.COM" };

        System.Net.Security.NegotiateAuthenticationClientOptions options = config.CreateClientOptions("broker.example.com");

        await Assert.That(options.Credential.UserName).IsEqualTo("user@REALM.COM");
        await Assert.That(options.Credential.Password).IsEqualTo(string.Empty);
        await Assert.That(options.Credential.Domain).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task CreateClientOptions_WithPrincipalAndRealm_SetsCredentialDomain()
    {
        var config = new GssapiConfig
        {
            Principal = "user",
            Realm = "REALM.COM"
        };

        System.Net.Security.NegotiateAuthenticationClientOptions options = config.CreateClientOptions("broker.example.com");

        await Assert.That(options.Credential.UserName).IsEqualTo("user");
        await Assert.That(options.Credential.Domain).IsEqualTo("REALM.COM");
        await Assert.That(options.TargetName).IsEqualTo("kafka/broker.example.com@REALM.COM");
    }

    [Test]
    public async Task ValidateForBuild_GssapiWithoutConfig_Throws()
    {
        InvalidOperationException? exception = await Assert.That(() => GssapiConfig.ValidateForBuild(SaslMechanism.Gssapi, null))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("GSSAPI configuration must be provided");
    }

    [Test]
    public async Task Validate_KeytabPath_FailsFastWhenCannotBeHonored()
    {
        string keytabPath = Path.Combine(Path.GetTempPath(), $"dekaf-missing-{Guid.NewGuid():N}.keytab");
        var config = new GssapiConfig { KeytabPath = keytabPath };

        if (OperatingSystem.IsWindows())
        {
            NotSupportedException? exception = await Assert.That(() => config.Validate()).Throws<NotSupportedException>();

            await Assert.That(exception!.Message).Contains("KeytabPath is not supported on Windows");
            return;
        }

        FileNotFoundException? missing = await Assert.That(() => config.Validate()).Throws<FileNotFoundException>();

        await Assert.That(missing!.FileName).IsEqualTo(keytabPath);
    }

    [Test]
    public async Task ProducerBuild_WithUnsupportedKeytab_FailsFast()
    {
        string keytabPath = Path.Combine(Path.GetTempPath(), $"dekaf-missing-{Guid.NewGuid():N}.keytab");
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGssapi(new GssapiConfig { KeytabPath = keytabPath });

        if (OperatingSystem.IsWindows())
        {
            await Assert.That(() => builder.Build()).Throws<NotSupportedException>();
            return;
        }

        FileNotFoundException? exception = await Assert.That(() => builder.Build()).Throws<FileNotFoundException>();

        await Assert.That(exception!.FileName).IsEqualTo(keytabPath);
    }

    [Test]
    public async Task Validate_KeytabPath_ExistingFileAllowedOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string keytabPath = Path.Combine(Path.GetTempPath(), $"dekaf-{Guid.NewGuid():N}.keytab");
        try
        {
            await File.WriteAllBytesAsync(keytabPath, [0]);
            var config = new GssapiConfig { KeytabPath = keytabPath };

            await Assert.That(() => config.Validate()).ThrowsNothing();
        }
        finally
        {
            File.Delete(keytabPath);
        }
    }
}
