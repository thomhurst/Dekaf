using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dekaf.Networking;
using Dekaf.Security;
using Dekaf.Tests.Unit.Networking;

namespace Dekaf.Tests.Unit.Security;

/// <summary>
/// Connects <see cref="KafkaConnection"/> to a loopback TLS server to check which certificates from
/// the configured files are sent to the server and trusted by the client.
/// </summary>
public sealed class TlsCertificateFileTests : IDisposable
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string Password = "file-password";

    private readonly string _directory = Directory.CreateTempSubdirectory("dekaf-tls-files-").FullName;
    private readonly X509Certificate2 _root = TestCertificateHelper.CreateCaCertificate("CN=Dekaf File Root");
    private readonly X509Certificate2 _otherRoot = TestCertificateHelper.CreateCaCertificate("CN=Dekaf Other Root");
    private readonly X509Certificate2 _intermediate;
    private readonly X509Certificate2 _client;
    private readonly X509Certificate2 _server;

    public TlsCertificateFileTests()
    {
        _intermediate = TestCertificateHelper.CreateCaCertificate("CN=Dekaf File Intermediate", _root);
        _client = TestCertificateHelper.CreateSignedCertificate("CN=client", _intermediate, ClientAuthOid);

        // Schannel cannot use the ephemeral key of a newly created certificate.
        using X509Certificate2 server = TestCertificateHelper.CreateSignedCertificate("CN=broker", _root, ServerAuthOid);
        _server = X509CertificateLoader.LoadPkcs12(server.Export(X509ContentType.Pfx), password: null);
    }

    public enum ClientFile
    {
        Pem,
        EncryptedPem,
        Pfx,
        PfxWithClientLast
    }

    public enum CaFile
    {
        Pem,
        PemBundle,
        DerCrt,
        DerCer,
        Pkcs12RootFirst,
        Pkcs12RootLast
    }

    public void Dispose()
    {
        _root.Dispose();
        _otherRoot.Dispose();
        _intermediate.Dispose();
        _client.Dispose();
        _server.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    [Arguments(ClientFile.Pem)]
    [Arguments(ClientFile.EncryptedPem)]
    [Arguments(ClientFile.Pfx)]
    [Arguments(ClientFile.PfxWithClientLast)]
    [Timeout(30_000)]
    public async Task ClientFileWithIntermediate_SendsIntermediate(ClientFile file, CancellationToken cancellationToken)
    {
        TlsConfig config = WriteClientFile(file, _client, _intermediate);

        ReceivedCertificates received = await ConnectAsync(config, cancellationToken);

        await Assert.That(received.Client).IsEqualTo(_client.Thumbprint);
        await Assert.That(received.Others).IsEquivalentTo([_intermediate.Thumbprint]);
        await Assert.That(received.IsValidWithOnlyRootTrusted).IsTrue();
    }

    [Test]
    [Arguments(ClientFile.Pem)]
    [Arguments(ClientFile.EncryptedPem)]
    [Arguments(ClientFile.Pfx)]
    [Timeout(30_000)]
    public async Task ClientFileWithoutIntermediate_SendsClientCertificate(ClientFile file, CancellationToken cancellationToken)
    {
        using X509Certificate2 client = TestCertificateHelper.CreateSignedCertificate("CN=direct", _root, ClientAuthOid);
        TlsConfig config = WriteClientFile(file, client);

        ReceivedCertificates received = await ConnectAsync(config, cancellationToken);

        await Assert.That(received.Client).IsEqualTo(client.Thumbprint);
        await Assert.That(received.Others).IsEmpty();
        await Assert.That(received.IsValidWithOnlyRootTrusted).IsTrue();
    }

    [Test]
    [Timeout(30_000)]
    public async Task InMemoryClientCertificate_IsSentAndNotDisposed(CancellationToken cancellationToken)
    {
        using X509Certificate2 client = X509CertificateLoader.LoadPkcs12(
            _client.Export(X509ContentType.Pfx),
            password: null);

        ReceivedCertificates received = await ConnectAsync(
            new TlsConfig { ClientCertificate = client, ValidateServerCertificate = false },
            cancellationToken);

        await Assert.That(received.Client).IsEqualTo(_client.Thumbprint);
        await Assert.That(client.Handle).IsNotEqualTo(IntPtr.Zero);
    }

    [Test]
    [Timeout(30_000)]
    public async Task ReplacedClientFile_IsReadByTheNextConnection(CancellationToken cancellationToken)
    {
        using X509Certificate2 nextIntermediate =
            TestCertificateHelper.CreateCaCertificate("CN=Dekaf Next Intermediate", _root);
        using X509Certificate2 nextClient =
            TestCertificateHelper.CreateSignedCertificate("CN=next-client", nextIntermediate, ClientAuthOid);

        TlsConfig config = WriteClientFile(ClientFile.Pem, _client, _intermediate);
        ReceivedCertificates first = await ConnectAsync(config, cancellationToken);
        WriteClientFile(ClientFile.Pem, nextClient, nextIntermediate);
        ReceivedCertificates second = await ConnectAsync(config, cancellationToken);

        await Assert.That(first.Client).IsEqualTo(_client.Thumbprint);
        await Assert.That(second.Client).IsEqualTo(nextClient.Thumbprint);
        await Assert.That(second.Others).IsEquivalentTo([nextIntermediate.Thumbprint]);
    }

    [Test]
    [Arguments(CaFile.Pem)]
    [Arguments(CaFile.PemBundle)]
    [Arguments(CaFile.DerCrt)]
    [Arguments(CaFile.DerCer)]
    [Arguments(CaFile.Pkcs12RootFirst)]
    [Arguments(CaFile.Pkcs12RootLast)]
    [Timeout(30_000)]
    public async Task CaFile_IsTrusted(CaFile file, CancellationToken cancellationToken)
    {
        var config = new TlsConfig
        {
            CaCertificatePath = WriteCaFile(file),
            ValidateServerCertificateHostName = false
        };

        ReceivedCertificates received = await ConnectAsync(config, cancellationToken);

        await Assert.That(received.Client).IsNull();
    }

    [Test]
    [Arguments("empty.pem")]
    [Arguments("text.crt")]
    [Arguments("empty.p12")]
    [Timeout(30_000)]
    public async Task CaFileWithoutCertificate_FailsWithPath(string fileName, CancellationToken cancellationToken)
    {
        string path = WriteFileWithoutCertificate(fileName);

        Dekaf.Errors.AuthenticationException? exception =
            await Assert.ThrowsAsync<Dekaf.Errors.AuthenticationException>(async () => await ConnectAsync(
                new TlsConfig { CaCertificatePath = path },
                cancellationToken));

        await Assert.That(exception!.Message).Contains("No certificate was found");
        await Assert.That(exception.Message).Contains(path);
        await Assert.That(exception.IsRetriable).IsFalse();
    }

    [Test]
    [Arguments("invalid.pem")]
    [Arguments("text.p12")]
    [Arguments("password.p12")]
    [Timeout(30_000)]
    public async Task UnreadableCaFile_FailsWithPath(string fileName, CancellationToken cancellationToken)
    {
        string path = WriteUnreadableCaFile(fileName);

        Dekaf.Errors.AuthenticationException? exception =
            await Assert.ThrowsAsync<Dekaf.Errors.AuthenticationException>(async () => await ConnectAsync(
                new TlsConfig { CaCertificatePath = path },
                cancellationToken));

        await Assert.That(exception!.Message).Contains("could not be read");
        await Assert.That(exception.Message).Contains(path);
        await Assert.That(exception.InnerException).IsAssignableTo<CryptographicException>();
        await Assert.That(exception.IsRetriable).IsFalse();
    }

    // Both test targets load a modern asset, so call the netstandard2.0 build directly.
    [Test]
    public async Task NetStandardAsset_LoadsEveryCaFileFormat()
    {
        var loadContext = new AssemblyLoadContext("netstandard-tls-files", isCollectible: true);
        try
        {
            Assembly assembly = loadContext.LoadFromAssemblyPath(
                Path.Combine(AppContext.BaseDirectory, "compatibility", "netstandard2.0", "Dekaf.dll"));
            MethodInfo load = assembly.GetType("Dekaf.Networking.TlsCertificateLoader", throwOnError: true)!
                .GetMethod("LoadCaCertificates", BindingFlags.Static | BindingFlags.NonPublic)!;

            foreach (CaFile file in Enum.GetValues<CaFile>())
            {
                var certificates = (X509Certificate2Collection)load.Invoke(null, [WriteCaFile(file)])!;
                try
                {
                    await Assert.That(certificates.Select(certificate => certificate.Thumbprint))
                        .Contains(_root.Thumbprint);
                }
                finally
                {
                    TlsCertificateLoader.DisposeAll(certificates);
                }
            }

            foreach (string fileName in (string[])["empty.pem", "text.crt", "empty.p12"])
            {
                string path = WriteFileWithoutCertificate(fileName);
                TargetInvocationException? exception = await Assert.That(() => load.Invoke(null, [path]))
                    .Throws<TargetInvocationException>();
                await Assert.That(exception!.InnerException!.Message).Contains(path);
            }

            foreach (string fileName in (string[])["invalid.pem", "text.p12", "password.p12"])
            {
                string path = WriteUnreadableCaFile(fileName);
                TargetInvocationException? exception = await Assert.That(() => load.Invoke(null, [path]))
                    .Throws<TargetInvocationException>();
                await Assert.That(exception!.InnerException!.Message).Contains(path);
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }

    private async Task<ReceivedCertificates> ConnectAsync(TlsConfig config, CancellationToken cancellationToken)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<ReceivedCertificates> server = AcceptAsync(listener, cancellationToken);

        var connection = new KafkaConnection(
            IPAddress.Loopback.ToString(),
            ((IPEndPoint)listener.LocalEndpoint).Port,
            options: new ConnectionOptions
            {
                // These tests check the client certificate, except where a CA file is configured.
                TlsConfig = config.CaCertificatePath is null ? WithoutServerValidation(config) : config,
                ConnectionTimeout = TimeSpan.FromSeconds(20)
            });
        X509Certificate2[] loaded;
        try
        {
            await connection.ConnectAsync(cancellationToken);
            loaded = [.. GetLoaded(connection, "_loadedClientCertificates"), .. GetLoaded(connection, "_loadedCaCertificates")];
        }
        finally
        {
            await connection.DisposeAsync();

            // When the client fails, its exception is the result; the server only sees a cut handshake.
            await ((Task)server).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await Assert.That(loaded.All(certificate => certificate.Handle == IntPtr.Zero)).IsTrue();
        await Assert.That(loaded.Length > 0).IsEqualTo(config.ClientCertificate is null);
        return await server;
    }

    private static X509Certificate2Collection GetLoaded(KafkaConnection connection, string fieldName)
    {
        FieldInfo field = typeof(KafkaConnection).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{fieldName} was not found.");
        return (X509Certificate2Collection?)field.GetValue(connection) ?? [];
    }

    private static TlsConfig WithoutServerValidation(TlsConfig config)
    {
        return new TlsConfig
        {
            ClientCertificate = config.ClientCertificate,
            ClientCertificatePath = config.ClientCertificatePath,
            ClientKeyPath = config.ClientKeyPath,
            ClientKeyPassword = config.ClientKeyPassword,
            ValidateServerCertificate = false
        };
    }

    private async Task<ReceivedCertificates> AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var stream = new SslStream(client.GetStream());
        var received = new ReceivedCertificates(Client: null, Others: [], IsValidWithOnlyRootTrusted: false);

#pragma warning disable CA5359 // The server accepts every client so that the test can check what it received.
        await stream.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = _server,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, certificate, chain, _) =>
                {
                    if (certificate is not null)
                    {
                        received = Describe(certificate, chain!);
                    }

                    return true;
                }
            },
            cancellationToken);
#pragma warning restore CA5359

        byte[] length = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(length, cancellationToken);
        byte[] request = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
        await stream.ReadExactlyAsync(request, cancellationToken);
        await stream.WriteAsync(
            KafkaConnectionTests.BuildApiVersionsV3ResponseFrame(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4))),
            cancellationToken);

        try
        {
            // Stay connected until the client closes.
            _ = await stream.ReadAsync(length, cancellationToken);
        }
        catch (IOException)
        {
        }

        return received;
    }

    private ReceivedCertificates Describe(X509Certificate certificate, X509Chain handshakeChain)
    {
        using X509Certificate2 client = TestCertificateHelper.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;

        // SslStream passes the certificates that the peer sent in ExtraStore.
        chain.ChainPolicy.ExtraStore.AddRange(handshakeChain.ChainPolicy.ExtraStore);
        string[] others = handshakeChain.ChainPolicy.ExtraStore
            .Select(extra => extra.Thumbprint)
            .Where(thumbprint => thumbprint != client.Thumbprint)
            .ToArray();
        return new ReceivedCertificates(client.Thumbprint, others, chain.Build(client));
    }

    private TlsConfig WriteClientFile(ClientFile file, X509Certificate2 client, X509Certificate2? intermediate = null)
    {
        using X509Certificate2? publicIntermediate = intermediate is null
            ? null
            : TestCertificateHelper.LoadCertificate(intermediate.RawData);

        if (file is ClientFile.Pfx or ClientFile.PfxWithClientLast)
        {
            var certificates = new X509Certificate2Collection(client);
            if (publicIntermediate is not null)
            {
                certificates.Insert(file == ClientFile.Pfx ? 1 : 0, publicIntermediate);
            }

            string pfxPath = Path.Combine(_directory, "client.pfx");
            File.WriteAllBytes(pfxPath, certificates.Export(X509ContentType.Pfx, Password)!);
            return new TlsConfig { ClientCertificatePath = pfxPath, ClientKeyPassword = Password };
        }

        string certificatePath = Path.Combine(_directory, "client.pem");
        string keyPath = Path.Combine(_directory, "client.key");
        File.WriteAllText(
            certificatePath,
            client.ExportCertificatePem() + "\n" + publicIntermediate?.ExportCertificatePem());

        using RSA key = client.GetRSAPrivateKey()!;
        bool isEncrypted = file == ClientFile.EncryptedPem;
        File.WriteAllText(
            keyPath,
            isEncrypted
                ? key.ExportEncryptedPkcs8PrivateKeyPem(
                    Password,
                    new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1_000))
                : key.ExportPkcs8PrivateKeyPem());
        return new TlsConfig
        {
            ClientCertificatePath = certificatePath,
            ClientKeyPath = keyPath,
            ClientKeyPassword = isEncrypted ? Password : null
        };
    }

    private string WriteCaFile(CaFile file)
    {
        using X509Certificate2 root = TestCertificateHelper.LoadCertificate(_root.RawData);
        using X509Certificate2 otherRoot = TestCertificateHelper.LoadCertificate(_otherRoot.RawData);
        (string extension, byte[] content) = file switch
        {
            CaFile.Pem => (".pem", System.Text.Encoding.ASCII.GetBytes(root.ExportCertificatePem())),
            CaFile.PemBundle => (".pem", System.Text.Encoding.ASCII.GetBytes(
                otherRoot.ExportCertificatePem() + "\n" + root.ExportCertificatePem())),
            CaFile.DerCrt => (".crt", root.RawData),
            CaFile.DerCer => (".cer", root.RawData),
            CaFile.Pkcs12RootFirst => (".p12", ExportPkcs12(root, otherRoot)),
            CaFile.Pkcs12RootLast => (".pfx", ExportPkcs12(otherRoot, root)),
            _ => throw new ArgumentOutOfRangeException(nameof(file))
        };

        string path = Path.Combine(_directory, file + extension);
        File.WriteAllBytes(path, content);
        return path;
    }

    private string WriteFileWithoutCertificate(string fileName)
    {
        string path = Path.Combine(_directory, fileName);
        File.WriteAllBytes(path, fileName switch
        {
            "empty.pem" => [],
            "text.crt" => "not a certificate"u8.ToArray(),
            _ => ExportPkcs12()
        });
        return path;
    }

    private string WriteUnreadableCaFile(string fileName)
    {
        string path = Path.Combine(_directory, fileName);
        File.WriteAllBytes(path, fileName switch
        {
            "invalid.pem" => "-----BEGIN CERTIFICATE-----\nAQID\n-----END CERTIFICATE-----\n"u8.ToArray(),
            "text.p12" => "not a certificate"u8.ToArray(),
            _ => _root.Export(X509ContentType.Pfx, "password")
        });
        return path;
    }

    private static byte[] ExportPkcs12(params X509Certificate2[] certificates)
    {
        return new X509Certificate2Collection(certificates).Export(X509ContentType.Pfx)!;
    }

    private sealed record ReceivedCertificates(string? Client, string[] Others, bool IsValidWithOnlyRootTrusted);
}
