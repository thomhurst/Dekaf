using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Dekaf.Errors;

namespace Dekaf.Security.Sasl;

/// <summary>
/// Default AWS credentials provider for AWS_MSK_IAM authentication.
/// </summary>
public sealed class AwsMskIamDefaultCredentialsProvider : IAwsCredentialsProvider
{
    private static readonly HttpClient s_sharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(2)
    };

    // Expiring credentials refresh this long before they expire. Credentials without an expiration
    // (environment variables, shared profiles) are re-resolved after this long, so rotated keys and
    // session tokens are picked up without restarting the client.
    internal static readonly TimeSpan CacheRefreshInterval = TimeSpan.FromMinutes(5);

    private static readonly CredentialSource[] s_defaultSources =
    [
        CredentialSource.Environment,
        CredentialSource.WebIdentity,
        CredentialSource.Profile,
        CredentialSource.Container,
        CredentialSource.InstanceMetadata
    ];

    private readonly HttpClient _httpClient;
    private readonly string? _profileName;
    private readonly string? _region;
    private readonly string _webIdentitySessionName = "dekaf-" + Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly string? _userProfileDirectory;
    private CachedCredentials? _cachedCredentials;

    // Guarded by _refreshLock. Instance metadata is tried without any configuration, so only an earlier answer
    // tells a temporary connection failure from a computer outside AWS.
    private bool _instanceMetadataAnswered;

    /// <summary>
    /// Creates the default AWS credentials provider.
    /// </summary>
    /// <param name="profileName">
    /// Shared AWS profile that supplies the credentials. When set, no other credential source is used, and a missing
    /// profile is an error. When null or blank, the default credential chain is used.
    /// </param>
    /// <param name="region">AWS region of the STS endpoint used for web identity credentials.</param>
    public AwsMskIamDefaultCredentialsProvider(string? profileName = null, string? region = null)
        : this(s_sharedHttpClient, profileName, region)
    {
    }

    internal AwsMskIamDefaultCredentialsProvider(
        HttpClient httpClient,
        string? profileName = null,
        string? region = null,
        Func<DateTimeOffset>? utcNow = null,
        string? userProfileDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        _httpClient = httpClient;
        _profileName = string.IsNullOrWhiteSpace(profileName) ? null : profileName;
        _region = region;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _userProfileDirectory = userProfileDirectory;
    }

    /// <inheritdoc />
    public async ValueTask<AwsCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
    {
        CachedCredentials? cached = _cachedCredentials;
        if (cached is not null && _utcNow() < cached.RefreshAt)
        {
            return cached.Credentials;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cached = _cachedCredentials;
            DateTimeOffset now = _utcNow();
            if (cached is not null && now < cached.RefreshAt)
            {
                return cached.Credentials;
            }

            CachedCredentials resolved = _profileName is null
                ? await ResolveDefaultChainAsync(cached, now, cancellationToken).ConfigureAwait(false)
                : ResolveConfiguredProfile(_profileName, now);
            _cachedCredentials = resolved;
            return resolved.Credentials;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private CachedCredentials ResolveConfiguredProfile(string profileName, DateTimeOffset now)
    {
        AwsCredentials credentials = TryGetProfileCredentials(profileName)
            ?? throw new InvalidOperationException(
                $"Unable to resolve AWS credentials for AWS_MSK_IAM. The configured AWS profile '{profileName}' was not found or has no access key in the shared AWS credentials and config files.");

        return new CachedCredentials(credentials, CredentialSource.Profile, now);
    }

    private async Task<CachedCredentials> ResolveDefaultChainAsync(
        CachedCredentials? cached,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Exception? temporaryFailure = null;
        CredentialSource failedSource = default;

        foreach (CredentialSource source in s_defaultSources)
        {
            try
            {
                AwsCredentials? credentials = await TryGetCredentialsAsync(source, cancellationToken).ConfigureAwait(false);
                if (credentials is not null)
                {
                    return new CachedCredentials(credentials, source, now);
                }
            }
            catch (Exception exception) when (exception is HttpRequestException ||
                (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A later source can belong to a different IAM identity, so a temporary failure of the source in use
                // must not continue the search. The unchanged refresh time makes the next call try again.
                if (cached?.Source == source)
                {
                    // Read the clock again: the failed request may have outlasted the credentials.
                    return cached.Credentials.Expiration is not { } expiration || _utcNow() < expiration
                        ? cached
                        : throw AuthenticationException.FromTemporaryAwsCredentialsFailure(
                            $"Unable to renew expired AWS credentials for AWS_MSK_IAM. The request to {GetDisplayName(source)} failed temporarily.",
                            exception);
                }

                // Report the first failed source: it has the highest priority.
                if (temporaryFailure is null &&
                    (source != CredentialSource.InstanceMetadata || _instanceMetadataAnswered))
                {
                    temporaryFailure = exception;
                    failedSource = source;
                }
            }
        }

        if (temporaryFailure is not null)
        {
            throw AuthenticationException.FromTemporaryAwsCredentialsFailure(
                $"Unable to resolve AWS credentials for AWS_MSK_IAM. The request to {GetDisplayName(failedSource)} failed temporarily, and no other source supplied credentials.",
                temporaryFailure);
        }

        throw new InvalidOperationException(
            "Unable to resolve AWS credentials for AWS_MSK_IAM. Checked environment variables, web identity, shared AWS profiles, ECS credentials, and EC2 instance metadata.");
    }

    /// <summary>
    /// Returns null when the source is not configured or rejects the request. Throws <see cref="HttpRequestException"/>
    /// or <see cref="TaskCanceledException"/> when it fails temporarily.
    /// </summary>
    private async Task<AwsCredentials?> TryGetCredentialsAsync(CredentialSource source, CancellationToken cancellationToken)
    {
        return source switch
        {
            CredentialSource.Environment => TryGetEnvironmentCredentials(),
            CredentialSource.WebIdentity => await TryGetWebIdentityCredentialsAsync(cancellationToken).ConfigureAwait(false),
            CredentialSource.Profile => TryGetProfileCredentials(Environment.GetEnvironmentVariable("AWS_PROFILE") ?? "default"),
            CredentialSource.Container => await TryGetContainerCredentialsAsync(cancellationToken).ConfigureAwait(false),
            CredentialSource.InstanceMetadata => await TryGetInstanceMetadataCredentialsAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
        };
    }

    private static string GetDisplayName(CredentialSource source)
    {
        return source switch
        {
            CredentialSource.WebIdentity => "AWS STS for web identity credentials",
            CredentialSource.Container => "the container credentials endpoint",
            CredentialSource.InstanceMetadata => "EC2 instance metadata",
            _ => source.ToString()
        };
    }

    private enum CredentialSource
    {
        Environment,
        WebIdentity,
        Profile,
        Container,
        InstanceMetadata
    }

    private sealed class CachedCredentials(AwsCredentials credentials, CredentialSource source, DateTimeOffset resolvedAt)
    {
        public AwsCredentials Credentials
        {
            get;
        } = credentials;

        public CredentialSource Source
        {
            get;
        } = source;

        public DateTimeOffset RefreshAt
        {
            get;
        } = credentials.Expiration is { } expiration
            ? expiration - CacheRefreshInterval
            : resolvedAt + CacheRefreshInterval;
    }

    private static AwsCredentials? TryGetEnvironmentCredentials()
    {
        string? accessKeyId = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
        string? secretAccessKey = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");

        if (string.IsNullOrWhiteSpace(accessKeyId) || string.IsNullOrWhiteSpace(secretAccessKey))
        {
            return null;
        }

        return new AwsCredentials(
            accessKeyId,
            secretAccessKey,
            Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN"));
    }

    private async Task<AwsCredentials?> TryGetWebIdentityCredentialsAsync(CancellationToken cancellationToken)
    {
        string? roleArn = Environment.GetEnvironmentVariable("AWS_ROLE_ARN");
        string? tokenFile = Environment.GetEnvironmentVariable("AWS_WEB_IDENTITY_TOKEN_FILE");

        if (string.IsNullOrWhiteSpace(roleArn) || string.IsNullOrWhiteSpace(tokenFile) || !File.Exists(tokenFile))
        {
            return null;
        }

        string webIdentityToken = await File.ReadAllTextAsync(tokenFile, cancellationToken).ConfigureAwait(false);
        string sessionName = Environment.GetEnvironmentVariable("AWS_ROLE_SESSION_NAME") ?? _webIdentitySessionName;
        Uri endpoint = BuildStsEndpoint(ResolveStsRegion());

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Action"] = "AssumeRoleWithWebIdentity",
                ["Version"] = "2011-06-15",
                ["RoleArn"] = roleArn,
                ["RoleSessionName"] = sessionName,
                ["WebIdentityToken"] = webIdentityToken,
                ["DurationSeconds"] = "3600"
            })
        };

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest && IsRetriableStsError(xml))
        {
            throw new HttpRequestException("AWS STS returned a retriable error with HTTP status 400.");
        }

        if (!IsSuccessOrThrowIfTemporary(response))
        {
            return null;
        }

        var document = XDocument.Parse(xml);
        XElement? credentials = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Credentials");
        if (credentials is null)
        {
            throw new InvalidOperationException("STS AssumeRoleWithWebIdentity response did not contain credentials");
        }

        return new AwsCredentials(
            RequiredElement(credentials, "AccessKeyId"),
            RequiredElement(credentials, "SecretAccessKey"),
            RequiredElement(credentials, "SessionToken"),
            DateTimeOffset.Parse(RequiredElement(credentials, "Expiration"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal));
    }

    // STS reports throttling and an unreachable identity provider as HTTP 400, like permanent errors.
    private static bool IsRetriableStsError(string xml)
    {
        return xml.Contains("<Code>Throttling</Code>") ||
               xml.Contains("<Code>ThrottlingException</Code>") ||
               xml.Contains("<Code>IDPCommunicationError</Code>");
    }

    private static bool IsSuccessOrThrowIfTemporary(HttpResponseMessage response)
    {
        int statusCode = (int)response.StatusCode;
        return statusCode is 408 or 429 or >= 500
            ? throw new HttpRequestException($"The AWS credentials request failed with HTTP status {statusCode}.")
            : response.IsSuccessStatusCode;
    }

    private AwsCredentials? TryGetProfileCredentials(string profileName)
    {
        foreach (string path in GetProfilePaths())
        {
            if (!File.Exists(path))
            {
                continue;
            }

            Dictionary<string, Dictionary<string, string>> profiles = ReadProfileFile(path);
            if (TryGetProfile(profiles, profileName, out Dictionary<string, string> profile) &&
                profile.TryGetValue("aws_access_key_id", out string? accessKeyId) &&
                profile.TryGetValue("aws_secret_access_key", out string? secretAccessKey) &&
                !string.IsNullOrWhiteSpace(accessKeyId) &&
                !string.IsNullOrWhiteSpace(secretAccessKey))
            {
                profile.TryGetValue("aws_session_token", out string? sessionToken);
                return new AwsCredentials(accessKeyId, secretAccessKey, sessionToken);
            }
        }

        return null;
    }

    private static bool TryGetProfile(
        Dictionary<string, Dictionary<string, string>> profiles,
        string profileName,
        out Dictionary<string, string> profile)
    {
        if (profiles.TryGetValue(profileName, out profile!))
        {
            return true;
        }

        return profiles.TryGetValue("profile " + profileName, out profile!);
    }

    private async Task<AwsCredentials?> TryGetContainerCredentialsAsync(CancellationToken cancellationToken)
    {
        string? fullUri = Environment.GetEnvironmentVariable("AWS_CONTAINER_CREDENTIALS_FULL_URI");
        string? relativeUri = Environment.GetEnvironmentVariable("AWS_CONTAINER_CREDENTIALS_RELATIVE_URI");

        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(relativeUri))
        {
            endpoint = new Uri("http://169.254.170.2" + relativeUri);
        }
        else if (!string.IsNullOrWhiteSpace(fullUri) && Uri.TryCreate(fullUri, UriKind.Absolute, out Uri? parsedFullUri))
        {
            endpoint = IsTrustedContainerCredentialsFullUri(parsedFullUri) ? parsedFullUri : null;
        }

        if (endpoint is null)
        {
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        ApplyContainerAuthorization(request);

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!IsSuccessOrThrowIfTemporary(response))
        {
            return null;
        }

        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseJsonCredentials(json);
    }

    internal static bool IsTrustedContainerCredentialsFullUri(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        if (uri.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        return uri.IsLoopback ||
               string.Equals(uri.DnsSafeHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.DnsSafeHost, "169.254.170.2", StringComparison.Ordinal) ||
               string.Equals(uri.DnsSafeHost, "169.254.170.23", StringComparison.Ordinal) ||
               string.Equals(uri.DnsSafeHost, "fd00:ec2::23", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<AwsCredentials?> TryGetInstanceMetadataCredentialsAsync(CancellationToken cancellationToken)
    {
        if (string.Equals(
            Environment.GetEnvironmentVariable("AWS_EC2_METADATA_DISABLED"),
            "true",
            StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? token = await TryGetImdsTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        string? roleName = await GetImdsStringAsync("http://169.254.169.254/latest/meta-data/iam/security-credentials/", token, cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(roleName))
        {
            return null;
        }

        roleName = roleName!.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Trim())
            .First(static line => line.Length > 0);
        string? json = await GetImdsStringAsync(
            "http://169.254.169.254/latest/meta-data/iam/security-credentials/" + Uri.EscapeDataString(roleName),
            token,
            cancellationToken).ConfigureAwait(false);

        return string.IsNullOrWhiteSpace(json) ? null : ParseJsonCredentials(json!);
    }

    private async Task<string?> TryGetImdsTokenAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "http://169.254.169.254/latest/api/token");
        request.Headers.Add("X-aws-ec2-metadata-token-ttl-seconds", "21600");

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _instanceMetadataAnswered = true;
        return IsSuccessOrThrowIfTemporary(response)
            ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;
    }

    private async Task<string?> GetImdsStringAsync(
        string endpoint,
        string? token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Add("X-aws-ec2-metadata-token", token);
        }

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return IsSuccessOrThrowIfTemporary(response)
            ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;
    }

    private static void ApplyContainerAuthorization(HttpRequestMessage request)
    {
        string? token = Environment.GetEnvironmentVariable("AWS_CONTAINER_AUTHORIZATION_TOKEN");
        string? tokenFile = Environment.GetEnvironmentVariable("AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE");

        if (!string.IsNullOrWhiteSpace(tokenFile))
        {
            token = File.ReadAllText(tokenFile).Trim();
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation("Authorization", token);
        }
    }

    private string ResolveStsRegion()
    {
        return AwsMskIamRegionResolver.ValidateRegion(
            _region ??
            Environment.GetEnvironmentVariable("AWS_REGION") ??
            Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION") ??
            "us-east-1");
    }

    internal static Uri BuildStsEndpoint(string region)
    {
        region = AwsMskIamRegionResolver.ValidateRegion(region);
        return region.StartsWith("cn-", StringComparison.Ordinal)
            ? new Uri($"https://sts.{region}.amazonaws.com.cn/")
            : new Uri($"https://sts.{region}.amazonaws.com/");
    }

    private static string RequiredElement(XElement parent, string localName)
    {
        return parent.Elements().First(element => element.Name.LocalName == localName).Value;
    }

    private IEnumerable<string> GetProfilePaths()
    {
        string home = _userProfileDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? sharedCredentialsFile = Environment.GetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE");
        if (!string.IsNullOrWhiteSpace(sharedCredentialsFile))
        {
            yield return sharedCredentialsFile;
        }
        else if (!string.IsNullOrWhiteSpace(home))
        {
            yield return Path.Combine(home, ".aws", "credentials");
        }

        string? configFile = Environment.GetEnvironmentVariable("AWS_CONFIG_FILE");
        if (!string.IsNullOrWhiteSpace(configFile))
        {
            yield return configFile;
        }
        else if (!string.IsNullOrWhiteSpace(home))
        {
            yield return Path.Combine(home, ".aws", "config");
        }
    }

    private static Dictionary<string, Dictionary<string, string>> ReadProfileFile(string path)
    {
        var profiles = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        Dictionary<string, string>? currentProfile = null;

        foreach (string rawLine in File.ReadLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or ';')
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                string section = line[1..^1].Trim();
                currentProfile = profiles.GetValueOrDefault(section);
                if (currentProfile is null)
                {
                    currentProfile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    profiles[section] = currentProfile;
                }

                continue;
            }

            if (currentProfile is null)
            {
                continue;
            }

            int equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            currentProfile[line[..equalsIndex].Trim()] = line[(equalsIndex + 1)..].Trim();
        }

        return profiles;
    }

    private static AwsCredentials ParseJsonCredentials(string json)
    {
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new AwsCredentials(
            RequiredProperty(root, "AccessKeyId"),
            RequiredProperty(root, "SecretAccessKey"),
            TryGetProperty(root, "Token"),
            TryParseExpiration(TryGetProperty(root, "Expiration")));
    }

    private static string RequiredProperty(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()!
            : throw new InvalidOperationException($"AWS credentials response did not contain {name}");
    }

    private static string? TryGetProperty(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static DateTimeOffset? TryParseExpiration(string? value)
    {
        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out DateTimeOffset expiration)
            ? expiration
            : null;
    }
}
