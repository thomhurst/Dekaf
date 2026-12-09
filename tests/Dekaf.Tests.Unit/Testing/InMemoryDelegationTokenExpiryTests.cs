using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryDelegationTokenExpiryTests : IAsyncDisposable
{
    private static readonly TimeSpan s_lifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan s_period = TimeSpan.FromMinutes(5);

    private readonly ManualTimeProvider _time = new();
    private readonly InMemoryAdminClient _admin;

    public InMemoryDelegationTokenExpiryTests()
    {
        _admin = new InMemoryAdminClient(new InMemoryKafkaCluster
        {
            DelegationTokenTimeProvider = _time
        });
    }

    public ValueTask DisposeAsync()
    {
        return _admin.DisposeAsync();
    }

    [Test]
    public async Task ExpireWithoutPeriod_DeletesOnlyThatToken()
    {
        DelegationToken token = await _admin.CreateDelegationTokenAsync(maxLifetime: s_lifetime);
        DelegationToken other = await _admin.CreateDelegationTokenAsync(maxLifetime: s_lifetime);

        DateTimeOffset expiry = await _admin.ExpireDelegationTokenAsync(token.Hmac);

        await Assert.That(expiry).IsEqualTo(_time.GetUtcNow());
        IReadOnlyList<DelegationToken> described = await _admin.DescribeDelegationTokensAsync();
        await Assert.That(described.Single().TokenId).IsEqualTo(other.TokenId);
        await AssertRenewAndExpireFailAsync(token, ErrorCode.DelegationTokenNotFound);
        await AssertFailsAsync(() => _admin.ExpireDelegationTokenAsync(token.Hmac), ErrorCode.DelegationTokenNotFound);
    }

    [Test]
    public async Task ExpireWithZeroPeriod_KeepsTokenListedButExpired()
    {
        DelegationToken token = await _admin.CreateDelegationTokenAsync(maxLifetime: s_lifetime);

        DateTimeOffset expiry = await _admin.ExpireDelegationTokenAsync(token.Hmac, TimeSpan.Zero);

        // The clock does not move, so the token has expired as soon as the call returns.
        await AssertRenewAndExpireFailAsync(token, ErrorCode.DelegationTokenExpired);
        IReadOnlyList<DelegationToken> described = await _admin.DescribeDelegationTokensAsync();
        await Assert.That(described.Single().ExpiryTimestamp).IsEqualTo(expiry);
    }

    [Test]
    public async Task ExpireWithPeriod_TokenCanBeRenewedUntilThePeriodEnds()
    {
        DelegationToken token = await _admin.CreateDelegationTokenAsync(maxLifetime: s_lifetime);
        await _admin.ExpireDelegationTokenAsync(token.Hmac, s_period);

        _time.Advance(s_period - TimeSpan.FromMilliseconds(1));
        DateTimeOffset renewed = await _admin.RenewDelegationTokenAsync(token.Hmac, s_period);
        await Assert.That(renewed).IsEqualTo(_time.GetUtcNow() + s_period);

        _time.Advance(s_period);
        await AssertRenewAndExpireFailAsync(token, ErrorCode.DelegationTokenExpired);
    }

    [Test]
    public async Task LifetimePasses_TokenIsExpiredAndCanStillBeDeleted()
    {
        DelegationToken token = await _admin.CreateDelegationTokenAsync(maxLifetime: s_lifetime);

        _time.Advance(s_lifetime);

        await AssertRenewAndExpireFailAsync(token, ErrorCode.DelegationTokenExpired);
        await Assert.That((await _admin.DescribeDelegationTokensAsync()).Count).IsEqualTo(1);

        await _admin.ExpireDelegationTokenAsync(token.Hmac);
        await Assert.That(await _admin.DescribeDelegationTokensAsync()).IsEmpty();
    }

    [Test]
    public async Task ZeroLifetimeAndRenewPeriod_UseTheDefault()
    {
        DelegationToken token = await _admin.CreateDelegationTokenAsync(maxLifetime: TimeSpan.Zero);
        await Assert.That(token.MaxTimestamp).IsGreaterThan(_time.GetUtcNow());

        await _admin.ExpireDelegationTokenAsync(token.Hmac, s_period);
        DateTimeOffset renewed = await _admin.RenewDelegationTokenAsync(token.Hmac, TimeSpan.Zero);

        await Assert.That(renewed).IsEqualTo(token.MaxTimestamp);
    }

    [Test]
    public async Task NegativePeriod_IsRejectedAndKeepsTheToken()
    {
        DelegationToken token = await _admin.CreateDelegationTokenAsync(maxLifetime: s_lifetime);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await _admin.ExpireDelegationTokenAsync(token.Hmac, TimeSpan.FromMilliseconds(-1)));

        await Assert.That((await _admin.DescribeDelegationTokensAsync()).Count).IsEqualTo(1);
    }

    private async Task AssertRenewAndExpireFailAsync(DelegationToken token, ErrorCode expected)
    {
        await AssertFailsAsync(() => _admin.RenewDelegationTokenAsync(token.Hmac, s_period), expected);
        await AssertFailsAsync(() => _admin.ExpireDelegationTokenAsync(token.Hmac, s_period), expected);
        await AssertFailsAsync(() => _admin.ExpireDelegationTokenAsync(token.Hmac, TimeSpan.Zero), expected);
    }

    private static async Task AssertFailsAsync(Func<ValueTask<DateTimeOffset>> call, ErrorCode expected)
    {
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () => await call());
        await Assert.That(exception!.ErrorCode).IsEqualTo(expected);
    }
}
