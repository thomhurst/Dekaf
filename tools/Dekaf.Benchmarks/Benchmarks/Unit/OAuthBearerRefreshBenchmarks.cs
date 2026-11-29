using BenchmarkDotNet.Attributes;
using Dekaf.Security.Sasl;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>Token-cache reads and synchronous refresh coordination, without identity-service I/O.</summary>
[MemoryDiagnoser]
public class OAuthBearerRefreshBenchmarks
{
    private static readonly OAuthBearerToken s_validToken = new()
    {
        TokenValue = "cached-token",
        PrincipalName = "benchmark",
        Expiration = DateTimeOffset.MaxValue
    };

    private static readonly OAuthBearerToken s_refreshRequiredToken = new()
    {
        TokenValue = "refresh-token",
        PrincipalName = "benchmark",
        Expiration = DateTimeOffset.MinValue
    };

    private OAuthBearerAuthenticator _cached = null!;
    private OAuthBearerAuthenticator _refresh = null!;

    [GlobalSetup]
    public void Setup()
    {
        _cached = new OAuthBearerAuthenticator(s_validToken);
        _refresh = new OAuthBearerAuthenticator(static _ => ValueTask.FromResult(s_refreshRequiredToken));
        _refresh.GetTokenAsync().GetAwaiter().GetResult();
    }

    [Benchmark]
    public ValueTask<OAuthBearerToken> CachedToken()
    {
        return _cached.GetTokenAsync();
    }

    [Benchmark]
    public ValueTask<OAuthBearerToken> SynchronousRefresh()
    {
        return _refresh.GetTokenAsync();
    }
}
