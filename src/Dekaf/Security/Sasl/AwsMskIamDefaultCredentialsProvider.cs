using System.Text.Json;
using System.Xml.Linq;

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

    private readonly HttpClient _httpClient;
    private readonly string? _profileName;
    private readonly string? _region;
    private readonly string _webIdentitySessionName = "dekaf-" + Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly string? _userProfileDirectory;
    private CachedCredentials? _cachedCredentials;

    /// <summary>
    /// Creates the default AWS credentials provider.
    /// </summary>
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
        _profileName = profileName;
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

            AwsCredentials? credentials =
                TryGetEnvironmentCredentials() ??
                await TryGetWebIdentityCredentialsAsync(cancellationToken).ConfigureAwait(false) ??
                TryGetProfileCredentials() ??
                await TryGetContainerCredentialsAsync(cancellationToken).ConfigureAwait(false) ??
                await TryGetInstanceMetadataCredentialsAsync(cancellationToken).ConfigureAwait(false);

            if (credentials is null)
            {
                throw new InvalidOperationException(
                    "Unable to resolve AWS credentials for AWS_MSK_IAM. Checked environment variables, web identity, shared AWS profiles, ECS credentials, and EC2 instance metadata.");
            }

            DateTimeOffset refreshAt = credentials.Expiration is { } expiration
                ? expiration - CacheRefreshInterval
                : now + CacheRefreshInterval;
            _cachedCredentials = new CachedCredentials(credentials, refreshAt);
            return credentials;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private sealed class CachedCredentials(AwsCredentials credentials, DateTimeOffset refreshAt)
    {
        public AwsCredentials Credentials
        {
            get;
        } = credentials;

        public DateTimeOffset RefreshAt
        {
            get;
        } = refreshAt;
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

        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            string xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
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
                DateTimeOffset.Parse(RequiredElement(credentials, "Expiration"), null, System.Globalization.DateTimeStyles.AssumeUniversal));
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private AwsCredentials? TryGetProfileCredentials()
    {
        string profileName = _profileName ?? Environment.GetEnvironmentVariable("AWS_PROFILE") ?? "default";

        foreach (string path in GetProfilePaths())
        {
            if (!File.Exists(path))
            {
                continue;
            }

            Dictionary<string, Dictionary<string, string>> profiles = ReadProfileFile(path);
            if (TryGetProfile(profiles, profileName, out Dictionary<string, string> profile) &&
                profile.TryGetValue("aws_access_key_id", out string? accessKeyId) &&
                profile.TryGetValue("aws_secret_access_key", out string? secretAccessKey))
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

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            ApplyContainerAuthorization(request);

            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseJsonCredentials(json);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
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

        try
        {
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
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<string?> TryGetImdsTokenAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "http://169.254.169.254/latest/api/token");
        request.Headers.Add("X-aws-ec2-metadata-token-ttl-seconds", "21600");

        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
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
        return response.IsSuccessStatusCode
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
        return DateTimeOffset.TryParse(value, null, System.Globalization.DateTimeStyles.AssumeUniversal, out DateTimeOffset expiration)
            ? expiration
            : null;
    }
}
