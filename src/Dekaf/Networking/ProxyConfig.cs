using System.Net;
using System.Text;

namespace Dekaf.Networking;

/// <summary>
/// Proxy used to reach every broker. The URI scheme selects the protocol.
/// </summary>
/// <remarks>
/// <para>
/// Supported schemes are <c>socks5://</c> and <c>socks5h://</c> (SOCKS5, RFC 1928, with optional
/// RFC 1929 username/password authentication). The port defaults to 1080.
/// </para>
/// <para>
/// With both SOCKS5 schemes the client sends broker hostnames to the proxy unresolved, so the
/// proxy performs broker DNS. This differs from curl, where <c>socks5://</c> resolves names on the
/// client: Kafka brokers advertise their own hostnames, which often resolve only on the proxy's
/// side of the network. <see cref="ClientDnsLookup"/> applies only to the proxy host.
/// </para>
/// <para>
/// TLS SNI and certificate validation use the broker hostname, or
/// <see cref="Security.TlsConfig.TargetHost"/> when set, never the proxy.
/// </para>
/// </remarks>
public sealed class ProxyConfig
{
    private const int DefaultSocksPort = 1080;
    private const int MaxSocksCredentialBytes = 255;

    /// <summary>
    /// Environment variables consulted by <see cref="FromEnvironment"/>, in order. Lowercase is
    /// checked first, matching curl, because it is the more common spelling on Unix.
    /// </summary>
    internal static readonly string[] EnvironmentVariableNames = ["all_proxy", "ALL_PROXY"];

    private readonly NetworkCredential? _credentials;
    private readonly string? _uriUsername;
    private readonly string? _uriPassword;

    /// <summary>
    /// Creates a proxy configuration from <paramref name="uri"/>, for example
    /// <c>socks5h://proxy.example:1080</c>. User info in the URI
    /// (<c>user:password@</c>) supplies credentials unless <see cref="Credentials"/> is set.
    /// URI credentials are validated when the SOCKS5 handshake starts, after explicit
    /// credentials have been applied.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="uri"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The URI is relative, has an unsupported scheme, has no host, or has port 0.
    /// </exception>
    public ProxyConfig(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri)
        {
            throw new ArgumentException("Proxy URI must be absolute, for example socks5h://proxy:1080.", nameof(uri));
        }

        if (!string.Equals(uri.Scheme, "socks5", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, "socks5h", StringComparison.OrdinalIgnoreCase))
        {
            // Do not echo the scheme: "user:password@proxy" parses with the user name as its scheme.
            throw new ArgumentException(
                "Proxy scheme is not supported; use socks5:// or socks5h://.",
                nameof(uri));
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgumentException("Proxy URI has no host.", nameof(uri));
        }

        // Unknown schemes have no default port, so Uri reports IsDefaultPort only when none was given.
        int port = uri.IsDefaultPort ? DefaultSocksPort : uri.Port;
        if (port is < 1 or > 65535)
        {
            throw new ArgumentException($"Proxy port {port} is out of range; use 1 to 65535.", nameof(uri));
        }

        string userInfo = uri.UserInfo;
        if (userInfo.Length > 0 || HasEmptyUserInfo(uri))
        {
            int separator = userInfo.IndexOf(':');
            string username = Uri.UnescapeDataString(separator < 0 ? userInfo : userInfo[..separator]);
            string? password = separator < 0 ? null : Uri.UnescapeDataString(userInfo[(separator + 1)..]);

            // Keep even an empty username: it is invalid authentication, not absent authentication.
            // Validation must wait until an object initializer can override URI credentials.
            _uriUsername = username;
            _uriPassword = password;
        }

        Uri = uri;
        // DnsSafeHost strips the brackets from IPv6 literals.
        Host = uri.DnsSafeHost;
        Port = port;
    }

    /// <summary>
    /// Creates a proxy configuration from a URI string, with the same validation as
    /// <see cref="ProxyConfig(System.Uri)"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="uri"/> is null.</exception>
    /// <exception cref="ArgumentException">The value is not a valid, supported proxy URI.</exception>
    public ProxyConfig(string uri)
        : this(ParseUri(uri))
    {
    }

    /// <summary>
    /// The proxy URI. Its scheme selects the protocol.
    /// </summary>
    /// <remarks>
    /// Preserves URI user info, including any password. Do not log this value when credentials
    /// are embedded in the URI. Prefer supplying <see cref="Credentials"/> separately to keep
    /// credentials out of the URI.
    /// </remarks>
    public Uri Uri
    {
        get;
    }

    /// <summary>
    /// Credentials for proxy authentication. When set, they take precedence over user info in
    /// <see cref="Uri"/>. For SOCKS5, the user name must be 1 to 255 UTF-8 bytes and the password
    /// at most 255; <see cref="NetworkCredential.Domain"/> is not used.
    /// </summary>
    /// <exception cref="ArgumentException">The credentials cannot be sent by the proxy protocol.</exception>
    public NetworkCredential? Credentials
    {
        get
        {
            return _credentials;
        }
        init
        {
            if (value is not null)
            {
                ValidateSocksCredentials(value.UserName, value.Password, nameof(Credentials));
            }

            _credentials = value;
        }
    }

    /// <summary>Proxy host, without IPv6 brackets.</summary>
    internal string Host
    {
        get;
    }

    /// <summary>Proxy port, with the protocol default applied.</summary>
    internal int Port
    {
        get;
    }

    /// <summary>User name to authenticate with, or null to offer no authentication.</summary>
    internal string? Username => _credentials is not null ? _credentials.UserName : _uriUsername;

    /// <summary>Password sent with <see cref="Username"/>; null is sent as empty.</summary>
    internal string? Password => _credentials is not null ? _credentials.Password : _uriPassword;

    /// <summary>
    /// Captures and validates credentials once for a handshake. NetworkCredential is mutable, so
    /// initialization-time validation alone cannot protect the fixed-size authentication buffer.
    /// Credentials the protocol cannot send fail every attempt the same way, so they surface as a
    /// fatal authentication failure rather than a retriable setup error.
    /// </summary>
    /// <exception cref="Errors.AuthenticationException">The credentials cannot be sent.</exception>
    internal void GetCredentials(out string? username, out string? password)
    {
        username = Username;
        password = Password;
        if (username is null)
        {
            return;
        }

        try
        {
            ValidateSocksCredentials(username, password, _credentials is null ? nameof(Uri) : nameof(Credentials));
        }
        catch (ArgumentException ex)
        {
            throw new Errors.AuthenticationException($"SOCKS5 proxy credentials are invalid: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Reads the proxy from the <c>all_proxy</c> or <c>ALL_PROXY</c> environment variable,
    /// checked in that order.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Neither variable is set, or its value is not a supported proxy URI.
    /// </exception>
    public static ProxyConfig FromEnvironment()
    {
        foreach (string name in EnvironmentVariableNames)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            try
            {
                return new ProxyConfig(value!.Trim());
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException(
                    $"Environment variable {name} is not a usable proxy URI: {ex.Message}",
                    ex);
            }
        }

        throw new InvalidOperationException(
            "No proxy configured: set ALL_PROXY to socks5h://[user[:password]@]host[:port], "
            + "or pass a ProxyConfig.");
    }

    private static Uri ParseUri(string uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed))
        {
            throw new ArgumentException(
                "Proxy URI is not valid; expected socks5h://[user[:password]@]host[:port].",
                nameof(uri));
        }

        return parsed;
    }

    /// <summary>
    /// True for a URI such as <c>socks5h://@proxy</c>, whose user info is present but empty.
    /// <see cref="Uri.UserInfo"/> cannot distinguish that from no user info at all.
    /// </summary>
    private static bool HasEmptyUserInfo(Uri uri)
    {
        string original = uri.OriginalString;
        int start = original.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        start += 3;
        int end = original.IndexOfAny(['/', '?', '#'], start);
        int at = original.IndexOf('@', start);
        return at >= 0 && (end < 0 || at < end);
    }

    private static void ValidateSocksCredentials(string? username, string? password, string parameterName)
    {
        if (string.IsNullOrEmpty(username) || Encoding.UTF8.GetByteCount(username) > MaxSocksCredentialBytes)
        {
            throw new ArgumentException("SOCKS5 user name must be 1 to 255 UTF-8 bytes.", parameterName);
        }

        if (password is not null && Encoding.UTF8.GetByteCount(password) > MaxSocksCredentialBytes)
        {
            throw new ArgumentException("SOCKS5 password must be at most 255 UTF-8 bytes.", parameterName);
        }
    }
}
