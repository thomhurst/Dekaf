using System.Net;
using Dekaf.Errors;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security.Sasl;

public sealed partial class AwsMskIamDefaultCredentialsProviderTests
{
    [Test]
    [MatrixDataSource]
    public async Task RenewalFailure_KeepsValidCredentialsAndRetriesOnNextCall(
        [Matrix(RenewalSource.WebIdentity, RenewalSource.Container, RenewalSource.InstanceMetadata)] RenewalSource source,
        [Matrix("connection", "timeout", "408", "429", "500", "503")] string failure)
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, source);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string? currentFailure = null;
        string access = "first";
        int calls = 0;
        using var http = new HttpClient(new CredentialHandler((request, _) =>
        {
            if (GetSource(request) != source)
            {
                return Task.FromResult(SuccessResponse(request, "other", now.AddHours(6)));
            }

            calls++;
            return Task.FromResult(currentFailure is null
                ? SuccessResponse(request, access, now.AddHours(1))
                : FailureResponse(currentFailure));
        }));
        var provider = new AwsMskIamDefaultCredentialsProvider(http, utcNow: () => now);
        AwsCredentials first = await provider.GetCredentialsAsync();
        EnableInstanceMetadata();

        now = first.Expiration!.Value.AddMinutes(-4);
        currentFailure = failure;
        int callsBeforeFailure = calls;
        AwsCredentials afterFailure = await provider.GetCredentialsAsync();
        int callsAfterFailure = calls;
        currentFailure = null;
        access = "renewed";
        AwsCredentials renewed = await provider.GetCredentialsAsync();

        await Assert.That(first.AccessKeyId).IsEqualTo("first");
        await Assert.That(afterFailure).IsSameReferenceAs(first);
        await Assert.That(callsAfterFailure).IsEqualTo(callsBeforeFailure + 1);
        await Assert.That(renewed.AccessKeyId).IsEqualTo("renewed");
    }

    [Test]
    [Arguments(RenewalSource.WebIdentity, "web identity")]
    [Arguments(RenewalSource.Container, "container credentials")]
    [Arguments(RenewalSource.InstanceMetadata, "EC2 instance metadata")]
    public async Task RenewalFailure_ExpiredCredentialsThrowErrorThatNamesSource(RenewalSource source, string sourceName)
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, source);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool fail = false;
        using var http = new HttpClient(new CredentialHandler((request, _) =>
            Task.FromResult(GetSource(request) != source
                ? SuccessResponse(request, "other", now.AddHours(6))
                : fail
                    ? FailureResponse("503")
                    : SuccessResponse(request, "first", now.AddHours(1)))));
        var provider = new AwsMskIamDefaultCredentialsProvider(http, utcNow: () => now);
        AwsCredentials first = await provider.GetCredentialsAsync();
        EnableInstanceMetadata();

        now = first.Expiration!.Value;
        fail = true;

        // The second call proves that the failed source stays selected after the error.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            AuthenticationException? exception = await Assert.That(async () => await provider.GetCredentialsAsync())
                .Throws<AuthenticationException>();
            await Assert.That(exception!.Message).Contains(sourceName);
            await Assert.That(exception.InnerException).IsTypeOf<HttpRequestException>();
            await AssertRetriedByEveryPolicyAsync(exception, expected: true);
        }

        fail = false;
        AwsCredentials recovered = await provider.GetCredentialsAsync();
        await Assert.That(recovered.AccessKeyId).IsEqualTo("first");
        await Assert.That(recovered).IsNotSameReferenceAs(first);
    }

    [Test]
    [Arguments("/latest/meta-data/iam/security-credentials/")]
    [Arguments("/latest/meta-data/iam/security-credentials/test-role")]
    public async Task RenewalFailure_InstanceMetadataLaterRequestFailureKeepsValidCredentials(string failingPath)
    {
        using var environment = new CredentialEnvironment();
        EnableInstanceMetadata();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool fail = false;
        using var http = new HttpClient(new CredentialHandler((request, _) =>
            Task.FromResult(fail && request.RequestUri!.AbsolutePath == failingPath
                ? FailureResponse("503")
                : SuccessResponse(request, "first", now.AddHours(1)))));
        var provider = new AwsMskIamDefaultCredentialsProvider(http, utcNow: () => now);
        AwsCredentials first = await provider.GetCredentialsAsync();

        now = first.Expiration!.Value.AddMinutes(-4);
        fail = true;

        await Assert.That(await provider.GetCredentialsAsync()).IsSameReferenceAs(first);
    }

    [Test]
    [Arguments("Throttling", true)]
    [Arguments("ThrottlingException", true)]
    [Arguments("IDPCommunicationError", true)]
    [Arguments("InvalidIdentityToken", false)]
    public async Task RenewalFailure_StsBadRequestIsTemporaryOnlyForRetriableCodes(string code, bool keepsCredentials)
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, RenewalSource.WebIdentity);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool fail = false;
        using var http = new HttpClient(new CredentialHandler((request, _) =>
            Task.FromResult(GetSource(request) != RenewalSource.WebIdentity
                ? SuccessResponse(request, "other", now.AddHours(6))
                : fail
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            $"<ErrorResponse><Error><Type>Sender</Type><Code>{code}</Code></Error></ErrorResponse>")
                    }
                    : SuccessResponse(request, "first", now.AddHours(1)))));
        var provider = new AwsMskIamDefaultCredentialsProvider(http, utcNow: () => now);
        AwsCredentials first = await provider.GetCredentialsAsync();
        EnableInstanceMetadata();

        now = first.Expiration!.Value.AddMinutes(-4);
        fail = true;
        AwsCredentials credentials = await provider.GetCredentialsAsync();

        await Assert.That(credentials.AccessKeyId).IsEqualTo(keepsCredentials ? "first" : "other");
    }

    [Test]
    public async Task RenewalFailure_CredentialsWithoutExpirationAreKeptAndRetriedOnNextCall()
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, RenewalSource.Container);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int calls = 0;
        using var http = new HttpClient(new CredentialHandler((_, _) => Task.FromResult(++calls == 2
            ? FailureResponse("503")
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"AccessKeyId":"access-{{calls}}","SecretAccessKey":"secret"}""")
            })));
        var provider = new AwsMskIamDefaultCredentialsProvider(http, utcNow: () => now);
        AwsCredentials first = await provider.GetCredentialsAsync();

        now += AwsMskIamDefaultCredentialsProvider.CacheRefreshInterval;
        AwsCredentials afterFailure = await provider.GetCredentialsAsync();
        AwsCredentials renewed = await provider.GetCredentialsAsync();

        await Assert.That(afterFailure).IsSameReferenceAs(first);
        await Assert.That(renewed.AccessKeyId).IsEqualTo("access-3");
    }

    [Test]
    [Arguments(RenewalSource.WebIdentity)]
    [Arguments(RenewalSource.Container)]
    [Arguments(RenewalSource.InstanceMetadata)]
    public async Task RenewalCanceledByCaller_ThrowsInsteadOfReturningValidCredentials(RenewalSource source)
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, source);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using var cancellation = new CancellationTokenSource();
        bool cancel = false;
        using var http = new HttpClient(new CredentialHandler((request, token) =>
        {
            if (cancel)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return Task.FromResult(SuccessResponse(request, "first", now.AddHours(1)));
        }));
        var provider = new AwsMskIamDefaultCredentialsProvider(http, utcNow: () => now);
        AwsCredentials first = await provider.GetCredentialsAsync();

        now = first.Expiration!.Value.AddMinutes(-4);
        cancel = true;

        await Assert.That(async () => await provider.GetCredentialsAsync(cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    public enum RenewalSource
    {
        WebIdentity,
        Container,
        InstanceMetadata
    }

    private static void ConfigureSource(CredentialEnvironment environment, RenewalSource source)
    {
        switch (source)
        {
            case RenewalSource.WebIdentity:
                Environment.SetEnvironmentVariable("AWS_ROLE_ARN", "arn:aws:iam::123456789012:role/test");
                Environment.SetEnvironmentVariable("AWS_WEB_IDENTITY_TOKEN_FILE", environment.WriteFile("web-identity-token"));
                break;
            case RenewalSource.Container:
                Environment.SetEnvironmentVariable("AWS_CONTAINER_CREDENTIALS_RELATIVE_URI", "/credentials/test");
                break;
            default:
                EnableInstanceMetadata();
                break;
        }
    }

    private static void EnableInstanceMetadata()
    {
        Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "false");
    }

    private static RenewalSource GetSource(HttpRequestMessage request)
    {
        return request.RequestUri!.Host switch
        {
            "169.254.169.254" => RenewalSource.InstanceMetadata,
            "169.254.170.2" => RenewalSource.Container,
            _ => RenewalSource.WebIdentity
        };
    }

    private static HttpResponseMessage SuccessResponse(HttpRequestMessage request, string access, DateTimeOffset expiration)
    {
        string? content = request.RequestUri!.AbsolutePath switch
        {
            "/latest/api/token" => "imds-token",
            "/latest/meta-data/iam/security-credentials/" => "test-role",
            "/" => $"""
                <AssumeRoleWithWebIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/">
                  <AssumeRoleWithWebIdentityResult><Credentials>
                    <AccessKeyId>{access}</AccessKeyId><SecretAccessKey>secret</SecretAccessKey>
                    <SessionToken>token</SessionToken><Expiration>{expiration:O}</Expiration>
                  </Credentials></AssumeRoleWithWebIdentityResult>
                </AssumeRoleWithWebIdentityResponse>
                """,
            _ => null
        };

        return content is null
            ? CredentialResponse(expiration, access)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) };
    }

    private static HttpResponseMessage FailureResponse(string failure)
    {
        return failure switch
        {
            "connection" => throw new HttpRequestException("Connection refused"),
            "timeout" => throw new TaskCanceledException("The request timed out"),
            _ => new HttpResponseMessage((HttpStatusCode)int.Parse(failure))
        };
    }
}
