using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dekaf.Errors;

namespace Dekaf.Security.Sasl;

/// <summary>
/// OAuth 2.0 token provider that fetches tokens from a token endpoint.
/// </summary>
public sealed class OAuthBearerTokenProvider : IDisposable
{
    private static readonly TimeSpan s_pooledConnectionLifetime = TimeSpan.FromMinutes(2);
    private static readonly string[] s_tokenResponsePrincipalClaims = ["sub", "client_id", "object_id", "oid"];
    private static readonly string[] s_jwtPrincipalClaims = ["sub", "azp", "client_id", "appid", "oid"];

    private readonly OAuthBearerConfig _config;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private OAuthBearerToken? _cachedToken;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    /// <summary>
    /// Creates a new token provider with the specified configuration.
    /// </summary>
    /// <param name="config">The OAuth configuration.</param>
    public OAuthBearerTokenProvider(OAuthBearerConfig config)
        : this(config, CreateDefaultHttpClient(config), ownsHttpClient: true)
    {
    }

    /// <summary>
    /// Creates a new token provider with the specified configuration and HTTP client.
    /// </summary>
    /// <param name="config">The OAuth configuration.</param>
    /// <param name="httpClient">The HTTP client to use for token requests.</param>
    public OAuthBearerTokenProvider(OAuthBearerConfig config, HttpClient httpClient)
        : this(config, httpClient, ownsHttpClient: false)
    {
    }

    internal static HttpMessageHandler CreateHttpHandler(bool useProxy = true)
    {
#if NETSTANDARD2_0
        var handlerType = Type.GetType("System.Net.Http.SocketsHttpHandler, System.Net.Http");
        if (handlerType is not null && Activator.CreateInstance(handlerType) is HttpMessageHandler handler)
        {
            System.Reflection.PropertyInfo lifetimeProperty = handlerType.GetProperty("PooledConnectionLifetime");
            if (lifetimeProperty is not null && lifetimeProperty.CanWrite)
            {
                lifetimeProperty.SetValue(handler, s_pooledConnectionLifetime);
                System.Reflection.PropertyInfo useProxyProperty = handlerType.GetProperty("UseProxy");
                if (useProxyProperty is not null && useProxyProperty.CanWrite)
                {
                    useProxyProperty.SetValue(handler, useProxy);
                }

                return handler;
            }

            handler.Dispose();
        }

        return new HttpClientHandler { UseProxy = useProxy };
#else
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = s_pooledConnectionLifetime,
            UseProxy = useProxy
        };
#endif
    }

    private OAuthBearerTokenProvider(OAuthBearerConfig config, HttpClient httpClient, bool ownsHttpClient)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
    }

    private static HttpClient CreateDefaultHttpClient(OAuthBearerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        bool useProxy = config.GrantType != OAuthBearerGrantType.AzureImds;
        return new HttpClient(CreateHttpHandler(useProxy), disposeHandler: true);
    }

    /// <summary>
    /// Gets a valid OAuth token, fetching a new one if the cached token is expired or about to expire.
    /// </summary>
    /// <remarks>
    /// If the refresh fails temporarily, the cached token is returned until it expires, and the next
    /// call tries to refresh again.
    /// </remarks>
    public async ValueTask<OAuthBearerToken> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        // Fast path: return cached token if still valid
        if (_cachedToken is not null && !_cachedToken.IsExpired(_config.TokenRefreshBufferSeconds))
        {
            return _cachedToken;
        }

        // Slow path: fetch new token with synchronization
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring lock
            if (_cachedToken is not null && !_cachedToken.IsExpired(_config.TokenRefreshBufferSeconds))
            {
                return _cachedToken;
            }

            _cachedToken = await FetchTokenAsync(cancellationToken).ConfigureAwait(false);
            return _cachedToken;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && IsTemporaryRefreshFailure(exception)
            && _cachedToken is not null
            && !_cachedToken.IsExpired())
        {
            return _cachedToken;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    // HttpClient reports its own timeout as a cancellation. The caller's cancellation is excluded
    // before this check. A temporary HTTP status is a retriable AuthenticationException.
    private static bool IsTemporaryRefreshFailure(Exception exception)
    {
        return exception is HttpRequestException
            or OperationCanceledException
            or AuthenticationException { IsRetriable: true };
    }

    private async Task<OAuthBearerToken> FetchTokenAsync(CancellationToken cancellationToken)
    {
        return _config.GrantType == OAuthBearerGrantType.AzureImds
            ? await FetchAzureImdsTokenAsync(cancellationToken).ConfigureAwait(false)
            : await FetchOAuthTokenEndpointAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<OAuthBearerToken> FetchOAuthTokenEndpointAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, string> requestBody = BuildTokenRequestBody();

        using var request = new HttpRequestMessage(HttpMethod.Post, _config.TokenEndpointUrl)
        {
            Content = new FormUrlEncodedContent(requestBody)
        };

        // If client secret is provided, use HTTP Basic authentication
        if (_config.ClientAssertion is null
            && _config.ClientSecret is { } clientSecret
            // Preserve the legacy "empty means absent" behavior unless encoding is opted in.
            && (clientSecret.Length > 0 || _config.UrlEncodeHeaderCredentials))
        {
            string clientId = _config.ClientId;
            if (_config.UrlEncodeHeaderCredentials)
            {
                clientId = FormUrlEncode(clientId);
                clientSecret = FormUrlEncode(clientSecret);
            }

            string credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        string responseContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateTokenRequestException("OAuth", response.StatusCode, responseContent);
        }

        return ParseTokenResponse(responseContent);
    }

    private static AuthenticationException CreateTokenRequestException(
        string source,
        HttpStatusCode statusCode,
        string responseContent)
    {
        string message = $"{source} token request failed with status {statusCode}: {responseContent}";

        return IsTemporaryFailure(statusCode)
            ? AuthenticationException.FromTemporaryTokenEndpointFailure(message)
            : new AuthenticationException(message);
    }

    // Request timeout, too many requests, and server errors. Any other status, such as 400
    // invalid_client or 401, needs a configuration change. HttpStatusCode.TooManyRequests does
    // not exist on netstandard2.0.
    private static bool IsTemporaryFailure(HttpStatusCode statusCode)
    {
        return (int)statusCode is 408 or 429 or (>= 500 and <= 599);
    }

    private static string FormUrlEncode(string value)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        const string Hex = "0123456789ABCDEF";
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        var encoded = new StringBuilder(bytes.Length);
        foreach (byte valueByte in bytes)
        {
            if (valueByte is >= (byte)'a' and <= (byte)'z'
                or >= (byte)'A' and <= (byte)'Z'
                or >= (byte)'0' and <= (byte)'9'
                or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'*')
            {
                encoded.Append((char)valueByte);
            }
            else if (valueByte == (byte)' ')
            {
                encoded.Append('+');
            }
            else
            {
                encoded.Append('%');
                encoded.Append(Hex[valueByte >> 4]);
                encoded.Append(Hex[valueByte & 0x0F]);
            }
        }

        return encoded.ToString();
    }

    private async Task<OAuthBearerToken> FetchAzureImdsTokenAsync(CancellationToken cancellationToken)
    {
        OAuthBearerAzureImdsOptions options = _config.AzureImds
            ?? throw new InvalidOperationException("Azure IMDS OAuth grant requires AzureImds options");

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildAzureImdsTokenUri(options));
        request.Headers.TryAddWithoutValidation("Metadata", "true");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string responseContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateTokenRequestException("Azure IMDS", response.StatusCode, responseContent);
        }

        return ParseTokenResponse(responseContent);
    }

    private static Uri BuildAzureImdsTokenUri(OAuthBearerAzureImdsOptions options)
    {
        string endpoint = options.TokenEndpoint;
        string separator = endpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        StringBuilder uri = new StringBuilder(endpoint)
            .Append(separator)
            .Append("api-version=").Append(Uri.EscapeDataString(options.ApiVersion))
            .Append("&resource=").Append(Uri.EscapeDataString(options.Resource));

        if (!string.IsNullOrWhiteSpace(options.ClientId))
        {
            uri.Append("&client_id=").Append(Uri.EscapeDataString(options.ClientId!));
        }

        return new Uri(uri.ToString(), UriKind.Absolute);
    }

    private Dictionary<string, string> BuildTokenRequestBody()
    {
        if (_config.ClientAssertion is not null)
        {
            OAuthBearerClientAssertionOptions.ValidateAdditionalParameters(
                _config.AdditionalParameters);
        }

        Dictionary<string, string> body = _config.GrantType switch
        {
            OAuthBearerGrantType.ClientCredentials => BuildClientCredentialsTokenRequestBody(),
            OAuthBearerGrantType.JwtBearer => BuildJwtBearerTokenRequestBody(),
            _ => throw new InvalidOperationException($"Unsupported OAuth bearer grant type: {_config.GrantType}")
        };

        string? scope = _config.Scope;
        if (!string.IsNullOrEmpty(scope))
        {
            body["scope"] = scope!;
        }

        if (_config.AdditionalParameters is not null)
        {
            foreach ((string? key, string? value) in _config.AdditionalParameters)
            {
                body[key] = value;
            }
        }

        return body;
    }

    private Dictionary<string, string> BuildClientCredentialsTokenRequestBody()
    {
        var body = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = _config.ClientId
        };

        if (_config.ClientAssertion is not null)
        {
            body["client_assertion_type"] =
                "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            body["client_assertion"] = OAuthBearerJwtAssertion.Create(
                _config.ClientId,
                _config.ClientAssertion,
                DateTimeOffset.UtcNow);
        }

        return body;
    }

    private Dictionary<string, string> BuildJwtBearerTokenRequestBody()
    {
        if (_config.JwtBearer is null)
        {
            throw new InvalidOperationException("JWT-bearer OAuth grant requires JwtBearer options");
        }

        return new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["client_id"] = _config.ClientId,
            ["assertion"] = OAuthBearerJwtAssertion.Create(_config, DateTimeOffset.UtcNow)
        };
    }

    private static OAuthBearerToken ParseTokenResponse(string responseContent)
    {
        using var document = JsonDocument.Parse(responseContent);
        JsonElement root = document.RootElement;

        if (!root.TryGetProperty("access_token", out JsonElement accessTokenElement))
        {
            throw new AuthenticationException("OAuth token response missing 'access_token' field");
        }

        string accessToken = accessTokenElement.GetString()
            ?? throw new AuthenticationException("OAuth token response 'access_token' is null");

        // Calculate expiration
        DateTimeOffset expiration;
        if (root.TryGetProperty("expires_in", out JsonElement expiresInElement)
            && TryGetExpiresInSeconds(expiresInElement, out int expiresIn))
        {
            expiration = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
        }
        else
        {
            // Default to 1 hour if not specified
            expiration = DateTimeOffset.UtcNow.AddHours(1);
        }

        // Try to extract principal name from various claims
        string principalName = ExtractPrincipalName(accessToken, root);

        return new OAuthBearerToken
        {
            TokenValue = accessToken,
            Expiration = expiration,
            PrincipalName = principalName
        };
    }

    private static bool TryGetExpiresInSeconds(JsonElement expiresInElement, out int expiresIn)
    {
        decimal seconds = 0;
        bool parsed = expiresInElement.ValueKind switch
        {
            JsonValueKind.Number => expiresInElement.TryGetDecimal(out seconds),
            JsonValueKind.String => decimal.TryParse(
                expiresInElement.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out seconds),
            _ => false
        };

        seconds = decimal.Floor(seconds);
        if (!parsed || seconds is < int.MinValue or > int.MaxValue)
        {
            expiresIn = 0;
            return false;
        }

        expiresIn = (int)seconds;
        return true;
    }

    private static bool TryGetPrincipalName(JsonElement claims, string[] claimNames, out string principalName)
    {
        foreach (string claimName in claimNames)
        {
            if (claims.TryGetProperty(claimName, out JsonElement claim)
                && claim.ValueKind == JsonValueKind.String
                && claim.GetString() is { Length: > 0 } value)
            {
                principalName = value;
                return true;
            }
        }

        principalName = string.Empty;
        return false;
    }

    private static string ExtractPrincipalName(string accessToken, JsonElement tokenResponse)
    {
        // First, try to get from token response (some providers include it)
        if (TryGetPrincipalName(tokenResponse, s_tokenResponsePrincipalClaims, out string principalName))
        {
            return principalName;
        }

        // Try to decode JWT and extract subject claim
        string[] parts = accessToken.Split('.');
        if (parts.Length == 3)
        {
            try
            {
                // Decode the payload (second part)
                string payload = parts[1];

                // Add padding if needed
                int paddingNeeded = payload.Length % 4;
                if (paddingNeeded > 0)
                {
                    payload += new string('=', 4 - paddingNeeded);
                }

                // Convert from base64url to base64
                payload = payload.Replace('-', '+').Replace('_', '/');

                byte[] payloadBytes = Convert.FromBase64String(payload);
                using var payloadDoc = JsonDocument.Parse(payloadBytes);
                JsonElement payloadRoot = payloadDoc.RootElement;

                // Try 'sub' claim first, then 'azp' (authorized party), then 'client_id'
                if (TryGetPrincipalName(payloadRoot, s_jwtPrincipalClaims, out principalName))
                {
                    return principalName;
                }
            }
            catch
            {
                // JWT parsing failed, fall through to default
            }
        }

        // Default to "unknown" if we can't determine the principal
        return "unknown";
    }

    /// <summary>
    /// Disposes the token provider and its resources.
    /// </summary>
    public void Dispose()
    {
        _refreshLock.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
