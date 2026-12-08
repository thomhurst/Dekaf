using System.Net;
using Dekaf.Errors;
using Dekaf.Retry;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security.Sasl;

public sealed partial class AwsMskIamDefaultCredentialsProviderTests
{
    [Test]
    [MatrixDataSource]
    public async Task FirstLookupFailure_ConfiguredSourceIsRetriableAndNextCallRecovers(
        [Matrix(RenewalSource.WebIdentity, RenewalSource.Container)] RenewalSource source,
        [Matrix("connection", "timeout", "408", "429", "500", "503")] string failure)
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, source);
        bool fail = true;
        using var http = new HttpClient(new CredentialHandler((request, _) => Task.FromResult(fail
            ? FailureResponse(failure)
            : SuccessResponse(request, "recovered", DateTimeOffset.UtcNow.AddHours(1)))));
        var provider = new AwsMskIamDefaultCredentialsProvider(http);

        AuthenticationException? exception = await Assert.That(async () => await provider.GetCredentialsAsync())
            .Throws<AuthenticationException>();
        fail = false;
        AwsCredentials recovered = await provider.GetCredentialsAsync();

        await Assert.That(exception!.Message)
            .Contains(source == RenewalSource.WebIdentity ? "web identity" : "container credentials");
        await Assert.That(exception.InnerException is HttpRequestException or TaskCanceledException).IsTrue();
        await AssertRetriedByEveryPolicyAsync(exception, expected: true);
        await Assert.That(recovered.AccessKeyId).IsEqualTo("recovered");
    }

    [Test]
    [Arguments("Throttling", true)]
    [Arguments("IDPCommunicationError", true)]
    [Arguments("InvalidIdentityToken", false)]
    public async Task FirstLookupFailure_StsBadRequestIsRetriableOnlyForRetriableCodes(string code, bool retriable)
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, RenewalSource.WebIdentity);
        using var http = new HttpClient(new CredentialHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent($"<ErrorResponse><Error><Code>{code}</Code></Error></ErrorResponse>")
            })));

        await AssertRetriedByEveryPolicyAsync(await CaptureFailureAsync(new AwsMskIamDefaultCredentialsProvider(http)), retriable);
    }

    [Test]
    public async Task FirstLookupFailure_NamesFirstFailedSource()
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, RenewalSource.WebIdentity);
        ConfigureSource(environment, RenewalSource.Container);
        EnableInstanceMetadata();
        var requested = new List<RenewalSource>();
        using var http = new HttpClient(new CredentialHandler((request, _) =>
        {
            requested.Add(GetSource(request));
            return Task.FromResult(FailureResponse("503"));
        }));

        Exception exception = await CaptureFailureAsync(new AwsMskIamDefaultCredentialsProvider(http));

        await Assert.That(exception.Message).Contains("web identity");
        await Assert.That(requested.SequenceEqual(
            [RenewalSource.WebIdentity, RenewalSource.Container, RenewalSource.InstanceMetadata])).IsTrue();
    }

    [Test]
    [Arguments("connection")]
    [Arguments("timeout")]
    public async Task FirstLookupFailure_UnreachableInstanceMetadataIsMissingCredentials(string failure)
    {
        using var environment = new CredentialEnvironment();
        EnableInstanceMetadata();
        using var http = new HttpClient(new CredentialHandler((_, _) => Task.FromResult(FailureResponse(failure))));

        Exception exception = await CaptureFailureAsync(new AwsMskIamDefaultCredentialsProvider(http));

        await Assert.That(exception).IsTypeOf<InvalidOperationException>();
        await AssertRetriedByEveryPolicyAsync(exception, expected: false);
    }

    [Test]
    [Arguments("/latest/api/token", "503")]
    [Arguments("/latest/meta-data/iam/security-credentials/", "429")]
    [Arguments("/latest/meta-data/iam/security-credentials/", "timeout")]
    [Arguments("/latest/meta-data/iam/security-credentials/test-role", "connection")]
    public async Task FirstLookupFailure_InstanceMetadataThatAnsweredIsRetriable(string failingPath, string failure)
    {
        using var environment = new CredentialEnvironment();
        EnableInstanceMetadata();
        using var http = new HttpClient(new CredentialHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == failingPath
                ? FailureResponse(failure)
                : SuccessResponse(request, "unused", DateTimeOffset.UtcNow.AddHours(1)))));

        Exception exception = await CaptureFailureAsync(new AwsMskIamDefaultCredentialsProvider(http));

        await Assert.That(exception.Message).Contains("EC2 instance metadata");
        await AssertRetriedByEveryPolicyAsync(exception, expected: true);
    }

    [Test]
    public async Task FirstLookupFailure_InstanceMetadataStaysRetriableWhenRetryCannotConnect()
    {
        using var environment = new CredentialEnvironment();
        EnableInstanceMetadata();
        string failure = "503";
        using var http = new HttpClient(new CredentialHandler((_, _) => Task.FromResult(FailureResponse(failure))));
        var provider = new AwsMskIamDefaultCredentialsProvider(http);
        _ = await CaptureFailureAsync(provider);

        failure = "connection";

        await AssertRetriedByEveryPolicyAsync(await CaptureFailureAsync(provider), expected: true);
    }

    [Test]
    public async Task FirstLookupFailure_RejectedRequestIsNotRetriable()
    {
        using var environment = new CredentialEnvironment();
        ConfigureSource(environment, RenewalSource.Container);
        using var http = new HttpClient(new CredentialHandler((_, _) => Task.FromResult(FailureResponse("403"))));

        Exception exception = await CaptureFailureAsync(new AwsMskIamDefaultCredentialsProvider(http));

        await Assert.That(exception).IsTypeOf<InvalidOperationException>();
        await AssertRetriedByEveryPolicyAsync(exception, expected: false);
    }

    private static async Task<Exception> CaptureFailureAsync(AwsMskIamDefaultCredentialsProvider provider)
    {
        try
        {
            _ = await provider.GetCredentialsAsync();
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("The credentials lookup was expected to fail.");
    }

    private static async Task AssertRetriedByEveryPolicyAsync(Exception exception, bool expected)
    {
        foreach (TransportRetryPolicy policy in new[]
        {
            TransportRetryPolicy.GroupJoin, TransportRetryPolicy.ProducerTransaction, TransportRetryPolicy.Request
        })
        {
            await Assert.That(TransportFailureClassifier.IsRetriable(exception, policy, ownerDisposed: false)).IsEqualTo(expected);
        }
    }
}
