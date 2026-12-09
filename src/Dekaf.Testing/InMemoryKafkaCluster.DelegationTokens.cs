using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    // Clock for the issue and expiry times of delegation tokens.
    internal TimeProvider DelegationTokenTimeProvider = TimeProvider.System;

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
                throw DelegationTokenNotFound();
            }

            // A broker still accepts the token in the millisecond in which it expires. Here it has
            // expired at that time, so a call right after an expiry with TimeSpan.Zero always fails.
            DateTimeOffset now = DelegationTokenTimeProvider.GetUtcNow();
            if (token.ExpiryTimestamp <= now)
            {
                throw KafkaException.FromErrorCode(
                    ErrorCode.DelegationTokenExpired,
                    "Delegation token has expired.");
            }

            DateTimeOffset expiry = now + period;
            if (expiry > token.MaxTimestamp)
            {
                expiry = token.MaxTimestamp;
            }

            _delegationTokens[key] = CloneDelegationToken(token, expiry);
            return expiry;
        }
    }

    // A broker deletes the token when the request has no period, even if it has already expired.
    internal DateTimeOffset DeleteDelegationToken(byte[] hmac)
    {
        string key = DelegationTokenKey(hmac);
        lock (_gate)
        {
            if (!_delegationTokens.Remove(key))
            {
                throw DelegationTokenNotFound();
            }

            return DelegationTokenTimeProvider.GetUtcNow();
        }
    }

    private static KafkaException DelegationTokenNotFound()
    {
        return KafkaException.FromErrorCode(
            ErrorCode.DelegationTokenNotFound,
            "Delegation token was not found.");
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
