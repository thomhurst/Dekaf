using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Dekaf.SchemaRegistry;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Integration;

[Timeout(120_000)]
[ClassDataSource<KafkaWithSchemaRegistryContainer>(Shared = SharedType.PerTestSession)]
[Category("Serialization")]
public sealed class SchemaRegistryHttpPipelineIntegrationTests(KafkaWithSchemaRegistryContainer testInfra)
{
    [Test]
    [Arguments(300, 2)]
    [Arguments(60, 1)]
    [Arguments(10, 1)]
    public async Task OAuthConfig_UsesConfiguredRefreshWindow(int bufferSeconds, int expectedTokenRequests, CancellationToken cancellationToken)
    {
        await using var endpoint = new LocalTokenEndpoint();
        using var handler = new CapturingDelegatingHandler(new SocketsHttpHandler());
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = testInfra.RegistryUrl,
            OAuthBearerConfig = new OAuthBearerConfig
            {
                TokenEndpointUrl = endpoint.Url,
                ClientId = "schema-registry-client",
                ClientSecret = "secret",
                TokenRefreshBufferSeconds = bufferSeconds
            }
        }, handler);

        _ = await client.GetAllSubjectsAsync(cancellationToken);
        await Assert.That(handler.Authorization).IsEqualTo("Bearer token-1");
        _ = await client.GetAllSubjectsAsync(cancellationToken);

        await Assert.That(endpoint.RequestCount).IsEqualTo(expectedTokenRequests);
        await Assert.That(handler.Authorization).IsEqualTo($"Bearer token-{expectedTokenRequests}");
    }

    [Test]
    public async Task CustomDelegatingHandler_SeesVersionedDefaultUserAgent(CancellationToken cancellationToken)
    {
        using var handler = new CapturingDelegatingHandler(new SocketsHttpHandler());
        using var client = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = testInfra.RegistryUrl },
            handler);

        _ = await client.GetAllSubjectsAsync(cancellationToken);

        await Assert.That(handler.UserAgent).StartsWith("Dekaf.SchemaRegistry/");
    }

    private sealed class CapturingDelegatingHandler(HttpMessageHandler innerHandler)
        : DelegatingHandler(innerHandler)
    {
        internal string? UserAgent
        {
            get; private set;
        }
        internal string? Authorization
        {
            get; private set;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            UserAgent = request.Headers.UserAgent.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class LocalTokenEndpoint : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private readonly Task _serving;
        private int _requestCount;

        public LocalTokenEndpoint()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/token";
            _serving = ServeAsync();
        }

        public string Url
        {
            get;
        }
        public int RequestCount => Volatile.Read(ref _requestCount);

        private async Task ServeAsync()
        {
            while (!_stopping.IsCancellationRequested)
            {
                using TcpClient connection = await _listener.AcceptTcpClientAsync(_stopping.Token);
                await using NetworkStream stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                int contentLength = 0;
                while (await reader.ReadLineAsync(_stopping.Token) is { Length: > 0 } line)
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        contentLength = int.Parse(line.AsSpan("Content-Length:".Length), System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                char[] body = new char[contentLength];
                if (await reader.ReadBlockAsync(body.AsMemory(), _stopping.Token) != contentLength)
                {
                    throw new EndOfStreamException("Incomplete token request body.");
                }

                int count = Interlocked.Increment(ref _requestCount);
                string json = $"{{\"access_token\":\"token-{count}\",\"expires_in\":120}}";
                byte[] response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}");
                await stream.WriteAsync(response, _stopping.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            _listener.Stop();
            try
            {
                await _serving;
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            finally
            {
                _stopping.Dispose();
            }
        }
    }
}

[Category("Tls")]
// On macOS, .NET keeps private keys in a keychain, and creating certificates in parallel there loses keys.
[NotInParallel(nameof(SchemaRegistryTlsIntegrationTests))]
public sealed class SchemaRegistryTlsIntegrationTests
{
    [Test]
    public async Task CustomCa_AuthenticatesTrustedServer()
    {
        using X509Certificate2 root = CreateCertificateAuthority("CN=Dekaf Schema Registry Test Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", root, server: true);
        await using var server = new LocalTlsServer(serverCertificate, "localhost");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = server.Url,
            Tls = new SchemaRegistryTlsConfig { CaCertificate = root }
        });

        IReadOnlyList<string> subjects = await SendAsync(client, server);

        await Assert.That(subjects).IsEmpty();
        await server.Completion;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CustomCaChain_AuthenticatesRootAndIntermediate(bool useDirectory)
    {
        using X509Certificate2 root = CreateCertificateAuthority("CN=Chain Test Root");
        using X509Certificate2 intermediate = CreateCertificateAuthority("CN=Chain Test Intermediate", root);
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", intermediate, server: true);
        string directory = CreateTemporaryDirectory();
        try
        {
            SchemaRegistryTlsConfig tls;
            if (useDirectory)
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "a-root.pem"), root.ExportCertificatePem());
                await File.WriteAllTextAsync(
                    Path.Combine(directory, "b-intermediate.pem"),
                    intermediate.ExportCertificatePem());
                tls = new SchemaRegistryTlsConfig { CaCertificatePath = directory };
            }
            else
            {
                tls = new SchemaRegistryTlsConfig
                {
                    CaCertificatePem = root.ExportCertificatePem() + Environment.NewLine +
                                       intermediate.ExportCertificatePem()
                };
            }

            await using var server = new LocalTlsServer(serverCertificate, "localhost");
            using var client = new SchemaRegistryClient(new SchemaRegistryConfig
            {
                Url = server.Url,
                Tls = tls
            });

            IReadOnlyList<string> subjects = await SendAsync(client, server);

            await Assert.That(subjects).IsEmpty();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task CustomCa_RejectsUntrustedServer()
    {
        using X509Certificate2 trustedRoot = CreateCertificateAuthority("CN=Trusted Test Root");
        using X509Certificate2 untrustedRoot = CreateCertificateAuthority("CN=Untrusted Test Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", untrustedRoot, server: true);
        await using var server = new LocalTlsServer(serverCertificate, "localhost");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = server.Url,
            MaxRetries = 0,
            Tls = new SchemaRegistryTlsConfig { CaCertificate = trustedRoot }
        });

        Func<Task> request = async () => _ = await client.GetAllSubjectsAsync();
        await Assert.That(request).Throws<HttpRequestException>();
    }

    [Test]
    public async Task HostNameValidation_CanBeDisabledExplicitly()
    {
        using X509Certificate2 root = CreateCertificateAuthority("CN=Hostname Test Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", root, server: true);
        await using var server = new LocalTlsServer(serverCertificate, "127.0.0.1");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = server.Url,
            Tls = new SchemaRegistryTlsConfig
            {
                CaCertificate = root,
                ValidateServerCertificateHostName = false
            }
        });

        IReadOnlyList<string> subjects = await SendAsync(client, server);

        await Assert.That(subjects).IsEmpty();
        await server.Completion;
    }

    [Test]
    public async Task HostNameValidation_RejectsMismatchByDefault()
    {
        using X509Certificate2 root = CreateCertificateAuthority("CN=Hostname Rejection Test Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", root, server: true);
        await using var server = new LocalTlsServer(serverCertificate, "127.0.0.1");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = server.Url,
            MaxRetries = 0,
            Tls = new SchemaRegistryTlsConfig { CaCertificate = root }
        });

        Func<Task> request = async () => _ = await client.GetAllSubjectsAsync();
        await Assert.That(request).Throws<HttpRequestException>();
    }

    [Test]
    [Arguments(ClientCredentialSource.InMemory)]
    [Arguments(ClientCredentialSource.PemFiles)]
    [Arguments(ClientCredentialSource.PemStrings)]
    [Arguments(ClientCredentialSource.Pfx)]
    public async Task MutualTls_PresentsConfiguredClientCertificate(ClientCredentialSource source)
    {
        const string Password = "schema-registry-test-password";
        using X509Certificate2 root = CreateCertificateAuthority($"CN={source} Mutual TLS Test Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", root, server: true);
        using X509Certificate2 clientCertificate = CreateLeafCertificate(
            $"CN=Dekaf {source} Test Client",
            root,
            server: false,
            out string clientPrivateKeyPem);
        string directory = CreateTemporaryDirectory();
        try
        {
            SchemaRegistryTlsConfig tls = await CreateClientTlsConfigAsync(
                source,
                root,
                clientCertificate,
                clientPrivateKeyPem,
                directory,
                Password);
            await using var server = new LocalTlsServer(
                serverCertificate,
                "localhost",
                requireClientCertificate: true,
                trustedClientRoot: root);
            using var client = new SchemaRegistryClient(new SchemaRegistryConfig
            {
                Url = server.Url,
                Tls = tls
            });

            _ = await SendAsync(client, server);

            await Assert.That(server.SawClientCertificate).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task CustomIntermediateCa_AuthenticatesAsExplicitTrustAnchor()
    {
        using X509Certificate2 root = CreateCertificateAuthority("CN=Intermediate Anchor Root");
        using X509Certificate2 intermediate = CreateCertificateAuthority("CN=Explicit Intermediate Anchor", root);
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", intermediate, server: true);
        await using var server = new LocalTlsServer(serverCertificate, "localhost");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = server.Url,
            Tls = new SchemaRegistryTlsConfig { CaCertificate = intermediate }
        });

        IReadOnlyList<string> subjects = await SendAsync(client, server);

        await Assert.That(subjects).IsEmpty();
        await server.Completion;
    }

    [Test]
    public async Task MutualTls_PfxPresentsIntermediateCertificateChain()
    {
        const string Password = "schema-registry-test-password";
        using X509Certificate2 root = CreateCertificateAuthority("CN=Mutual TLS Chain Root");
        using X509Certificate2 intermediate = CreateCertificateAuthority("CN=Mutual TLS Chain Intermediate", root);
        using X509Certificate2 publicIntermediate = LoadCertificate(intermediate.RawData);
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", root, server: true);
        using X509Certificate2 clientCertificate = CreateLeafCertificate("CN=Chained Client", intermediate, server: false);
        string directory = CreateTemporaryDirectory();
        string pfxPath = Path.Combine(directory, "client-chain.pfx");
        try
        {
            var collection = new X509Certificate2Collection
            {
                clientCertificate,
                publicIntermediate
            };
            await File.WriteAllBytesAsync(pfxPath, collection.Export(X509ContentType.Pkcs12, Password)!);
            await using var server = new LocalTlsServer(
                serverCertificate,
                "localhost",
                requireClientCertificate: true,
                trustedClientRoot: root);
            using var client = new SchemaRegistryClient(new SchemaRegistryConfig
            {
                Url = server.Url,
                Tls = new SchemaRegistryTlsConfig
                {
                    CaCertificate = root,
                    ClientCertificatePath = pfxPath,
                    ClientCertificatePassword = Password
                }
            });

            _ = await SendAsync(client, server);

            await Assert.That(server.SawClientCertificate).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task MutualTls_RejectsMissingClientCertificate()
    {
        using X509Certificate2 root = CreateCertificateAuthority("CN=Required Mutual TLS Test Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", root, server: true);
        await using var server = new LocalTlsServer(
            serverCertificate,
            "localhost",
            requireClientCertificate: true,
            trustedClientRoot: root);
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = server.Url,
            MaxRetries = 0,
            Tls = new SchemaRegistryTlsConfig { CaCertificate = root }
        });

        Func<Task> request = async () => _ = await client.GetAllSubjectsAsync();
        await Assert.That(request).Throws<HttpRequestException>();
        await Assert.That(async () => await server.Completion).Throws<AuthenticationException>();
    }

    [Test]
    public async Task MutualTls_RejectsUntrustedClientCertificate()
    {
        using X509Certificate2 trustedRoot = CreateCertificateAuthority("CN=Trusted Mutual TLS Root");
        using X509Certificate2 untrustedRoot = CreateCertificateAuthority("CN=Untrusted Mutual TLS Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", trustedRoot, server: true);
        using X509Certificate2 clientCertificate = CreateLeafCertificate("CN=Untrusted Client", untrustedRoot, server: false);
        await using var server = new LocalTlsServer(
            serverCertificate,
            "localhost",
            requireClientCertificate: true,
            trustedClientRoot: trustedRoot);
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = server.Url,
            MaxRetries = 0,
            Tls = new SchemaRegistryTlsConfig
            {
                CaCertificate = trustedRoot,
                ClientCertificate = clientCertificate
            }
        });

        Func<Task> request = async () => _ = await client.GetAllSubjectsAsync();
        await Assert.That(request).Throws<HttpRequestException>();
        await Assert.That(async () => await server.Completion).Throws<AuthenticationException>();
    }

    [Test]
    public async Task CertificateFileRotation_NewClientUsesUpdatedTrust()
    {
        using X509Certificate2 firstRoot = CreateCertificateAuthority("CN=Rotation First Root");
        using X509Certificate2 secondRoot = CreateCertificateAuthority("CN=Rotation Second Root");
        using X509Certificate2 firstServerCertificate = CreateLeafCertificate("CN=localhost", firstRoot, server: true);
        using X509Certificate2 secondServerCertificate = CreateLeafCertificate("CN=localhost", secondRoot, server: true);
        string directory = CreateTemporaryDirectory();
        string caPath = Path.Combine(directory, "ca.pem");
        try
        {
            await File.WriteAllTextAsync(caPath, firstRoot.ExportCertificatePem());
            await using (var server = new LocalTlsServer(firstServerCertificate, "localhost"))
            using (SchemaRegistryClient client = CreateFileTrustClient(server.Url, caPath))
            {
                _ = await SendAsync(client, server);
            }

            await File.WriteAllTextAsync(caPath, secondRoot.ExportCertificatePem());
            await using (var server = new LocalTlsServer(secondServerCertificate, "localhost"))
            using (SchemaRegistryClient client = CreateFileTrustClient(server.Url, caPath))
            {
                _ = await SendAsync(client, server);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Failover_PreservesTlsAndAuthentication()
    {
        using X509Certificate2 root = CreateCertificateAuthority("CN=Failover Test Root");
        using X509Certificate2 serverCertificate = CreateLeafCertificate("CN=localhost", root, server: true);
        await using var rejectingEndpoint = new RejectingTlsEndpoint();
        await using var server = new LocalTlsServer(serverCertificate, "localhost");
        using var client = new SchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = rejectingEndpoint.Url,
            Urls = [rejectingEndpoint.Url, server.Url],
            BasicAuthUserInfo = "user:pass",
            RequestTimeoutMs = 5_000,
            Tls = new SchemaRegistryTlsConfig { CaCertificate = root }
        });

        _ = await SendAsync(client, server);

        await Assert.That(server.RequestText).Contains("Authorization: Basic dXNlcjpwYXNz");
    }

    private static SchemaRegistryClient CreateFileTrustClient(string url, string caPath)
    {
        return new(new SchemaRegistryConfig
        {
            Url = url,
            Tls = new SchemaRegistryTlsConfig { CaCertificatePath = caPath }
        });
    }

    private static async Task<SchemaRegistryTlsConfig> CreateClientTlsConfigAsync(
        ClientCredentialSource source,
        X509Certificate2 root,
        X509Certificate2 clientCertificate,
        string clientPrivateKeyPem,
        string directory,
        string password)
    {
        switch (source)
        {
            case ClientCredentialSource.InMemory:
                return new SchemaRegistryTlsConfig
                {
                    CaCertificate = root,
                    ClientCertificate = clientCertificate
                };
            case ClientCredentialSource.PemFiles:
                string certificatePath = Path.Combine(directory, "client.pem");
                string keyPath = Path.Combine(directory, "client-key.pem");
                await File.WriteAllTextAsync(certificatePath, clientCertificate.ExportCertificatePem());
                await File.WriteAllTextAsync(keyPath, clientPrivateKeyPem);
                return new SchemaRegistryTlsConfig
                {
                    CaCertificate = root,
                    ClientCertificatePath = certificatePath,
                    ClientPrivateKeyPath = keyPath
                };
            case ClientCredentialSource.PemStrings:
                return new SchemaRegistryTlsConfig
                {
                    CaCertificate = root,
                    ClientCertificatePem = clientCertificate.ExportCertificatePem(),
                    ClientPrivateKeyPem = clientPrivateKeyPem
                };
            case ClientCredentialSource.Pfx:
                string pfxPath = Path.Combine(directory, "client.pfx");
                await File.WriteAllBytesAsync(pfxPath, clientCertificate.Export(X509ContentType.Pfx, password));
                return new SchemaRegistryTlsConfig
                {
                    CaCertificate = root,
                    ClientCertificatePath = pfxPath,
                    ClientCertificatePassword = password
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(source));
        }
    }

    private static async Task<IReadOnlyList<string>> SendAsync(
        SchemaRegistryClient client,
        LocalTlsServer server)
    {
        Task<IReadOnlyList<string>> request = client.GetAllSubjectsAsync();
        if (await Task.WhenAny(request, server.Completion) == server.Completion && server.Completion.IsFaulted)
        {
            await server.Completion;
        }

        return await request;
    }

    private static X509Certificate2 CreateCertificateAuthority(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateCertificateAuthority(string subject, X509Certificate2 issuer)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using X509Certificate2 certificate = request.Create(
            issuer,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(14),
            CreateSerialNumber());
        return AttachPlatformSafePrivateKey(certificate, key);
    }

    private static X509Certificate2 CreateLeafCertificate(
        string subject,
        X509Certificate2 issuer,
        bool server)
    {
        return CreateLeafCertificateCore(subject, issuer, server, exportPrivateKey: false, out _);
    }

    private static X509Certificate2 CreateLeafCertificate(
        string subject,
        X509Certificate2 issuer,
        bool server,
        out string privateKeyPem)
    {
        X509Certificate2 certificate = CreateLeafCertificateCore(
            subject,
            issuer,
            server,
            exportPrivateKey: true,
            out string? exportedPrivateKeyPem);
        privateKeyPem = exportedPrivateKeyPem!;
        return certificate;
    }

    private static X509Certificate2 CreateLeafCertificateCore(
        string subject,
        X509Certificate2 issuer,
        bool server,
        bool exportPrivateKey,
        out string? privateKeyPem)
    {
        using var key = RSA.Create(2048);
        privateKeyPem = exportPrivateKey ? key.ExportPkcs8PrivateKeyPem() : null;
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")],
            true));

        if (server)
        {
            var subjectAlternativeName = new SubjectAlternativeNameBuilder();
            subjectAlternativeName.AddDnsName("localhost");
            request.CertificateExtensions.Add(subjectAlternativeName.Build());
        }

        using X509Certificate2 certificate = request.Create(
            issuer,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(7),
            CreateSerialNumber());
        return AttachPlatformSafePrivateKey(certificate, key);
    }

    private static byte[] CreateSerialNumber()
    {
        byte[] serialNumber = RandomNumberGenerator.GetBytes(16);
        serialNumber[0] &= 0x7f;
        serialNumber[0] |= 0x01;
        return serialNumber;
    }

    private static X509Certificate2 AttachPlatformSafePrivateKey(X509Certificate2 certificate, RSA key)
    {
        using X509Certificate2 certificateWithKey = certificate.CopyWithPrivateKey(key);
        byte[] pfx = certificateWithKey.Export(X509ContentType.Pfx);
        try
        {
            const X509KeyStorageFlags Flags = X509KeyStorageFlags.Exportable |
                                              X509KeyStorageFlags.PersistKeySet |
                                              X509KeyStorageFlags.UserKeySet;
            return X509CertificateLoader.LoadPkcs12(pfx, password: null, Flags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static X509Certificate2 LoadCertificate(byte[] rawData)
    {
        return X509CertificateLoader.LoadCertificate(rawData);
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dekaf-schema-registry-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public enum ClientCredentialSource
    {
        InMemory,
        PemFiles,
        PemStrings,
        Pfx
    }

    private sealed class LocalTlsServer : IAsyncDisposable
    {
        private static readonly byte[] s_response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n[]");

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private readonly X509Certificate2 _serverCertificate;
        private readonly bool _requireClientCertificate;
        private readonly X509Certificate2? _trustedClientRoot;

        internal LocalTlsServer(
            X509Certificate2 serverCertificate,
            string urlHost,
            bool requireClientCertificate = false,
            X509Certificate2? trustedClientRoot = null)
        {
            _serverCertificate = serverCertificate;
            _requireClientCertificate = requireClientCertificate;
            _trustedClientRoot = trustedClientRoot;
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"https://{urlHost}:{port}";
            Completion = ServeAsync();
        }

        internal string Url
        {
            get;
        }
        internal Task Completion
        {
            get;
        }
        internal bool SawClientCertificate
        {
            get; private set;
        }
        internal string? RequestText
        {
            get; private set;
        }

        private async Task ServeAsync()
        {
            using TcpClient tcpClient = await _listener.AcceptTcpClientAsync(_stopping.Token);
            // This server handles one connection. Refuse HTTP retries instead of leaving
            // them queued without a handler after a rejected TLS handshake.
            _listener.Stop();
            await using var stream = new SslStream(
                tcpClient.GetStream(),
                leaveInnerStreamOpen: false,
                (_, certificate, chain, _) => ValidateClientCertificate(certificate, chain));
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _serverCertificate,
                ClientCertificateRequired = _requireClientCertificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, _stopping.Token);

            byte[] buffer = new byte[4096];
            int received = 0;
            while (received < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(received), _stopping.Token);
                if (read == 0)
                {
                    return;
                }

                received += read;
                if (ContainsHeaderTerminator(buffer.AsSpan(0, received)))
                {
                    break;
                }
            }

            RequestText = Encoding.ASCII.GetString(buffer, 0, received);
            await stream.WriteAsync(s_response, _stopping.Token);
            await stream.FlushAsync(_stopping.Token);
        }

        private static bool ContainsHeaderTerminator(ReadOnlySpan<byte> bytes)
        {
            return bytes.IndexOf("\r\n\r\n"u8) >= 0;
        }

        private bool ValidateClientCertificate(X509Certificate? certificate, X509Chain? presentedChain)
        {
            SawClientCertificate = certificate is not null;
            if (!_requireClientCertificate)
            {
                return true;
            }

            if (certificate is null || _trustedClientRoot is null)
            {
                return false;
            }

            X509Certificate2? ownedCertificate = null;
            try
            {
                X509Certificate2 certificate2 = certificate as X509Certificate2 ??
                    (ownedCertificate = new X509Certificate2(certificate));
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(_trustedClientRoot);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2"));
                if (presentedChain is not null)
                {
                    for (int index = 1; index < presentedChain.ChainElements.Count; index++)
                    {
                        chain.ChainPolicy.ExtraStore.Add(presentedChain.ChainElements[index].Certificate);
                    }
                }

                return chain.Build(certificate2);
            }
            finally
            {
                ownedCertificate?.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            _listener.Stop();
            try
            {
                await Completion;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
            }
            finally
            {
                _stopping.Dispose();
            }
        }
    }

    private sealed class RejectingTlsEndpoint : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private readonly Task _completion;

        internal RejectingTlsEndpoint()
        {
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"https://localhost:{port}";
            _completion = RejectConnectionsAsync();
        }

        internal string Url
        {
            get;
        }

        private async Task RejectConnectionsAsync()
        {
            while (!_stopping.IsCancellationRequested)
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            _listener.Stop();
            try
            {
                await _completion;
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _stopping.Dispose();
            }
        }
    }
}
