using System.Text;

namespace Dekaf.Networking;

/// <summary>
/// SOCKS5 proxy (RFC 1928) used to reach every broker. Connections send a CONNECT request with the
/// broker hostname, so the proxy resolves broker DNS. TLS SNI and certificate validation still use the
/// broker hostname (or <see cref="Security.TlsConfig.TargetHost"/> when set).
/// </summary>
public sealed class Socks5ProxyConfig
{
    private const int MaxCredentialBytes = 255;

    private readonly string _host = string.Empty;
    private readonly int _port = 1080;
    private readonly string? _username;
    private readonly string? _password;

    /// <summary>
    /// Proxy hostname or IP address.
    /// </summary>
    public required string Host
    {
        get
        {
            return _host;
        }
        init
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("SOCKS5 proxy host must not be empty.", nameof(Host));
            }

            _host = value;
        }
    }

    /// <summary>
    /// Proxy port. Defaults to 1080.
    /// </summary>
    public int Port
    {
        get
        {
            return _port;
        }
        init
        {
            if (value is < 1 or > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(Port), value, "SOCKS5 proxy port must be between 1 and 65535.");
            }

            _port = value;
        }
    }

    /// <summary>
    /// Username for RFC 1929 username/password authentication. When null, the client offers only
    /// the "no authentication" method. At most 255 UTF-8 bytes.
    /// </summary>
    public string? Username
    {
        get
        {
            return _username;
        }
        init
        {
            if (value is not null && (value.Length == 0 || Encoding.UTF8.GetByteCount(value) > MaxCredentialBytes))
            {
                throw new ArgumentException("SOCKS5 username must be 1 to 255 UTF-8 bytes.", nameof(Username));
            }

            _username = value;
        }
    }

    /// <summary>
    /// Password for RFC 1929 username/password authentication. Used only when
    /// <see cref="Username"/> is set; null is sent as an empty password. At most 255 UTF-8 bytes.
    /// </summary>
    public string? Password
    {
        get
        {
            return _password;
        }
        init
        {
            if (value is not null && Encoding.UTF8.GetByteCount(value) > MaxCredentialBytes)
            {
                throw new ArgumentException("SOCKS5 password must be at most 255 UTF-8 bytes.", nameof(Password));
            }

            _password = value;
        }
    }

    /// <summary>
    /// Environment variables consulted by <see cref="FromEnvironment"/>, in order. Lowercase is
    /// checked first, matching curl, because it is the more common spelling on Unix.
    /// </summary>
    internal static readonly string[] EnvironmentVariableNames = ["all_proxy", "ALL_PROXY"];

    /// <summary>
    /// Reads the proxy from <c>ALL_PROXY</c> (or <c>all_proxy</c>).
    /// </summary>
    /// <exception cref="InvalidOperationException">Neither variable is set, or its value is not a SOCKS5 URI.</exception>
    internal static Socks5ProxyConfig FromEnvironment()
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
                return Parse(value!);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException(
                    $"Environment variable {name} is not a usable SOCKS5 proxy URI: {ex.Message}",
                    ex);
            }
        }

        throw new InvalidOperationException(
            "No SOCKS5 proxy configured: set ALL_PROXY to socks5://[user[:password]@]host[:port], "
            + "or pass a Socks5ProxyConfig.");
    }

    /// <summary>
    /// Parses <c>socks5://[user[:password]@]host[:port]</c>. <c>socks5h://</c> is accepted as a
    /// synonym: broker hostnames are always resolved by the proxy. A value without a scheme is
    /// treated as SOCKS5. User info is percent-decoded.
    /// </summary>
    /// <exception cref="FormatException">The value is not a SOCKS5 proxy URI.</exception>
    internal static Socks5ProxyConfig Parse(string value)
    {
        string text = value.Trim();
        if (text.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            text = "socks5://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
        {
            throw new FormatException("expected socks5://[user[:password]@]host[:port].");
        }

        if (!string.Equals(uri.Scheme, "socks5", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, "socks5h", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException($"scheme '{uri.Scheme}' is not supported; only socks5:// and socks5h:// are.");
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            throw new FormatException("the proxy host is missing.");
        }

        string? username = null;
        string? password = null;
        string userInfo = uri.UserInfo;
        if (userInfo.Length > 0)
        {
            int separator = userInfo.IndexOf(':');
            username = Uri.UnescapeDataString(separator < 0 ? userInfo : userInfo[..separator]);
            password = separator < 0 ? null : Uri.UnescapeDataString(userInfo[(separator + 1)..]);
        }

        try
        {
            return new Socks5ProxyConfig
            {
                // DnsSafeHost strips the brackets from IPv6 literals.
                Host = uri.DnsSafeHost,
                Port = uri.IsDefaultPort ? 1080 : uri.Port,
                Username = string.IsNullOrEmpty(username) ? null : username,
                Password = password
            };
        }
        catch (ArgumentException ex)
        {
            throw new FormatException(ex.Message, ex);
        }
    }
}
