using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Dekaf.Errors;
using Dekaf.SchemaRegistry;
using Dekaf.Tests.Unit.Security;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryHttpPipelineTests
{
    [Test]
    public async Task Client_CustomHandler_AppliesHeadersAndDefaultUserAgent()
    {
        var handler = new TrackingHandler();
        using var client = new SchemaRegistryClient(
            new SchemaRegistryConfig
            {
                Url = "http://schema-registry.local",
                DefaultHeaders = new Dictionary<string, string> { ["X-Tenant"] = "dekaf" }
            },
            handler);

        _ = await client.GetAllSubjectsAsync();

        await Assert.That(handler.LastRequest).IsNotNull();
        await Assert.That(handler.LastRequest!.Headers.GetValues("X-Tenant").Single()).IsEqualTo("dekaf");
        await Assert.That(handler.LastRequest.Headers.GetValues("Confluent-Accept-Unknown-Properties").Single())
            .IsEqualTo("true");
        await Assert.That(handler.LastRequest.Headers.UserAgent.ToString()).StartsWith("Dekaf.SchemaRegistry/");
    }

    [Test]
    public async Task Client_CustomUserAgent_ReplacesDefault()
    {
        var handler = new TrackingHandler();
        using var client = new SchemaRegistryClient(
            new SchemaRegistryConfig
            {
                Url = "http://schema-registry.local",
                UserAgent = "enterprise-client/2.0"
            },
            handler);

        _ = await client.GetAllSubjectsAsync();

        await Assert.That(handler.LastRequest!.Headers.UserAgent.ToString()).IsEqualTo("enterprise-client/2.0");
    }

    [Test]
    public async Task Client_CallerOwnedHandler_IsNotDisposed()
    {
        var handler = new TrackingHandler();
        var client = new SchemaRegistryClient(NewConfig(), handler);

        client.Dispose();

        await Assert.That(handler.IsDisposed).IsFalse();
    }

    [Test]
    public async Task Client_FactoryHandler_IsDisposed()
    {
        var handler = new TrackingHandler();
        var client = new SchemaRegistryClient(NewConfig(), () => handler);

        client.Dispose();

        await Assert.That(handler.IsDisposed).IsTrue();
    }

    [Test]
    public async Task Client_ConstructorFailure_DisposesOnlyFactoryOwnedHandler()
    {
        var factoryHandler = new TrackingHandler();
        var callerHandler = new TrackingHandler();
        var invalidConfig = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            DefaultHeaders = new Dictionary<string, string> { ["Content-Type"] = "application/json" }
        };

        await Assert.That(() => new SchemaRegistryClient(invalidConfig, () => factoryHandler))
            .Throws<ArgumentException>();
        await Assert.That(() => new SchemaRegistryClient(invalidConfig, callerHandler))
            .Throws<ArgumentException>();
        await Assert.That(factoryHandler.IsDisposed).IsTrue();
        await Assert.That(callerHandler.IsDisposed).IsFalse();
    }

    [Test]
    public async Task Client_CustomHandlerFailure_Propagates()
    {
        using var client = new SchemaRegistryClient(NewConfig(), new ThrowingHandler());

        await Assert.That(SendAsync)
            .Throws<InvalidOperationException>()
            .WithMessage("handler failure");

        async Task SendAsync()
        {
            _ = await client.GetAllSubjectsAsync();
        }
    }

    [Test]
    public async Task Client_InfiniteTimeout_RemainsSupported()
    {
        using var client = new SchemaRegistryClient(
            new SchemaRegistryConfig
            {
                Url = "http://schema-registry.local",
                RequestTimeoutMs = -1
            },
            new TrackingHandler());

        IReadOnlyList<string> subjects = await client.GetAllSubjectsAsync();

        await Assert.That(subjects).IsEmpty();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-2)]
    public async Task Config_InvalidTimeout_IsRejected(int requestTimeoutMs)
    {
        var config = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            RequestTimeoutMs = requestTimeoutMs
        };

        await Assert.That(() => new SchemaRegistryClient(config, new TrackingHandler()))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Config_LatestCacheTtlBelowMinusOne_IsRejected()
    {
        var config = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            LatestCacheTtlSecs = -2
        };

        await Assert.That(() => new SchemaRegistryClient(config, new TrackingHandler()))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Config_ContentHeader_IsRejected()
    {
        var config = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            DefaultHeaders = new Dictionary<string, string> { ["Content-Type"] = "application/json" }
        };

        await Assert.That(() => new SchemaRegistryClient(config, new TrackingHandler()))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Config_AcceptHeader_IsRejected()
    {
        var config = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            DefaultHeaders = new Dictionary<string, string> { ["Accept"] = "application/json" }
        };

        await Assert.That(() => new SchemaRegistryClient(config, new TrackingHandler()))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Config_AcceptUnknownPropertiesHeader_IsRejected()
    {
        var config = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            DefaultHeaders = new Dictionary<string, string>
            {
                ["Confluent-Accept-Unknown-Properties"] = "false"
            }
        };

        await Assert.That(() => new SchemaRegistryClient(config, new TrackingHandler()))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Config_CustomPipeline_RejectsTlsAndProxySettings()
    {
        var tlsConfig = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            Tls = new SchemaRegistryTlsConfig()
        };
        var proxyConfig = new SchemaRegistryConfig
        {
            Url = "http://schema-registry.local",
            UseProxy = false
        };

        await Assert.That(() => new SchemaRegistryClient(tlsConfig, new TrackingHandler()))
            .Throws<ArgumentException>();
        await Assert.That(() => new SchemaRegistryClient(proxyConfig, new TrackingHandler()))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task DefaultPipeline_ConfiguresProxy()
    {
        var proxy = new WebProxy("http://proxy.local:8080");
        using HttpMessageHandler handler = SchemaRegistryClient.CreateConfiguredHttpHandler(new SchemaRegistryConfig
        {
            Url = "https://schema-registry.local",
            Proxy = proxy
        });

        SocketsHttpHandler socketsHandler = UnwrapSocketsHandler(handler);
        await Assert.That(socketsHandler.UseProxy).IsTrue();
        await Assert.That(socketsHandler.Proxy).IsSameReferenceAs(proxy);
    }

    [Test]
    public async Task DefaultPipeline_WiresCertificateCallback()
    {
        RemoteCertificateValidationCallback callback = static (_, _, _, errors) => errors == SslPolicyErrors.None;
        using HttpMessageHandler handler = SchemaRegistryClient.CreateConfiguredHttpHandler(new SchemaRegistryConfig
        {
            Url = "https://schema-registry.local",
            Tls = new SchemaRegistryTlsConfig { RemoteCertificateValidationCallback = callback }
        });

        SocketsHttpHandler socketsHandler = UnwrapSocketsHandler(handler);
        await Assert.That(socketsHandler.SslOptions.RemoteCertificateValidationCallback)
            .IsSameReferenceAs(callback);
    }

    [Test]
    public async Task DefaultPipeline_WiresClientCertificate()
    {
        using X509Certificate2 certificate = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Client");
        using HttpMessageHandler handler = SchemaRegistryClient.CreateConfiguredHttpHandler(new SchemaRegistryConfig
        {
            Url = "https://schema-registry.local",
            Tls = new SchemaRegistryTlsConfig { ClientCertificate = certificate }
        });

        X509CertificateCollection? certificates = UnwrapSocketsHandler(handler).SslOptions.ClientCertificates;
        await Assert.That(certificates).IsNotNull();
        await Assert.That(certificates!.Count).IsEqualTo(1);
        await Assert.That(certificates[0].GetCertHashString()).IsEqualTo(certificate.Thumbprint);
    }

    private static SchemaRegistryConfig NewConfig()
    {
        return new()
        {
            Url = "http://schema-registry.local"
        };
    }

    private static SocketsHttpHandler UnwrapSocketsHandler(HttpMessageHandler handler)
    {
        return handler switch
        {
            SocketsHttpHandler socketsHandler => socketsHandler,
            DelegatingHandler delegatingHandler when delegatingHandler.InnerHandler is SocketsHttpHandler socketsHandler =>
                socketsHandler,
            _ => throw new InvalidOperationException($"Unexpected handler type {handler.GetType().Name}.")
        };
    }

    [Test]
    public async Task SchemaLookup_UnreadableResponse_IsNotCausedByRecord()
    {
        // The handler answers with a JSON array instead of a schema.
        using var client = new SchemaRegistryClient(NewConfig(), new TrackingHandler());

        SchemaRegistryException? exception = await Assert.That(async () => await client.GetSchemaAsync(1))
            .Throws<SchemaRegistryException>();

        await Assert.That(exception!.InnerException).IsTypeOf<JsonException>();
        await Assert.That(((IRecordIndependentFailure)exception).IsRecordIndependent).IsTrue();
    }

    [Test]
    [Arguments("""{"error_code":50002,"message":"timed out"}""", 50002)]
    [Arguments("""{"message":"no healthy upstream"}""", 503)]
    [Arguments("no healthy upstream", 503)]
    public async Task SchemaLookup_ServiceUnavailable_IsTransient(string body, int expectedErrorCode)
    {
        var config = new SchemaRegistryConfig { Url = "http://registry.example", MaxRetries = 0 };
        using var client = new SchemaRegistryClient(config, new UnavailableHandler(body));

        SchemaRegistryException? exception = await Assert.That(async () => await client.GetSchemaAsync(1))
            .Throws<SchemaRegistryException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(expectedErrorCode);
        await Assert.That(((IRecordIndependentFailure)exception).IsTransient).IsTrue();
    }

    private sealed class UnavailableHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(body)
            });
        }
    }

    private sealed class TrackingHandler : HttpMessageHandler
    {
        internal HttpRequestMessage? LastRequest
        {
            get; private set;
        }
        internal bool IsDisposed
        {
            get; private set;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]")
            });
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("handler failure");
        }
    }
}

public sealed class SchemaRegistryCertificateMaterialTests
{
    [Test]
    public async Task Load_CaPem_LoadsEveryCertificate()
    {
        using X509Certificate2 first = TestCertificateHelper.CreateCaCertificate("CN=First CA");
        using X509Certificate2 second = TestCertificateHelper.CreateCaCertificate("CN=Second CA");
        using var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
        {
            CaCertificatePem = first.ExportCertificatePem() + Environment.NewLine + second.ExportCertificatePem()
        });

        await Assert.That(material.CaCertificates).IsNotNull();
        await Assert.That(material.CaCertificates!.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Load_CaCerPemBundle_LoadsEveryCertificate()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("dekaf-schema-registry-ca-cer-");
        try
        {
            using X509Certificate2 first = TestCertificateHelper.CreateCaCertificate("CN=First CER CA");
            using X509Certificate2 second = TestCertificateHelper.CreateCaCertificate("CN=Second CER CA");
            string path = Path.Combine(directory.FullName, "ca.cer");
            await File.WriteAllTextAsync(
                path,
                first.ExportCertificatePem() + Environment.NewLine + second.ExportCertificatePem());

            using var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                CaCertificatePath = path
            });

            await Assert.That(material.CaCertificates).IsNotNull();
            await Assert.That(material.CaCertificates!.Count).IsEqualTo(2);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Load_CaDirectory_UsesDeterministicFileOrder()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            using X509Certificate2 first = TestCertificateHelper.CreateCaCertificate("CN=First CA");
            using X509Certificate2 second = TestCertificateHelper.CreateCaCertificate("CN=Second CA");
            await File.WriteAllTextAsync(Path.Combine(directory, "b.pem"), second.ExportCertificatePem());
            await File.WriteAllTextAsync(Path.Combine(directory, "a.pem"), first.ExportCertificatePem());

            using var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                CaCertificatePath = directory
            });

            await Assert.That(material.CaCertificates![0].Thumbprint).IsEqualTo(first.Thumbprint);
            await Assert.That(material.CaCertificates[1].Thumbprint).IsEqualTo(second.Thumbprint);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Load_CrtFile_AcceptsDerEncoding()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            using X509Certificate2 certificate = TestCertificateHelper.CreateCaCertificate("CN=DER CA");
            string path = Path.Combine(directory, "ca.crt");
            await File.WriteAllBytesAsync(path, certificate.RawData);

            using var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                CaCertificatePath = path
            });

            await Assert.That(material.CaCertificates![0].Thumbprint).IsEqualTo(certificate.Thumbprint);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Load_CaDirectory_RejectsEmptyAndMalformedDirectories()
    {
        string emptyDirectory = CreateTemporaryDirectory();
        string malformedDirectory = CreateTemporaryDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(malformedDirectory, "bad.pem"), "not a certificate");
            var emptyConfig = new SchemaRegistryTlsConfig { CaCertificatePath = emptyDirectory };
            var malformedConfig = new SchemaRegistryTlsConfig { CaCertificatePath = malformedDirectory };

            await Assert.That(() => SchemaRegistryCertificateMaterial.Load(emptyConfig))
                .Throws<ArgumentException>();
            await Assert.That(() => SchemaRegistryCertificateMaterial.Load(malformedConfig))
                .Throws<Exception>();
        }
        finally
        {
            Directory.Delete(emptyDirectory, recursive: true);
            Directory.Delete(malformedDirectory, recursive: true);
        }
    }

    [Test]
    public async Task Load_CaDirectory_DoesNotIgnoreMalformedCandidateBesideValidCertificate()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            using X509Certificate2 certificate = TestCertificateHelper.CreateCaCertificate("CN=Valid CA");
            await File.WriteAllTextAsync(Path.Combine(directory, "a.pem"), certificate.ExportCertificatePem());
            await File.WriteAllTextAsync(Path.Combine(directory, "b.pem"), "not a certificate");
            var config = new SchemaRegistryTlsConfig { CaCertificatePath = directory };

            await Assert.That(() => SchemaRegistryCertificateMaterial.Load(config))
                .Throws<ArgumentException>();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Load_ClientPem_LoadsUnencryptedAndEncryptedKeys()
    {
        const string Password = "correct horse battery staple";
        using X509Certificate2 certificate = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Client");
        using RSA rsa = certificate.GetRSAPrivateKey()!;
        string certificatePem = certificate.ExportCertificatePem();
        string privateKeyPem = rsa.ExportPkcs8PrivateKeyPem();
        string encryptedPrivateKeyPem = rsa.ExportEncryptedPkcs8PrivateKeyPem(
            Password,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000));

        using var unencrypted = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
        {
            ClientCertificatePem = certificatePem,
            ClientPrivateKeyPem = privateKeyPem
        });
        using var encrypted = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
        {
            ClientCertificatePem = certificatePem,
            ClientPrivateKeyPem = encryptedPrivateKeyPem,
            ClientCertificatePassword = Password
        });

        await Assert.That(unencrypted.ClientCertificate!.HasPrivateKey).IsTrue();
        await Assert.That(encrypted.ClientCertificate!.HasPrivateKey).IsTrue();
    }

    [Test]
    public async Task Load_ClientPem_EmptyPassword_LoadsEncryptedKeyFromStringAndFiles()
    {
        const string Password = "";
        using X509Certificate2 certificate = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Empty Password Client");
        using RSA rsa = certificate.GetRSAPrivateKey()!;
        string certificatePem = certificate.ExportCertificatePem();
        string encryptedPrivateKeyPem = rsa.ExportEncryptedPkcs8PrivateKeyPem(
            Password,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10_000));
        string directory = CreateTemporaryDirectory();
        string certificatePath = Path.Combine(directory, "client.pem");
        string keyPath = Path.Combine(directory, "client.key");

        try
        {
            await File.WriteAllTextAsync(certificatePath, certificatePem);
            await File.WriteAllTextAsync(keyPath, encryptedPrivateKeyPem);

            using var inline = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                ClientCertificatePem = certificatePem,
                ClientPrivateKeyPem = encryptedPrivateKeyPem,
                ClientCertificatePassword = Password
            });
            using var files = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                ClientCertificatePath = certificatePath,
                ClientPrivateKeyPath = keyPath,
                ClientCertificatePassword = Password
            });

            await Assert.That(inline.ClientCertificate!.HasPrivateKey).IsTrue();
            await Assert.That(files.ClientCertificate!.HasPrivateKey).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Load_ClientPfx_ValidatesPassword()
    {
        const string Password = "pfx-password";
        string path = Path.Combine(CreateTemporaryDirectory(), "client.pfx");
        try
        {
            using X509Certificate2 certificate = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=PFX Client");
            await File.WriteAllBytesAsync(path, certificate.Export(X509ContentType.Pfx, Password));

            using var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                ClientCertificatePath = path,
                ClientCertificatePassword = Password
            });
            await Assert.That(material.ClientCertificate!.HasPrivateKey).IsTrue();
            await Assert.That(() => SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                ClientCertificatePath = path,
                ClientCertificatePassword = "wrong-password"
            })).Throws<Exception>();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Test]
    public async Task Load_ClientPfx_PreservesIntermediateCertificates()
    {
        const string Password = "pfx-password";
        string directory = CreateTemporaryDirectory();
        string path = Path.Combine(directory, "client.pfx");
        try
        {
            using X509Certificate2 root = TestCertificateHelper.CreateCaCertificate("CN=PFX Root");
            using X509Certificate2 intermediate = TestCertificateHelper.CreateCaCertificate("CN=PFX Intermediate", root);
            using X509Certificate2 publicIntermediate = TestCertificateHelper.LoadCertificate(intermediate.RawData);
            using X509Certificate2 client = TestCertificateHelper.CreateSignedCertificate("CN=PFX Client", intermediate);
            var collection = new X509Certificate2Collection
            {
                client,
                publicIntermediate
            };
            await File.WriteAllBytesAsync(path, collection.Export(X509ContentType.Pkcs12, Password)!);

            using var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                ClientCertificatePath = path,
                ClientCertificatePassword = Password
            });

            await Assert.That(material.ClientCertificate!.Thumbprint).IsEqualTo(client.Thumbprint);
            await Assert.That(material.ClientIntermediateCertificates).IsNotNull();
            await Assert.That(material.ClientIntermediateCertificates!.Count).IsEqualTo(1);
            await Assert.That(material.ClientIntermediateCertificates[0].Thumbprint)
                .IsEqualTo(intermediate.Thumbprint);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Load_ClientPemBundle_PreservesIntermediateCertificates()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("dekaf-schema-registry-client-pem-");
        try
        {
            using X509Certificate2 root = TestCertificateHelper.CreateCaCertificate("CN=PEM Root");
            using X509Certificate2 intermediate = TestCertificateHelper.CreateCaCertificate("CN=PEM Intermediate", root);
            using X509Certificate2 client = TestCertificateHelper.CreateSignedCertificate("CN=PEM Client", intermediate);
            using RSA? clientKey = client.GetRSAPrivateKey();
            string certificatePath = Path.Combine(directory.FullName, "client.pem");
            string keyPath = Path.Combine(directory.FullName, "client-key.pem");
            await File.WriteAllTextAsync(
                certificatePath,
                client.ExportCertificatePem() + Environment.NewLine + intermediate.ExportCertificatePem());
            await File.WriteAllTextAsync(keyPath, clientKey!.ExportPkcs8PrivateKeyPem());

            using var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
            {
                ClientCertificatePath = certificatePath,
                ClientPrivateKeyPath = keyPath
            });

            await Assert.That(material.ClientCertificate!.Thumbprint).IsEqualTo(client.Thumbprint);
            await Assert.That(material.ClientIntermediateCertificates).IsNotNull();
            await Assert.That(material.ClientIntermediateCertificates!.Count).IsEqualTo(1);
            await Assert.That(material.ClientIntermediateCertificates[0].Thumbprint)
                .IsEqualTo(intermediate.Thumbprint);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Load_CaPassword_RejectsNonPkcs12File()
    {
        var config = new SchemaRegistryTlsConfig
        {
            CaCertificatePath = "ca.pem",
            CaCertificatePassword = "unused-password"
        };

        await Assert.That(() => SchemaRegistryCertificateMaterial.Load(config))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Load_CallerOwnedCertificates_AreNotDisposed()
    {
        using X509Certificate2 ca = TestCertificateHelper.CreateCaCertificate("CN=Caller CA");
        using X509Certificate2 client = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Caller Client");
        var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
        {
            CaCertificate = ca,
            ClientCertificate = client
        });

        material.Dispose();

        await Assert.That(ca.GetCertHash()).IsNotEmpty();
        await Assert.That(client.HasPrivateKey).IsTrue();
    }

    [Test]
    public async Task Load_LoadedCertificates_AreDisposedWithMaterial()
    {
        using X509Certificate2 ca = TestCertificateHelper.CreateCaCertificate("CN=Loaded CA");
        using X509Certificate2 client = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Loaded Client");
        using RSA clientKey = client.GetRSAPrivateKey()!;
        var material = SchemaRegistryCertificateMaterial.Load(new SchemaRegistryTlsConfig
        {
            CaCertificatePem = ca.ExportCertificatePem(),
            ClientCertificatePem = client.ExportCertificatePem(),
            ClientPrivateKeyPem = clientKey.ExportPkcs8PrivateKeyPem()
        });
        X509Certificate2 loadedCa = material.CaCertificates![0];
        X509Certificate2 loadedClient = material.ClientCertificate!;

        material.Dispose();

        await Assert.That(loadedCa.Handle).IsEqualTo(IntPtr.Zero);
        await Assert.That(loadedClient.Handle).IsEqualTo(IntPtr.Zero);
    }

    [Test]
    public async Task Load_ConflictsFailWithoutLeakingPassword()
    {
        const string Secret = "never-print-this-password";
        using X509Certificate2 certificate = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Client");
        var config = new SchemaRegistryTlsConfig
        {
            ClientCertificate = certificate,
            ClientCertificatePassword = Secret
        };

        ArgumentException? exception = await Assert.That(() => SchemaRegistryCertificateMaterial.Load(config))
            .Throws<ArgumentException>();
        await Assert.That(exception!.Message).DoesNotContain(Secret);
    }

    [Test]
    public async Task Load_RejectsConflictingAndIncompleteSources()
    {
        using X509Certificate2 ca = TestCertificateHelper.CreateCaCertificate("CN=Conflict CA");
        using X509Certificate2 client = TestCertificateHelper.CreateSelfSignedCertificateWithKey("CN=Conflict Client");
        SchemaRegistryTlsConfig[] invalidConfigurations =
        [
            new() { CaCertificate = ca, CaCertificatePem = ca.ExportCertificatePem() },
            new() { ClientCertificate = client, ClientCertificatePath = "client.pfx" },
            new() { CaCertificatePassword = "password-without-path" },
            new() { ClientPrivateKeyPem = "key-without-certificate" },
            new() { ClientCertificatePath = "client.pem" },
            new() { ClientCertificatePath = "client.pfx", ClientPrivateKeyPath = "client-key.pem" }
        ];

        foreach (SchemaRegistryTlsConfig config in invalidConfigurations)
        {
            await Assert.That(() => SchemaRegistryCertificateMaterial.Load(config))
                .Throws<ArgumentException>();
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dekaf-schema-registry-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}

public sealed class SchemaRegistryCertificateValidatorTests
{
    [Test]
    public async Task Validate_RequiresConfiguredRootAndPreservesHostnamePolicy()
    {
        using X509Certificate2 trustedRoot = TestCertificateHelper.CreateCaCertificate("CN=Trusted Root");
        using X509Certificate2 untrustedRoot = TestCertificateHelper.CreateCaCertificate("CN=Untrusted Root");
        using X509Certificate2 server = TestCertificateHelper.CreateSignedCertificate("CN=schema-registry.local", trustedRoot);

        var trusted = new X509Certificate2Collection { trustedRoot };
        var untrusted = new X509Certificate2Collection { untrustedRoot };
        SslPolicyErrors chainErrors = SslPolicyErrors.RemoteCertificateChainErrors;
        SslPolicyErrors chainAndHostErrors = chainErrors | SslPolicyErrors.RemoteCertificateNameMismatch;

        await Assert.That(SchemaRegistryCertificateValidator.Validate(
            server, null, chainErrors, trusted, validateHostName: true, checkCertificateRevocation: false)).IsTrue();
        await Assert.That(SchemaRegistryCertificateValidator.Validate(
            server, null, chainErrors, untrusted, validateHostName: true, checkCertificateRevocation: false)).IsFalse();
        await Assert.That(SchemaRegistryCertificateValidator.Validate(
            server, null, chainAndHostErrors, trusted, validateHostName: true, checkCertificateRevocation: false)).IsFalse();
        await Assert.That(SchemaRegistryCertificateValidator.Validate(
            server, null, chainAndHostErrors, trusted, validateHostName: false, checkCertificateRevocation: false)).IsTrue();
    }

    [Test]
    public async Task Validate_AcceptsConfiguredIntermediateAsTrustAnchor()
    {
        using X509Certificate2 root = TestCertificateHelper.CreateCaCertificate("CN=Root");
        using X509Certificate2 intermediate = TestCertificateHelper.CreateCaCertificate("CN=Intermediate", root);
        using X509Certificate2 server = TestCertificateHelper.CreateSignedCertificate("CN=schema-registry.local", intermediate);
        var trusted = new X509Certificate2Collection { intermediate };

        bool result = SchemaRegistryCertificateValidator.Validate(
            server,
            null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            trusted,
            validateHostName: true,
            checkCertificateRevocation: false);

        await Assert.That(result).IsTrue();
    }

    [Test]
    public async Task Validate_RejectsCertificateWithoutServerAuthenticationUsage()
    {
        using X509Certificate2 root = TestCertificateHelper.CreateCaCertificate("CN=Root");
        using X509Certificate2 clientOnlyCertificate = TestCertificateHelper.CreateSignedCertificate(
            "CN=schema-registry.local",
            root,
            "1.3.6.1.5.5.7.3.2");
        var trusted = new X509Certificate2Collection { root };

        bool result = SchemaRegistryCertificateValidator.Validate(
            clientOnlyCertificate,
            null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            trusted,
            validateHostName: true,
            checkCertificateRevocation: false);

        await Assert.That(result).IsFalse();
    }
}
