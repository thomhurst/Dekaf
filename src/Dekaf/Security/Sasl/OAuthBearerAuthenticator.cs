using System.Text;
using Dekaf.Errors;

namespace Dekaf.Security.Sasl;

/// <summary>
/// SASL OAUTHBEARER mechanism authenticator.
/// Implements RFC 7628 - A Set of Simple Authentication and Security Layer (SASL) Mechanisms for OAuth.
/// </summary>
public sealed class OAuthBearerAuthenticator : ISaslAuthenticator
{
    private readonly Func<CancellationToken, ValueTask<OAuthBearerToken>> _tokenProvider;
    private readonly object _tokenLock = new();
    private OAuthBearerToken? _currentToken;
    private bool _refreshInProgress;
    private TaskCompletionSource<bool>? _refreshWaiters;
    private bool _complete;

    /// <summary>
    /// Creates a new OAUTHBEARER authenticator with a static token.
    /// </summary>
    /// <param name="token">The OAuth bearer token to use.</param>
    public OAuthBearerAuthenticator(OAuthBearerToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        _currentToken = token;
        _tokenProvider = _ => new ValueTask<OAuthBearerToken>(token);
    }

    /// <summary>
    /// Creates a new OAUTHBEARER authenticator with a token provider for dynamic token retrieval.
    /// </summary>
    /// <param name="tokenProvider">The function that provides OAuth tokens on demand.</param>
    public OAuthBearerAuthenticator(Func<CancellationToken, ValueTask<OAuthBearerToken>> tokenProvider)
    {
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
    }

    /// <inheritdoc />
    public string MechanismName => "OAUTHBEARER";

    /// <inheritdoc />
    public bool IsComplete => _complete;

    /// <summary>
    /// Gets the current token, fetching a new one if needed.
    /// </summary>
    /// <remarks>
    /// Refreshes are serialized per authenticator. Waiting callers recheck the cache after
    /// the active refresh completes. Cancelling a waiter does not cancel the active provider;
    /// the caller performing the refresh supplies its cancellation token to the provider.
    /// A failed or cancelled refresh releases waiting callers to retry with their own tokens.
    /// </remarks>
    public ValueTask<OAuthBearerToken> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        OAuthBearerToken? cachedToken = Volatile.Read(ref _currentToken);
        return cachedToken is not null && !cachedToken.IsExpired(bufferSeconds: 60)
            ? new ValueTask<OAuthBearerToken>(cachedToken)
            : RefreshTokenAsync(cachedToken, cancellationToken);
    }

    private ValueTask<OAuthBearerToken> RefreshTokenAsync(OAuthBearerToken? observedToken, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<OAuthBearerToken>(Task.FromCanceled<OAuthBearerToken>(cancellationToken));
        }

        Task? refreshCompleted = null;
        lock (_tokenLock)
        {
            OAuthBearerToken? cachedToken = _currentToken;
            // Only a replacement token can invalidate the caller's expired-cache observation.
            if (!ReferenceEquals(cachedToken, observedToken) && cachedToken is not null && !cachedToken.IsExpired(bufferSeconds: 60))
            {
                return new ValueTask<OAuthBearerToken>(cachedToken);
            }

            if (_refreshInProgress)
            {
                refreshCompleted = (_refreshWaiters ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            else
            {
                _refreshInProgress = true;
            }
        }

        if (refreshCompleted is not null)
        {
            return WaitForRefreshAsync(refreshCompleted, cancellationToken);
        }

        // Invoke user code outside the lock; only genuinely overlapping callers need a signal.
        try
        {
            ValueTask<OAuthBearerToken> pendingToken = _tokenProvider(cancellationToken);
            if (pendingToken.IsCompletedSuccessfully)
            {
                OAuthBearerToken token = pendingToken.GetAwaiter().GetResult();
                CompleteRefresh(token);
                return new ValueTask<OAuthBearerToken>(token);
            }

            return AwaitTokenAsync(pendingToken);
        }
        catch (Exception exception)
        {
            // Await preserves cancellation semantics for a provider that throws synchronously.
            return AwaitTokenAsync(new ValueTask<OAuthBearerToken>(Task.FromException<OAuthBearerToken>(exception)));
        }
    }

    private async ValueTask<OAuthBearerToken> AwaitTokenAsync(ValueTask<OAuthBearerToken> pendingToken)
    {
        OAuthBearerToken? token = null;
        try
        {
            token = await pendingToken.ConfigureAwait(false);
            return token;
        }
        finally
        {
            CompleteRefresh(token);
        }
    }

    private async ValueTask<OAuthBearerToken> WaitForRefreshAsync(Task refreshCompleted, CancellationToken cancellationToken)
    {
        await refreshCompleted.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await GetTokenAsync(cancellationToken).ConfigureAwait(false);
    }

    private void CompleteRefresh(OAuthBearerToken? token)
    {
        TaskCompletionSource<bool>? waiters;
        lock (_tokenLock)
        {
            if (token is not null)
            {
                Volatile.Write(ref _currentToken, token);
            }

            _refreshInProgress = false;
            waiters = _refreshWaiters;
            _refreshWaiters = null;
        }

        waiters?.TrySetResult(true);
    }

    /// <summary>
    /// Drops the token the broker rejected from the cache of the built-in
    /// <see cref="OAuthBearerTokenProvider"/> that supplied it, so the next attempt fetches a new one.
    /// Tokens from any other source are left alone.
    /// </summary>
    internal void InvalidateRejectedToken()
    {
        if (_tokenProvider.Target is OAuthBearerTokenProvider provider
            && Volatile.Read(ref _currentToken) is { } token)
        {
            provider.InvalidateToken(token);
        }
    }

    /// <inheritdoc />
    public byte[] GetInitialResponse()
    {
        OAuthBearerToken token;
        lock (_tokenLock)
        {
            // For synchronous interface, we need to have the token already
            // The async path should have called GetTokenAsync first
            if (_currentToken is null)
            {
                throw new InvalidOperationException(
                    "Token not available. Call GetTokenAsync before authentication for dynamic token providers.");
            }

            token = _currentToken;
        }

        if (token.IsExpired())
        {
            throw new AuthenticationException("OAuth token has expired");
        }

        // OAUTHBEARER initial client response format (RFC 7628):
        //   client-resp = gs2-header kvsep *kvpair kvsep
        //   kvpair      = key "=" value kvsep      (note: each kvpair carries its own trailing kvsep)
        //   gs2-header  = "n,,"                     (no channel binding, no authzid)
        //   kvsep       = 0x01 (ASCII SOH)
        //
        // With only the required auth pair this yields:
        //   n,,\x01auth=Bearer <token>\x01\x01
        // The final \x01 is the empty kvsep that terminates the (possibly extended) kvpair list.
        //
        // With extensions:
        //   n,,\x01auth=Bearer <token>\x01ext1=val1\x01ext2=val2\x01\x01

        var builder = new StringBuilder();

        // GS2 header: "n,," means no channel binding and no authorization identity
        builder.Append("n,,");

        // SOH separating the GS2 header from the key/value pairs
        builder.Append('\x01');

        // Authorization key/value pair, terminated by its own SOH
        builder.Append("auth=Bearer ");
        builder.Append(token.TokenValue);
        builder.Append('\x01');

        // Extension key/value pairs, each terminated by SOH
        if (token.Extensions is { Count: > 0 })
        {
            foreach ((string? key, string? value) in token.Extensions)
            {
                builder.Append(key);
                builder.Append('=');
                builder.Append(value);
                builder.Append('\x01');
            }
        }

        // Final SOH terminating the kvpair list (the trailing kvsep in client-resp)
        builder.Append('\x01');

        // Note: do NOT mark complete here. OAUTHBEARER is a single round trip, but the client
        // is only authenticated once the server accepts the response. On failure the server
        // replies with a JSON error challenge (RFC 7628), which EvaluateChallenge must observe;
        // completing here would cause the caller to stop before reading that challenge.
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    /// <inheritdoc />
    public byte[]? EvaluateChallenge(byte[] challenge)
    {
        // Successful OAUTHBEARER authentication has no further challenge data.
        // RFC 7628 errors use JSON, but malformed or unexpected nonempty replies must also fail.
        if (challenge.Length > 0)
        {
            string errorResponse = Encoding.UTF8.GetString(challenge);
            throw new AuthenticationException($"OAUTHBEARER authentication failed: {errorResponse}");
        }

        _complete = true;
        return null;
    }
}
