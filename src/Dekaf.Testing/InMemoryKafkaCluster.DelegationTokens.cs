using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private readonly Dictionary<string, DelegationToken> _delegationTokens = new(StringComparer.Ordinal);

    internal void AddDelegationToken(DelegationToken token)
    {
        lock (_gate)
        {
            _delegationTokens[DelegationTokenKey(token.Hmac)] = CloneDelegationToken(token);
        }
    }

    internal IReadOnlyList<DelegationToken> DescribeDelegationTokens(HashSet<DelegationTokenPrincipal>? owners)
    {
        lock (_gate)
        {
            return _delegationTokens.Values
                .Where(token => owners is null || owners.Contains(token.Owner))
                .Select(static token => CloneDelegationToken(token))
                .ToArray();
        }
    }

    internal DateTimeOffset UpdateDelegationTokenExpiry(byte[] hmac, TimeSpan period)
    {
        string key = DelegationTokenKey(hmac);
        lock (_gate)
        {
            if (!_delegationTokens.TryGetValue(key, out DelegationToken? token))
            {
                throw KafkaException.FromErrorCode(
                    ErrorCode.DelegationTokenNotFound,
                    "Delegation token was not found.");
            }

            DateTimeOffset expiry = DateTimeOffset.UtcNow + period;
            if (expiry > token.MaxTimestamp)
            {
                expiry = token.MaxTimestamp;
            }

            _delegationTokens[key] = CloneDelegationToken(token, expiry);
            return expiry;
        }
    }

    private static string DelegationTokenKey(byte[] hmac)
    {
        return Convert.ToBase64String(hmac);
    }

    private static DelegationToken CloneDelegationToken(
        DelegationToken token,
        DateTimeOffset? expiryTimestamp = null)
    {
        return new DelegationToken
        {
            Owner = token.Owner,
            TokenRequester = token.TokenRequester,
            IssueTimestamp = token.IssueTimestamp,
            ExpiryTimestamp = expiryTimestamp ?? token.ExpiryTimestamp,
            MaxTimestamp = token.MaxTimestamp,
            TokenId = token.TokenId,
            Hmac = token.Hmac.ToArray(),
            Renewers = token.Renewers.ToArray()
        };
    }
}
