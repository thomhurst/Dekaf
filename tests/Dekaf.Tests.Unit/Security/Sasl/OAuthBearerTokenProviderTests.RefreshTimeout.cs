using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security.Sasl;

public sealed partial class OAuthBearerTokenProviderTests
{
    private static readonly TimeSpan s_shortRefreshTimeout = TimeSpan.FromMilliseconds(50);

    // Ends a test that would otherwise wait for an endpoint that never answers.
    private static readonly TimeSpan s_testLimit = TimeSpan.FromSeconds(30);

    [Test]
    public async Task DefaultRefreshTimeout_IsWellBelowConnectionSetupTimeout()
    {
        TimeSpan setupTimeout = new Dekaf.Networking.ConnectionOptions().ConnectionTimeout;

        await Assert.That(OAuthBearerTokenProvider.DefaultRefreshTimeout).IsLessThanOrEqualTo(setupTimeout / 3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTokenAsync_WhenRefreshHangs_ReturnsCachedTokenAndRetriesAfterInterval(bool azureImds)
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 50),
            HangAsync,
            _ => TokenResponse("t2", 3600));
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(
            azureImds, handler, clock, s_shortRefreshTimeout);
        OAuthBearerToken first = await provider.GetTokenAsync();

        OAuthBearerToken afterHang = await provider.GetTokenAsync().AsTask().WaitAsync(s_testLimit);
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval - TimeSpan.FromTicks(1));
        OAuthBearerToken insideInterval = await provider.GetTokenAsync();

        await Assert.That(afterHang).IsSameReferenceAs(first);
        await Assert.That(insideInterval).IsSameReferenceAs(first);
        await Assert.That(handler.RequestCount).IsEqualTo(2);

        clock.Advance(TimeSpan.FromTicks(1));
        OAuthBearerToken refreshed = await provider.GetTokenAsync();

        await Assert.That(refreshed.TokenValue).IsEqualTo("t2");
        await Assert.That(handler.RequestCount).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTokenAsync_WhenRefreshHangs_ConcurrentCallersShareOneRequest(bool azureImds)
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 50),
            async cancellationToken =>
            {
                requestStarted.SetResult();
                try
                {
                    return await HangAsync(cancellationToken);
                }
                finally
                {
                    // Holds the refresh open until every caller waits for it.
                    await abandon.Task;
                }
            });
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(
            azureImds, handler, new TestClock(), s_shortRefreshTimeout);
        OAuthBearerToken first = await provider.GetTokenAsync();

        Task<OAuthBearerToken> refreshing = provider.GetTokenAsync().AsTask();
        await requestStarted.Task.WaitAsync(s_testLimit);
        Task<OAuthBearerToken>[] waiting = [.. Enumerable.Range(0, 8).Select(_ => provider.GetTokenAsync().AsTask())];
        abandon.SetResult();
        OAuthBearerToken[] tokens = await Task.WhenAll([refreshing, .. waiting]).WaitAsync(s_testLimit);

        foreach (OAuthBearerToken token in tokens)
        {
            await Assert.That(token).IsSameReferenceAs(first);
        }

        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTokenAsync_RetryIntervalEndsWhenCachedTokenExpires(bool azureImds)
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 3),
            HangAsync,
            _ => TokenResponse("t2", 3600));
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(
            azureImds, handler, clock, s_shortRefreshTimeout);
        OAuthBearerToken first = await provider.GetTokenAsync();
        OAuthBearerToken afterHang = await provider.GetTokenAsync().AsTask().WaitAsync(s_testLimit);
        await Assert.That(afterHang).IsSameReferenceAs(first);

        clock.Advance(TimeSpan.FromSeconds(3));
        OAuthBearerToken refreshed = await provider.GetTokenAsync();

        await Assert.That(refreshed.TokenValue).IsEqualTo("t2");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTokenAsync_WhenTokenExpiresDuringHangingRefresh_RequestsTokenWithoutRefreshTimeout(
        bool azureImds)
    {
        var clock = new TestClock();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 3),
            cancellationToken =>
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                return HangAsync(cancellationToken);
            },
            SlowTokenResponseAsync);
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(
            azureImds, handler, clock, s_shortRefreshTimeout);
        _ = await provider.GetTokenAsync();

        OAuthBearerToken refreshed = await provider.GetTokenAsync().AsTask().WaitAsync(s_testLimit);

        await Assert.That(refreshed.TokenValue).IsEqualTo("slow");
        await Assert.That(handler.RequestCount).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTokenAsync_WithoutCachedToken_DoesNotApplyRefreshTimeout(bool azureImds)
    {
        var handler = new HangingHandler(SlowTokenResponseAsync);
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(
            azureImds, handler, new TestClock(), s_shortRefreshTimeout);

        OAuthBearerToken token = await provider.GetTokenAsync().AsTask().WaitAsync(s_testLimit);

        await Assert.That(token.TokenValue).IsEqualTo("slow");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTokenAsync_WhenCallerCancelsHangingRefresh_Throws(bool azureImds)
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new HangingHandler(
            _ => TokenResponse("t1", 50),
            cancellationToken =>
            {
                cancellation.Cancel();
                return HangAsync(cancellationToken);
            });
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(
            azureImds, handler, new TestClock(), Timeout.InfiniteTimeSpan);
        _ = await provider.GetTokenAsync();

        await Assert.That(() => provider.GetTokenAsync(cancellation.Token).AsTask().WaitAsync(s_testLimit))
            .Throws<OperationCanceledException>();
    }

    private static Task<HttpResponseMessage> TokenResponse(string token, int expiresIn)
    {
        return Task.FromResult(JsonResponse($$"""{"access_token":"{{token}}","expires_in":{{expiresIn}}}"""));
    }

    private static async Task<HttpResponseMessage> HangAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("The request was not cancelled.");
    }

    // Answers after the refresh timeout, so it fails if that timeout applies to the request.
    private static async Task<HttpResponseMessage> SlowTokenResponseAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(s_shortRefreshTimeout * 4, cancellationToken);
        return await TokenResponse("slow", 3600);
    }

    private sealed class TestClock
    {
        public DateTimeOffset UtcNow
        {
            get; private set;
        } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan duration)
        {
            UtcNow += duration;
        }
    }

    private sealed class HangingHandler(
        params Func<CancellationToken, Task<HttpResponseMessage>>[] responses) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return responses[Interlocked.Increment(ref _requestCount) - 1](cancellationToken);
        }
    }
}
