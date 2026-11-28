using System.Text;
using Dekaf.Errors;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security.Sasl;

public class OAuthBearerAuthenticatorTests
{
    // SOH (U+0001) is the SASL key/value separator (kvsep) in RFC 7628.
    private const char Soh = (char)1;

    [Test]
    public async Task MechanismName_ReturnsOAuthBearer()
    {
        OAuthBearerToken token = CreateValidToken();
        var authenticator = new OAuthBearerAuthenticator(token);

        await Assert.That(authenticator.MechanismName).IsEqualTo("OAUTHBEARER");
    }

    [Test]
    public async Task GetInitialResponse_WithValidToken_ReturnsCorrectFormat()
    {
        var token = new OAuthBearerToken
        {
            TokenValue = "test-jwt-token",
            Expiration = DateTimeOffset.UtcNow.AddHours(1),
            PrincipalName = "test-user"
        };
        var authenticator = new OAuthBearerAuthenticator(token);

        byte[] response = authenticator.GetInitialResponse();
        string responseStr = Encoding.UTF8.GetString(response);

        // Per RFC 7628 the initial client response is:
        //   gs2-header kvsep auth=Bearer <token> kvsep kvsep
        // i.e. the auth kvpair carries its own trailing kvsep and a final kvsep closes the list,
        // so the message ends with a double SOH.
        string expected = $"n,,{Soh}auth=Bearer test-jwt-token{Soh}{Soh}";
        await Assert.That(responseStr).IsEqualTo(expected);
    }

    [Test]
    public async Task GetInitialResponse_WithExtensions_IncludesExtensions()
    {
        var token = new OAuthBearerToken
        {
            TokenValue = "test-jwt-token",
            Expiration = DateTimeOffset.UtcNow.AddHours(1),
            PrincipalName = "test-user",
            Extensions = new Dictionary<string, string>
            {
                ["ext1"] = "value1",
                ["ext2"] = "value2"
            }
        };
        var authenticator = new OAuthBearerAuthenticator(token);

        byte[] response = authenticator.GetInitialResponse();
        string responseStr = Encoding.UTF8.GetString(response);

        // Each kvpair (including extensions) is terminated by SOH, then a final SOH closes the list.
        await Assert.That(responseStr).Contains($"auth=Bearer test-jwt-token{Soh}");
        await Assert.That(responseStr).Contains($"ext1=value1{Soh}");
        await Assert.That(responseStr).Contains($"ext2=value2{Soh}");
        await Assert.That(responseStr.EndsWith($"{Soh}{Soh}", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task GetInitialResponse_DoesNotCompleteUntilServerResponds()
    {
        OAuthBearerToken token = CreateValidToken();
        var authenticator = new OAuthBearerAuthenticator(token);

        await Assert.That(authenticator.IsComplete).IsFalse();

        _ = authenticator.GetInitialResponse();

        // OAUTHBEARER only completes once the server's response is evaluated; completing on the
        // initial response would skip the server's RFC 7628 error challenge on failure.
        await Assert.That(authenticator.IsComplete).IsFalse();

        _ = authenticator.EvaluateChallenge([]);

        await Assert.That(authenticator.IsComplete).IsTrue();
    }

    [Test]
    public async Task GetInitialResponse_WithExpiredToken_ThrowsAuthenticationException()
    {
        var token = new OAuthBearerToken
        {
            TokenValue = "expired-token",
            Expiration = DateTimeOffset.UtcNow.AddMinutes(-5),
            PrincipalName = "test-user"
        };
        var authenticator = new OAuthBearerAuthenticator(token);

        await Assert.That(() => authenticator.GetInitialResponse())
            .Throws<AuthenticationException>()
            .WithMessageContaining("expired");
    }

    [Test]
    public async Task EvaluateChallenge_WithEmptyChallenge_ReturnsNullAndCompletesAuthentication()
    {
        OAuthBearerToken token = CreateValidToken();
        var authenticator = new OAuthBearerAuthenticator(token);
        _ = authenticator.GetInitialResponse();

        byte[]? result = authenticator.EvaluateChallenge([]);

        await Assert.That(result).IsNull();
        await Assert.That(authenticator.IsComplete).IsTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("\r\n")]
    [Arguments("\t \r\n")]
    public async Task EvaluateChallenge_WithJsonError_ThrowsAuthenticationException(string prefix)
    {
        OAuthBearerToken token = CreateValidToken();
        var authenticator = new OAuthBearerAuthenticator(token);
        _ = authenticator.GetInitialResponse();

        byte[] errorChallenge = Encoding.UTF8.GetBytes(prefix + "{\"status\":\"invalid_token\",\"scope\":\"required_scope\"}");

        await Assert.That(() => authenticator.EvaluateChallenge(errorChallenge))
            .Throws<AuthenticationException>()
            .WithMessageContaining("invalid_token");
        await Assert.That(authenticator.IsComplete).IsFalse();
    }

    [Test]
    [Arguments("invalid response")]
    [Arguments(" \r\n\t")]
    [Arguments("{malformed")]
    [Arguments("[]")]
    [Arguments("null")]
    [Arguments("\u0001")]
    public async Task EvaluateChallenge_WithUnexpectedNonemptyResponse_DoesNotComplete(string response)
    {
        var authenticator = new OAuthBearerAuthenticator(CreateValidToken());
        _ = authenticator.GetInitialResponse();

        await Assert.That(() => authenticator.EvaluateChallenge(Encoding.UTF8.GetBytes(response)))
            .Throws<AuthenticationException>();
        await Assert.That(authenticator.IsComplete).IsFalse();
    }

    [Test]
    public async Task EvaluateChallenge_WithInvalidUtf8_DoesNotComplete()
    {
        var authenticator = new OAuthBearerAuthenticator(CreateValidToken());
        _ = authenticator.GetInitialResponse();

        await Assert.That(() => authenticator.EvaluateChallenge([0xff, 0xfe]))
            .Throws<AuthenticationException>();
        await Assert.That(authenticator.IsComplete).IsFalse();
    }

    [Test]
    public async Task Constructor_WithNullToken_ThrowsArgumentNullException()
    {
        await Assert.That(() => new OAuthBearerAuthenticator((OAuthBearerToken)null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Constructor_WithNullTokenProvider_ThrowsArgumentNullException()
    {
        await Assert.That(() => new OAuthBearerAuthenticator((Func<CancellationToken, ValueTask<OAuthBearerToken>>)null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task GetTokenAsync_WithStaticToken_ReturnsSameToken()
    {
        OAuthBearerToken token = CreateValidToken();
        var authenticator = new OAuthBearerAuthenticator(token);

        OAuthBearerToken result = await authenticator.GetTokenAsync();

        await Assert.That(ReferenceEquals(result, token)).IsTrue();
    }

    [Test]
    public async Task GetTokenAsync_WithTokenProvider_InvokesProvider()
    {
        OAuthBearerToken token = CreateValidToken();
        bool providerCalled = false;
        var authenticator = new OAuthBearerAuthenticator(ct =>
        {
            providerCalled = true;
            return new ValueTask<OAuthBearerToken>(token);
        });

        OAuthBearerToken result = await authenticator.GetTokenAsync();

        await Assert.That(providerCalled).IsTrue();
        await Assert.That(ReferenceEquals(result, token)).IsTrue();
    }

    [Test]
    public async Task GetInitialResponse_WithTokenProvider_WithoutCallingGetTokenAsync_ThrowsInvalidOperationException()
    {
        OAuthBearerToken token = CreateValidToken();
        var authenticator = new OAuthBearerAuthenticator(_ => new ValueTask<OAuthBearerToken>(token));

        await Assert.That(() => authenticator.GetInitialResponse())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("GetTokenAsync");
    }

    private static OAuthBearerToken CreateValidToken()
    {
        return new()
        {
            TokenValue = "valid-test-token",
            Expiration = DateTimeOffset.UtcNow.AddHours(1),
            PrincipalName = "test-user"
        };
    }
}
