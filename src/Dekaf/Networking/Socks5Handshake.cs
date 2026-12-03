using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Dekaf.Errors;

namespace Dekaf.Networking;

/// <summary>
/// Client side of the SOCKS5 CONNECT handshake (RFC 1928) with optional username/password
/// authentication (RFC 1929). Runs once per connection setup, never on the request path.
/// </summary>
/// <remarks>
/// The handshake is identical for <c>socks5://</c> and <c>socks5h://</c>: broker hostnames are always
/// sent as a domain name (ATYP 0x03) for the proxy to resolve, and only IP literals are sent as
/// addresses. Clients never resolve broker names locally on this path.
/// </remarks>
internal static class Socks5Handshake
{
    private const byte Version = 0x05;
    private const byte MethodNoAuthentication = 0x00;
    private const byte MethodUsernamePassword = 0x02;
    private const byte MethodNoAcceptable = 0xFF;
    private const byte UsernamePasswordVersion = 0x01;
    private const byte CommandConnect = 0x01;
    private const byte AddressTypeIPv4 = 0x01;
    private const byte AddressTypeDomain = 0x03;
    private const byte AddressTypeIPv6 = 0x04;
    private const int MaxDomainBytes = 255;

    // Largest message: the RFC 1929 request, 3 bytes of framing plus 255-byte username and password.
    private const int BufferSize = 3 + 255 + 255;

    /// <summary>
    /// Asks the proxy connected on <paramref name="socket"/> to open a tunnel to
    /// <paramref name="host"/>:<paramref name="port"/>. Hostnames are sent unresolved so the proxy
    /// performs DNS. Cancellation disposes the socket to abort pending I/O.
    /// </summary>
    public static async ValueTask ConnectAsync(
        Socket socket,
        ProxyConfig proxy,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        proxy.GetCredentials(out string? username, out string? password);

        // Not every target honours the token on socket I/O (netstandard2.0), so disposing the
        // socket is what reliably aborts a stalled proxy. The caller disposes it on failure anyway.
        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => ((Socket)state!).Dispose(),
            socket);
        byte[] buffer = new byte[BufferSize];

        try
        {
            using var stream = new NetworkStream(socket, ownsSocket: false);
            await NegotiateAuthenticationAsync(stream, buffer, username, password, cancellationToken).ConfigureAwait(false);
            await SendConnectAsync(stream, buffer, host, port, cancellationToken).ConfigureAwait(false);

            // Stop cancellation from closing a successfully negotiated socket before handing it off.
            // Dispose also waits for an already-running callback before checking its outcome.
            registration.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested
            && ex is ObjectDisposedException or IOException or SocketException or OperationCanceledException)
        {
            // Socket I/O can observe cancellation before the token runs our disposal callback.
            socket.Dispose();
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new OperationCanceledException("SOCKS5 proxy negotiation was cancelled.", ex, cancellationToken);
        }
        finally
        {
            // The buffer may hold proxy credentials.
            Array.Clear(buffer, 0, buffer.Length);
        }
    }

    private static async ValueTask NegotiateAuthenticationAsync(
        NetworkStream stream,
        byte[] buffer,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        bool offerCredentials = username is not null;
        buffer[0] = Version;
        if (offerCredentials)
        {
            buffer[1] = 2;
            buffer[2] = MethodNoAuthentication;
            buffer[3] = MethodUsernamePassword;
        }
        else
        {
            buffer[1] = 1;
            buffer[2] = MethodNoAuthentication;
        }

        await WriteAsync(stream, buffer, offerCredentials ? 4 : 3, cancellationToken).ConfigureAwait(false);
        await ReadExactlyAsync(stream, buffer, 2, cancellationToken).ConfigureAwait(false);
        EnsureVersion(buffer[0]);

        byte method = buffer[1];
        if (method == MethodNoAuthentication)
        {
            return;
        }

        if (method == MethodUsernamePassword && offerCredentials)
        {
            await AuthenticateAsync(stream, buffer, username!, password ?? string.Empty, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (method == MethodNoAcceptable)
        {
            throw new AuthenticationException(offerCredentials
                ? "SOCKS5 proxy rejected both no-authentication and username/password authentication."
                : "SOCKS5 proxy requires authentication; set ProxyConfig.Credentials or user info in the proxy URI.");
        }

        throw new IOException($"SOCKS5 proxy selected authentication method 0x{method:X2}, which was not offered.");
    }

    private static async ValueTask AuthenticateAsync(
        NetworkStream stream,
        byte[] buffer,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        // These strings were captured and validated before any handshake I/O.
        buffer[0] = UsernamePasswordVersion;
        int usernameLength = Encoding.UTF8.GetBytes(username, 0, username.Length, buffer, 2);
        buffer[1] = (byte)usernameLength;
        int passwordLengthOffset = 2 + usernameLength;
        int passwordLength = Encoding.UTF8.GetBytes(password, 0, password.Length, buffer, passwordLengthOffset + 1);
        buffer[passwordLengthOffset] = (byte)passwordLength;

        await WriteAsync(stream, buffer, passwordLengthOffset + 1 + passwordLength, cancellationToken)
            .ConfigureAwait(false);
        await ReadExactlyAsync(stream, buffer, 2, cancellationToken).ConfigureAwait(false);

        if (buffer[0] != UsernamePasswordVersion)
        {
            throw new IOException($"SOCKS5 proxy sent unexpected authentication version 0x{buffer[0]:X2}.");
        }

        if (buffer[1] != 0)
        {
            throw new AuthenticationException("SOCKS5 proxy rejected the configured username and password.");
        }
    }

    private static async ValueTask SendConnectAsync(
        NetworkStream stream,
        byte[] buffer,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        buffer[0] = Version;
        buffer[1] = CommandConnect;
        buffer[2] = 0;
        int offset = 3;

        if (IPAddress.TryParse(host, out IPAddress? address))
        {
            byte[] addressBytes = address.GetAddressBytes();
            buffer[offset++] = addressBytes.Length == 4 ? AddressTypeIPv4 : AddressTypeIPv6;
            Buffer.BlockCopy(addressBytes, 0, buffer, offset, addressBytes.Length);
            offset += addressBytes.Length;
        }
        else
        {
            if (Encoding.UTF8.GetByteCount(host) > MaxDomainBytes)
            {
                throw new ArgumentException(
                    $"Broker hostname '{host}' exceeds the 255-byte SOCKS5 domain name limit.",
                    nameof(host));
            }

            buffer[offset++] = AddressTypeDomain;
            int length = Encoding.UTF8.GetBytes(host, 0, host.Length, buffer, offset + 1);
            buffer[offset] = (byte)length;
            offset += 1 + length;
        }

        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset), (ushort)port);
        offset += 2;

        await WriteAsync(stream, buffer, offset, cancellationToken).ConfigureAwait(false);

        // Reply: VER REP RSV ATYP, then BND.ADDR and BND.PORT, which are read and discarded so the
        // stream is positioned at the first tunnelled byte.
        await ReadExactlyAsync(stream, buffer, 4, cancellationToken).ConfigureAwait(false);
        EnsureVersion(buffer[0]);

        byte reply = buffer[1];
        if (reply != 0)
        {
            throw new SocketException((int)MapReply(reply));
        }

        int remaining = buffer[3] switch
        {
            AddressTypeIPv4 => 4 + 2,
            AddressTypeIPv6 => 16 + 2,
            AddressTypeDomain => -1,
            _ => throw new IOException($"SOCKS5 proxy sent unknown address type 0x{buffer[3]:X2}.")
        };

        if (remaining < 0)
        {
            await ReadExactlyAsync(stream, buffer, 1, cancellationToken).ConfigureAwait(false);
            remaining = buffer[0] + 2;
        }

        await ReadExactlyAsync(stream, buffer, remaining, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Maps an RFC 1928 reply code to the socket error a direct connection would have produced,
    /// so retry classification and diagnostics match the non-proxied path.
    /// </summary>
    private static SocketError MapReply(byte reply)
    {
        return reply switch
        {
            0x02 => SocketError.AccessDenied,         // connection not allowed by ruleset
            0x03 => SocketError.NetworkUnreachable,
            0x04 => SocketError.HostUnreachable,
            0x05 => SocketError.ConnectionRefused,
            0x06 => SocketError.TimedOut,             // TTL expired
            0x07 => SocketError.OperationNotSupported, // command not supported
            0x08 => SocketError.AddressFamilyNotSupported,
            _ => SocketError.SocketError              // 0x01 general failure and unassigned codes
        };
    }

    private static void EnsureVersion(byte version)
    {
        if (version != Version)
        {
            throw new IOException($"Proxy answered with version 0x{version:X2}; it is not a SOCKS5 proxy.");
        }
    }

    private static async ValueTask WriteAsync(
        NetworkStream stream,
        byte[] buffer,
        int count,
        CancellationToken cancellationToken)
    {
        await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask ReadExactlyAsync(
        NetworkStream stream,
        byte[] buffer,
        int count,
        CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, count - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("SOCKS5 proxy closed the connection during negotiation.");
            }

            total += read;
        }
    }
}
