using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Aliyun.Credentials.Exceptions;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Keys.Cryptography;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Kms.AliCloud;
using Dekaf.SchemaRegistry.Kms.Aws;
using Dekaf.SchemaRegistry.Kms.Azure;
using Dekaf.SchemaRegistry.Kms.Gcp;
using Dekaf.SchemaRegistry.Kms.Vault;
using Dekaf.Serialization;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Cloud.Kms.V1;
using Grpc.Core;
using Microsoft.Identity.Client;
using NSubstitute;
using Tea;
using AwsDecryptRequest = Amazon.KeyManagementService.Model.DecryptRequest;
using AwsDecryptResponse = Amazon.KeyManagementService.Model.DecryptResponse;
using GcpDecryptRequest = Google.Cloud.Kms.V1.DecryptRequest;
using GcpDecryptResponse = Google.Cloud.Kms.V1.DecryptResponse;

namespace Dekaf.Tests.Unit.SchemaRegistry;

/// <summary>What a hosted consumer does with a record whose key the KMS provider could not unwrap.</summary>
public sealed class SchemaRegistryKmsFailureTests
{
    private const string Sensitive = "sensitive";
    private const string GcpKeyId = "projects/p/locations/l/keyRings/r/cryptoKeys/k";
    private static readonly byte[] s_wrappedKey = "vault:v1:wrapped"u8.ToArray();

    public enum Outcome
    {
        MovesRecord,
        ReadsAgain,
        Stops
    }

    public static IEnumerable<Func<(Exception Failure, Outcome Expected)>> AwsFailures()
    {
        yield return () => (new InvalidCiphertextException(Sensitive), Outcome.MovesRecord);
        yield return () => (new IncorrectKeyException(Sensitive), Outcome.MovesRecord);
        yield return () => (Aws(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable"), Outcome.ReadsAgain);
        yield return () => (Aws(HttpStatusCode.InternalServerError, "KMSInternalException"), Outcome.ReadsAgain);
        yield return () => (Aws(HttpStatusCode.BadRequest, "ThrottlingException"), Outcome.ReadsAgain);
        yield return () => (Aws(HttpStatusCode.BadRequest, "AccessDeniedException"), Outcome.Stops);
        yield return () => (Aws(HttpStatusCode.BadRequest, "ExpiredTokenException"), Outcome.Stops);
        yield return () => (Aws(HttpStatusCode.BadRequest, "DisabledException"), Outcome.Stops);
        yield return () => (Aws(HttpStatusCode.BadRequest, "NotFoundException"), Outcome.Stops);
        yield return () => (new AmazonClientException(Sensitive), Outcome.Stops);
        yield return () => (new AmazonClientException(Sensitive, Aws(HttpStatusCode.ServiceUnavailable, "x")), Outcome.ReadsAgain);
        // No credential source is configured, and the probe of the instance metadata endpoint failed.
        yield return () => (new AmazonClientException(Sensitive, new AggregateException(
            new InvalidOperationException(Sensitive), new HttpRequestException(Sensitive))), Outcome.Stops);
        yield return () => (new AmazonServiceException(Sensitive, new HttpRequestException(Sensitive)), Outcome.ReadsAgain);
        yield return () => (new HttpRequestException(Sensitive, new SocketException()), Outcome.ReadsAgain);
        yield return () => (new HttpRequestException(
            HttpRequestError.SecureConnectionError, Sensitive, new System.Security.Authentication.AuthenticationException(Sensitive)), Outcome.Stops);
        yield return () => (new HttpRequestException(
            HttpRequestError.SecureConnectionError, Sensitive, new IOException(Sensitive)), Outcome.ReadsAgain);
        yield return () => (new TimeoutException(Sensitive), Outcome.ReadsAgain);
        yield return () => (new TaskCanceledException(Sensitive), Outcome.ReadsAgain);
    }

    [Test]
    [MethodDataSource(nameof(AwsFailures))]
    public async Task Aws_FailedUnwrap(Exception failure, Outcome expected)
    {
        await AssertOutcomeAsync(await FailAwsUnwrapAsync(failure), expected, hidesSdkError: true);
    }

    public static IEnumerable<Func<(Exception Failure, Outcome Expected)>> AzureFailures()
    {
        yield return () => (new RequestFailedException(400, Sensitive, "BadParameter", null), Outcome.MovesRecord);
        // A proxy answers instead of Key Vault.
        yield return () => (new RequestFailedException(400, Sensitive), Outcome.Stops);
        yield return () => (new CryptographicException(Sensitive), Outcome.MovesRecord);
        yield return () => (new RequestFailedException(0, Sensitive), Outcome.ReadsAgain);
        yield return () => (new RequestFailedException(408, Sensitive), Outcome.ReadsAgain);
        yield return () => (new RequestFailedException(429, Sensitive), Outcome.ReadsAgain);
        yield return () => (new RequestFailedException(503, Sensitive), Outcome.ReadsAgain);
        yield return () => (new RequestFailedException(401, Sensitive), Outcome.Stops);
        yield return () => (new RequestFailedException(403, Sensitive), Outcome.Stops);
        yield return () => (new RequestFailedException(404, Sensitive), Outcome.Stops);
        // The SDK reports several attempts without a response like this.
        yield return () => (new AggregateException(
            new RequestFailedException(0, Sensitive, null, new HttpRequestException(Sensitive)),
            new TaskCanceledException(Sensitive)), Outcome.ReadsAgain);
        yield return () => (new TaskCanceledException(Sensitive), Outcome.ReadsAgain);
        yield return () => (new AuthenticationFailedException(Sensitive), Outcome.Stops);
        yield return () => (new AuthenticationFailedException(
            Sensitive, new MsalServiceException("invalid_client", Sensitive, 401)), Outcome.Stops);
        yield return () => (new AuthenticationFailedException(
            Sensitive, new MsalServiceException("service_not_available", Sensitive, 503)), Outcome.ReadsAgain);
        // Only Key Vault can reject the wrapped key, not the login.
        yield return () => (new AuthenticationFailedException(
            Sensitive, new RequestFailedException(400, Sensitive, "BadParameter", null)), Outcome.Stops);
        yield return () => (new CredentialUnavailableException(Sensitive, new HttpRequestException(Sensitive)), Outcome.Stops);
    }

    [Test]
    [MethodDataSource(nameof(AzureFailures))]
    public async Task Azure_FailedUnwrap(Exception failure, Outcome expected)
    {
        CryptographyClient client = Substitute.For<CryptographyClient>();
        client.UnwrapKeyAsync(Arg.Any<KeyWrapAlgorithm>(), Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<UnwrapResult>(failure));
        IAzureKeyVaultCryptographyClientFactory factory = Substitute.For<IAzureKeyVaultCryptographyClientFactory>();
        factory.CreateClient(Arg.Any<Uri>()).Returns(client);

        SchemaRegistryKmsException exception = await FailUnwrapAsync(
            new AzureKeyVaultKmsProvider(factory), "https://orders.vault.azure.net/keys/orders-kek");

        await AssertOutcomeAsync(exception, expected, hidesSdkError: true);
    }

    public static IEnumerable<Func<(Exception Failure, Outcome Expected)>> GcpFailures()
    {
        yield return () => (Rpc(StatusCode.InvalidArgument), Outcome.MovesRecord);
        yield return () => (Rpc(StatusCode.Unavailable), Outcome.ReadsAgain);
        yield return () => (Rpc(StatusCode.DeadlineExceeded), Outcome.ReadsAgain);
        yield return () => (Rpc(StatusCode.ResourceExhausted), Outcome.ReadsAgain);
        yield return () => (Rpc(StatusCode.Internal), Outcome.ReadsAgain);
        yield return () => (Rpc(StatusCode.Unknown), Outcome.ReadsAgain);
        yield return () => (Rpc(StatusCode.PermissionDenied), Outcome.Stops);
        yield return () => (Rpc(StatusCode.Unauthenticated), Outcome.Stops);
        yield return () => (Rpc(StatusCode.NotFound), Outcome.Stops);
        yield return () => (Rpc(StatusCode.FailedPrecondition), Outcome.Stops);
        // The gRPC client reports a failed login as an internal error.
        yield return () => (Rpc(StatusCode.Internal, Token(HttpStatusCode.BadRequest)), Outcome.Stops);
        yield return () => (Rpc(StatusCode.Internal, Token(HttpStatusCode.ServiceUnavailable)), Outcome.ReadsAgain);
        yield return () => (Rpc(StatusCode.Internal, new HttpRequestException(Sensitive)), Outcome.ReadsAgain);
    }

    [Test]
    [MethodDataSource(nameof(GcpFailures))]
    public async Task Gcp_FailedUnwrap(Exception failure, Outcome expected)
    {
        await AssertOutcomeAsync(
            await FailGcpUnwrapAsync(Task.FromException<GcpDecryptResponse>(failure)), expected, hidesSdkError: true);
    }

    [Test]
    public async Task Gcp_RequestDamagedOnce_IsSentAgain()
    {
        // Cloud KMS reports a checksum mismatch with the same status as a wrapped key that it cannot decrypt.
        KeyManagementServiceClient client = Substitute.For<KeyManagementServiceClient>();
        client.DecryptAsync(Arg.Any<GcpDecryptRequest>(), Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException<GcpDecryptResponse>(Rpc(StatusCode.InvalidArgument)),
            _ => Task.FromResult(new GcpDecryptResponse
            {
                Plaintext = Google.Protobuf.ByteString.CopyFromUtf8("123456789"),
                // The standard check value of CRC-32C.
                PlaintextCrc32C = 0xE3069283
            }));
        var provider = new GcpKmsProvider(client);
        var key = new SchemaRegistryKmsKeyReference { KmsType = provider.Type, KmsKeyId = GcpKeyId };

        byte[] material = await provider.UnwrapKeyAsync(s_wrappedKey, key);

        await Assert.That(material).IsEquivalentTo("123456789"u8.ToArray());
        await client.Received(2).DecryptAsync(Arg.Any<GcpDecryptRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Gcp_CorruptedResponse_IsReadAgain()
    {
        var response = new GcpDecryptResponse
        {
            Plaintext = Google.Protobuf.ByteString.CopyFrom(1, 2, 3),
            PlaintextCrc32C = 0
        };

        await AssertOutcomeAsync(
            await FailGcpUnwrapAsync(Task.FromResult(response)), Outcome.ReadsAgain, hidesSdkError: true);
    }

    public static IEnumerable<Func<(Exception Failure, Outcome Expected)>> AliCloudFailures()
    {
        yield return () => (AliCloud(400, "InvalidParameter"), Outcome.MovesRecord);
        yield return () => (AliCloud(400, "Throttling.User"), Outcome.ReadsAgain);
        yield return () => (AliCloud(429, "Rejected.Throttling"), Outcome.ReadsAgain);
        yield return () => (AliCloud(503, "ServiceUnavailableTemporary"), Outcome.ReadsAgain);
        yield return () => (AliCloud(400, "SignatureDoesNotMatch"), Outcome.Stops);
        yield return () => (AliCloud(400, null), Outcome.Stops);
        yield return () => (AliCloud(403, "Forbidden.NoPermission"), Outcome.Stops);
        yield return () => (AliCloud(404, "Forbidden.KeyNotFound"), Outcome.Stops);
        yield return () => (AliCloud(409, "Rejected.Disabled"), Outcome.Stops);
        yield return () => (new CredentialException(Sensitive), Outcome.Stops);
        // The SDK reports its own timeout as a WebException.
        yield return () => (new WebException("operation is timeout"), Outcome.ReadsAgain);
        yield return () => (new HttpRequestException(Sensitive, new SocketException()), Outcome.ReadsAgain);
        yield return () => (new TeaUnretryableException(null, new HttpRequestException(Sensitive)), Outcome.ReadsAgain);
        yield return () => (new FileNotFoundException("CA file"), Outcome.Stops);
    }

    [Test]
    [MethodDataSource(nameof(AliCloudFailures))]
    public async Task AliCloud_FailedUnwrap(Exception failure, Outcome expected)
    {
        IAliCloudKmsClient client = Substitute.For<IAliCloudKmsClient>();
        client.DecryptAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<byte[]>(failure));
        IAliCloudKmsClientFactory factory = Substitute.For<IAliCloudKmsClientFactory>();
        factory.CreateClient(Arg.Any<AliCloudKmsClientConfiguration>()).Returns(client);
        var provider = new AliCloudKmsProvider(
            factory, null, AliCloudKmsProvider.DefaultType, static _ => null, null);

        await AssertOutcomeAsync(
            await FailUnwrapAsync(provider, "alicloud-kms://cn-hangzhou/orders-kek"), expected, hidesSdkError: false);
    }

    [Test]
    [Arguments(400, "{\"errors\":[\"cipher: message authentication failed\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"chacha20poly1305: message authentication failed\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"invalid ciphertext: no prefix\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"invalid ciphertext: could not decode base64\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"invalid ciphertext length\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"wrong number of fields delimited by ':', got 1 expected 2\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"key version number x count not be decoded\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"key version cannot be negative: -1\"]}", Outcome.MovesRecord)]
    [Arguments(400, "{\"errors\":[\"encryption key not found\"]}", Outcome.Stops)]
    // An operator can make these readable again.
    [Arguments(400, "{\"errors\":[\"ciphertext or signature version is disallowed by policy (too old)\"]}", Outcome.Stops)]
    [Arguments(400, "{\"errors\":[\"invalid ciphertext: version is too new\"]}", Outcome.Stops)]
    [Arguments(403, "{}", Outcome.Stops)]
    [Arguments(404, "{}", Outcome.Stops)]
    [Arguments(429, "{}", Outcome.ReadsAgain)]
    [Arguments(503, "{}", Outcome.ReadsAgain)]
    // A proxy answers instead of Vault.
    [Arguments(400, "", Outcome.Stops)]
    [Arguments(400, "<html>Bad Request</html>", Outcome.Stops)]
    [Arguments(200, "<html>", Outcome.Stops)]
    // The response is damaged, not the wrapped key.
    [Arguments(200, "{\"data\":{\"plaintext\":\"!\"}}", Outcome.Stops)]
    public async Task Vault_DecryptResponse(int status, string body, Outcome expected)
    {
        await AssertOutcomeAsync(
            await FailVaultUnwrapAsync(new VaultStaticTokenProvider("token"), _ => Respond(status, body)),
            expected, hidesSdkError: false);
    }

    [Test]
    [Arguments(400, Outcome.Stops)]
    [Arguments(503, Outcome.ReadsAgain)]
    public async Task Vault_LoginFails_IsNotBlamedOnWrappedKey(int status, Outcome expected)
    {
        // Vault answers 400 to a wrong secret ID and to ciphertext that it cannot decrypt.
        using var http = new HttpClient(new StubHandler(_ => Respond(status, "{\"errors\":[\"invalid secret id\"]}")));

        await AssertOutcomeAsync(
            await FailVaultUnwrapAsync(new VaultAppRoleTokenProvider(http, "role", "secret"),
                static _ => throw new InvalidOperationException("No Transit request expected.")),
            expected, hidesSdkError: false);
    }

    [Test]
    public async Task Vault_RejectsCiphertextAfterNewLogin_MovesRecord()
    {
        int logins = 0;
        int requests = 0;
        using var http = new HttpClient(new StubHandler(_ => Respond(
            200, $"{{\"auth\":{{\"client_token\":\"token-{++logins}\",\"lease_duration\":3600}}}}")));

        SchemaRegistryKmsException exception = await FailVaultUnwrapAsync(
            new VaultAppRoleTokenProvider(http, "role", "secret"),
            _ => ++requests == 1
                ? Respond(403, "{}")
                : Respond(400, "{\"errors\":[\"cipher: message authentication failed\"]}"));

        await AssertOutcomeAsync(exception, Outcome.MovesRecord, hidesSdkError: false);
        await Assert.That(logins).IsEqualTo(2);
        await Assert.That(requests).IsEqualTo(2);
    }

    public static IEnumerable<Func<(Exception Failure, Outcome Expected)>> VaultTransportFailures()
    {
        yield return () => (new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException()), Outcome.ReadsAgain);
        yield return () => (new TaskCanceledException("HttpClient.Timeout", new TimeoutException()), Outcome.ReadsAgain);
        yield return () => (new IOException("connection reset"), Outcome.ReadsAgain);
    }

    [Test]
    [MethodDataSource(nameof(VaultTransportFailures))]
    public async Task Vault_TransportFailure(Exception failure, Outcome expected)
    {
        await AssertOutcomeAsync(
            await FailVaultUnwrapAsync(new VaultStaticTokenProvider("token"), _ => throw failure),
            expected, hidesSdkError: false);
    }

    [Test]
    public async Task Vault_WrappedKeyIsNotTransitCiphertext_MovesRecord()
    {
        VaultKmsProvider provider = CreateVaultProvider(
            new VaultStaticTokenProvider("token"), static _ => throw new InvalidOperationException("No request expected."));

        await AssertOutcomeAsync(
            await FailUnwrapAsync(provider, "https://vault.example/transit/keys/orders-kek", [0, 1, 2]),
            Outcome.MovesRecord, hidesSdkError: false);
    }

    [Test]
    public async Task MissingProvider_Stops()
    {
        await AssertOutcomeAsync(await FailMissingProviderAsync(), Outcome.Stops, hidesSdkError: true);
    }

    public static IEnumerable<Func<(ISchemaRegistryKmsProvider Provider, string InvalidKeyId)>> InvalidKeyIds()
    {
        yield return () => (CreateUnusedAwsProvider(), " ");
        yield return () => (CreateUnusedAwsProvider(), "aws-kms://");
        yield return () => (CreateUnusedAzureProvider(), " ");
        yield return () => (CreateUnusedAzureProvider(), "https://orders.example/keys/orders-kek");
        yield return () => (CreateUnusedAzureProvider(), "https://orders.vault.azure.net/secrets/orders-kek");
        yield return () => (CreateUnusedGcpProvider(), " ");
        yield return () => (CreateUnusedGcpProvider(), "projects/p/cryptoKeys/k");
        yield return () => (CreateUnusedAliCloudProvider(), "orders-kek");
        yield return () => (CreateUnusedAliCloudProvider(), "alicloud-kms://cn-hangzhou/orders%20kek");
        yield return () => (CreateUnusedVaultProvider(), "orders-kek");
        yield return () => (CreateUnusedVaultProvider(), "https://other.example/transit/keys/orders-kek");
        yield return () => (CreateUnusedVaultProvider(), "https://vault.example/transit/orders-kek");
        yield return () => (CreateUnusedVaultProvider(), "https://vault.example/transit/other/orders-kek");
        yield return () => (CreateUnusedVaultProvider(), "https://vault.example/transit/keys/%20");
        yield return () => (CreateUnusedVaultProvider(), "https://vault.example/transit/keys/orders%2Fkek");
        yield return () => (CreateLocalProvider(), "other-kek");
    }

    [Test]
    [MethodDataSource(nameof(InvalidKeyIds))]
    public async Task InvalidKeyId_Stops(ISchemaRegistryKmsProvider provider, string invalidKeyId)
    {
        await AssertOutcomeAsync(
            await FailUnwrapAsync(provider, invalidKeyId), Outcome.Stops, hidesSdkError: false);
    }

    [Test]
    public async Task Aws_KeyArnWithInvalidRegion_Stops()
    {
        using var provider = new AwsKmsProvider(new AmazonKeyManagementServiceConfig
        {
            // A service URL would turn off the routing by region.
            RegionEndpoint = Amazon.RegionEndpoint.EUWest2,
            DefaultAWSCredentials = new BasicAWSCredentials("access", "secret")
        });

        await AssertOutcomeAsync(
            await FailUnwrapAsync(provider, "arn:aws:kms:EU_WEST:123456789012:key/orders-kek"),
            Outcome.Stops, hidesSdkError: true);
    }

    public static IEnumerable<Func<AliCloudKmsProviderOptions>> InvalidAliCloudOptions()
    {
        yield return static () => new AliCloudKmsProviderOptions { AccessKeyId = "access" };
        yield return static () => new AliCloudKmsProviderOptions { CredentialType = "access_key" };
        yield return static () => new AliCloudKmsProviderOptions { CredentialType = "other" };
        yield return static () => new AliCloudKmsProviderOptions { CredentialType = "ram_role_arn" };
        yield return static () => new AliCloudKmsProviderOptions { RoleArn = "role", SecurityToken = "token" };
        yield return static () => new AliCloudKmsProviderOptions { RoleArn = "role", RoleSessionExpiration = 1 };
        yield return static () => new AliCloudKmsProviderOptions
        {
            CredentialType = "sts",
            AccessKeyId = "access",
            AccessKeySecret = "secret"
        };
    }

    [Test]
    [MethodDataSource(nameof(InvalidAliCloudOptions))]
    public async Task AliCloud_InvalidCredentialConfiguration_Stops(AliCloudKmsProviderOptions options)
    {
        await AssertOutcomeAsync(
            await FailUnwrapAsync(CreateUnusedAliCloudProvider(options), "alicloud-kms://cn-hangzhou/orders-kek"),
            Outcome.Stops, hidesSdkError: true);
    }

    public static IEnumerable<Func<(ISchemaRegistryKmsProvider Provider, string KeyId, byte[] WrappedKey)>> InvalidWrappedKeys()
    {
        yield return () => (CreateUnusedAwsProvider(), "alias/orders-kek", []);
        yield return () => (CreateUnusedAzureProvider(), "https://orders.vault.azure.net/keys/orders-kek", []);
        yield return () => (CreateUnusedAzureProvider(), "https://orders.vault.azure.net/keys/orders-kek", "azure:v1:x"u8.ToArray());
        yield return () => (CreateUnusedGcpProvider(), GcpKeyId, []);
        yield return () => (CreateUnusedAliCloudProvider(), "alicloud-kms://cn-hangzhou/orders-kek", []);
        yield return () => (CreateUnusedVaultProvider(), "https://vault.example/transit/keys/orders-kek", []);
        yield return () => (CreateLocalProvider(), "orders-kek", []);
        yield return () => (CreateLocalProvider(), "orders-kek", [1, 2, 3]);
    }

    [Test]
    [MethodDataSource(nameof(InvalidWrappedKeys))]
    public async Task InvalidWrappedKey_MovesRecord(ISchemaRegistryKmsProvider provider, string keyId, byte[] wrappedKey)
    {
        await AssertOutcomeAsync(
            await FailUnwrapAsync(provider, keyId, wrappedKey), Outcome.MovesRecord, hidesSdkError: false);
    }

    [Test]
    public async Task UnclassifiedFailure_InnerExceptionDecides()
    {
        // What a custom KMS provider throws.
        await AssertOutcomeAsync(new SchemaRegistryKmsException("failed"), Outcome.MovesRecord, hidesSdkError: true);
        await AssertOutcomeAsync(
            new SchemaRegistryKmsException("failed", new TimeoutException()), Outcome.ReadsAgain, hidesSdkError: false);
        await AssertOutcomeAsync(
            new SchemaRegistryKmsException("failed", new HttpRequestException("denied", null, HttpStatusCode.Forbidden)),
            Outcome.Stops, hidesSdkError: false);
    }

    internal static Task<SchemaRegistryKmsException> FailAwsUnwrapAsync(HttpStatusCode status)
    {
        return FailAwsUnwrapAsync(Aws(status, "error"));
    }

    internal static async Task<SchemaRegistryKmsException> FailMissingProviderAsync()
    {
        var registry = new SchemaRegistryKmsProviderRegistry([]);
        var key = new SchemaRegistryKmsKeyReference
        {
            KmsType = AwsKmsProvider.DefaultType,
            KmsKeyId = "alias/orders-kek"
        };
        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            async () => await registry.UnwrapKeyAsync(s_wrappedKey, key));
        return exception!;
    }

    // These providers fail before they call the KMS.
    private static AwsKmsProvider CreateUnusedAwsProvider()
    {
        return new AwsKmsProvider(Substitute.For<IAmazonKeyManagementService>());
    }

    private static AzureKeyVaultKmsProvider CreateUnusedAzureProvider()
    {
        return new AzureKeyVaultKmsProvider(Substitute.For<IAzureKeyVaultCryptographyClientFactory>());
    }

    private static GcpKmsProvider CreateUnusedGcpProvider()
    {
        return new GcpKmsProvider(Substitute.For<KeyManagementServiceClient>());
    }

    private static AliCloudKmsProvider CreateUnusedAliCloudProvider(AliCloudKmsProviderOptions? options = null)
    {
        return new AliCloudKmsProvider(
            Substitute.For<IAliCloudKmsClientFactory>(), options, AliCloudKmsProvider.DefaultType, static _ => null, null);
    }

    private static VaultKmsProvider CreateUnusedVaultProvider()
    {
        return new VaultKmsProvider(Substitute.For<IVaultTransitClient>(), new Uri("https://vault.example"));
    }

    private static LocalKmsProvider CreateLocalProvider()
    {
        return new LocalKmsProvider(new Dictionary<string, byte[]> { ["orders-kek"] = new byte[32] });
    }

    private static async Task<SchemaRegistryKmsException> FailAwsUnwrapAsync(Exception failure)
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.DecryptAsync(Arg.Any<AwsDecryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<AwsDecryptResponse>(failure));
        using var provider = new AwsKmsProvider(client);
        return await FailUnwrapAsync(provider, "alias/orders-kek");
    }

    private static Task<SchemaRegistryKmsException> FailGcpUnwrapAsync(Task<GcpDecryptResponse> response)
    {
        KeyManagementServiceClient client = Substitute.For<KeyManagementServiceClient>();
        client.DecryptAsync(Arg.Any<GcpDecryptRequest>(), Arg.Any<CancellationToken>()).Returns(_ => response);
        return FailUnwrapAsync(new GcpKmsProvider(client), GcpKeyId);
    }

    private static Task<SchemaRegistryKmsException> FailVaultUnwrapAsync(
        IVaultTokenProvider tokenProvider, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        return FailUnwrapAsync(
            CreateVaultProvider(tokenProvider, respond), "https://vault.example/transit/keys/orders-kek");
    }

    private static VaultKmsProvider CreateVaultProvider(
        IVaultTokenProvider tokenProvider, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var http = new HttpClient(new StubHandler(respond));
        return new VaultKmsProvider(new VaultTransitHttpClient(http, tokenProvider), new Uri("https://vault.example"));
    }

    private static async Task<SchemaRegistryKmsException> FailUnwrapAsync(
        ISchemaRegistryKmsProvider provider, string keyId, byte[]? wrappedKey = null)
    {
        var key = new SchemaRegistryKmsKeyReference { KmsType = provider.Type, KmsKeyId = keyId };
        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            () => provider.UnwrapKeyAsync(wrappedKey ?? s_wrappedKey, key).AsTask());
        return exception!;
    }

    private static async Task AssertOutcomeAsync(SchemaRegistryKmsException exception, Outcome expected, bool hidesSdkError)
    {
        // The rule executor wraps the error of the KMS provider.
        var failure = new RecordDeserializationException(DeserializationExceptionOrigin.Value, new TopicPartition("orders", 0),
            0, 0, TimestampType.CreateTime, null, null, [], new SchemaRegistryRuleException("rule failed", exception));

        await Assert.That(DeserializationFailure.IsCausedByRecord(failure)).IsEqualTo(expected == Outcome.MovesRecord);
        await Assert.That(DeserializationFailure.IsTransient(failure)).IsEqualTo(expected == Outcome.ReadsAgain);
        if (hidesSdkError)
        {
            await Assert.That(exception.InnerException).IsNull();
            await Assert.That(exception.ToString()).DoesNotContain(Sensitive);
        }
    }

    private static AmazonKeyManagementServiceException Aws(HttpStatusCode status, string code)
    {
        return new AmazonKeyManagementServiceException(Sensitive, ErrorType.Unknown, code, "request", status);
    }

    private static RpcException Rpc(StatusCode status, Exception? cause = null)
    {
        return new RpcException(new Status(status, Sensitive, cause));
    }

    private static TokenResponseException Token(HttpStatusCode status)
    {
        return new TokenResponseException(new TokenErrorResponse { Error = "invalid_grant" }, status);
    }

    private static TeaException AliCloud(int status, string? code)
    {
        return new TeaException(new Dictionary<string, object?>
        {
            ["code"] = code,
            ["message"] = "failed",
            ["data"] = new Dictionary<string, object> { ["statusCode"] = status }
        });
    }

    private static HttpResponseMessage Respond(int status, string body)
    {
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8) };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(respond(request));
        }
    }
}
