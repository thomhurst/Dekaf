using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security.Sasl;

public sealed partial class OAuthBearerTokenProviderTests
{
    [Test]
    public async Task InvalidateToken_AfterRetryInterval_NextCallFetchesNewToken()
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 3600),
            _ => TokenResponse("t2", 3600));
        using OAuthBearerTokenProvider provider = CreateCachingProvider(handler, clock);
        OAuthBearerToken rejected = await provider.GetTokenAsync();
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);

        provider.InvalidateToken(rejected);
        OAuthBearerToken next = await provider.GetTokenAsync();

        await Assert.That(next.TokenValue).IsEqualTo("t2");
        await Assert.That(handler.RequestCount).IsEqualTo(2);
        await Assert.That(await provider.GetTokenAsync()).IsSameReferenceAs(next);
        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    [Test]
    public async Task InvalidateToken_SoonAfterFetch_WaitsForRetryIntervalBeforeFetching()
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 3600),
            _ => TokenResponse("t2", 3600));
        using OAuthBearerTokenProvider provider = CreateCachingProvider(handler, clock);
        OAuthBearerToken rejected = await provider.GetTokenAsync();
        clock.Advance(TimeSpan.FromSeconds(1));

        provider.InvalidateToken(rejected);
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval - TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        OAuthBearerToken insideInterval = await provider.GetTokenAsync();

        await Assert.That(insideInterval).IsSameReferenceAs(rejected);
        await Assert.That(handler.RequestCount).IsEqualTo(1);

        clock.Advance(TimeSpan.FromTicks(1));
        OAuthBearerToken next = await provider.GetTokenAsync();

        await Assert.That(next.TokenValue).IsEqualTo("t2");
        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    [Test]
    public async Task InvalidateToken_WithReplacedToken_KeepsCurrentToken()
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 3600),
            _ => TokenResponse("t2", 3600));
        using OAuthBearerTokenProvider provider = CreateCachingProvider(handler, clock);
        OAuthBearerToken stale = await provider.GetTokenAsync();
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);
        provider.InvalidateToken(stale);
        OAuthBearerToken current = await provider.GetTokenAsync();
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);

        // Another connection reports the token that was already replaced.
        provider.InvalidateToken(stale);

        await Assert.That(await provider.GetTokenAsync()).IsSameReferenceAs(current);
        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    [Test]
    public async Task InvalidateToken_WhenRefreshFailsTemporarily_RetriesAfterInterval()
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 3600),
            _ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)),
            _ => TokenResponse("t2", 3600));
        using OAuthBearerTokenProvider provider = CreateCachingProvider(handler, clock);
        OAuthBearerToken rejected = await provider.GetTokenAsync();
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);

        provider.InvalidateToken(rejected);
        OAuthBearerToken afterFailure = await provider.GetTokenAsync();
        OAuthBearerToken insideInterval = await provider.GetTokenAsync();

        await Assert.That(afterFailure).IsSameReferenceAs(rejected);
        await Assert.That(insideInterval).IsSameReferenceAs(rejected);
        await Assert.That(handler.RequestCount).IsEqualTo(2);

        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);
        OAuthBearerToken next = await provider.GetTokenAsync();

        await Assert.That(next.TokenValue).IsEqualTo("t2");
        await Assert.That(handler.RequestCount).IsEqualTo(3);
    }

    [Test]
    public async Task InvalidateToken_AfterFailedRefresh_KeepsRetryInterval()
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 3600),
            _ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)),
            _ => TokenResponse("t2", 3600));
        using OAuthBearerTokenProvider provider = CreateCachingProvider(handler, clock);
        OAuthBearerToken rejected = await provider.GetTokenAsync();
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);
        provider.InvalidateToken(rejected);
        OAuthBearerToken afterFailure = await provider.GetTokenAsync();
        clock.Advance(TimeSpan.FromSeconds(1));

        // The broker rejects the fallback token again during the token endpoint outage.
        provider.InvalidateToken(afterFailure);
        OAuthBearerToken insideInterval = await provider.GetTokenAsync();

        await Assert.That(insideInterval).IsSameReferenceAs(rejected);
        await Assert.That(handler.RequestCount).IsEqualTo(2);

        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval - TimeSpan.FromSeconds(1));
        OAuthBearerToken next = await provider.GetTokenAsync();

        await Assert.That(next.TokenValue).IsEqualTo("t2");
        await Assert.That(handler.RequestCount).IsEqualTo(3);
    }

    private static OAuthBearerTokenProvider CreateCachingProvider(HttpMessageHandler handler, TestClock clock)
    {
        return new OAuthBearerTokenProvider(
            new OAuthBearerConfig
            {
                TokenEndpointUrl = "https://auth.example.test/token",
                ClientId = "client",
                ClientSecret = "secret",
                TokenRefreshBufferSeconds = 60
            },
            new HttpClient(handler),
            () => clock.UtcNow,
            OAuthBearerTokenProvider.DefaultRefreshTimeout);
    }
}
