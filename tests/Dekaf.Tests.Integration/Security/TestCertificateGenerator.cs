using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Dekaf.Tests.Integration.Security;

/// <summary>
/// Generates test certificates for SSL/TLS integration testing.
/// Creates a CA certificate, server certificate (signed by CA), and client certificate (signed by CA).
/// All certificates are self-signed test certificates and must not be used in production.
/// </summary>
internal sealed class TestCertificateGenerator : IDisposable
{
    private bool _disposed;

    /// <summary>
    /// The root CA certificate used to sign both server and client certificates.
    /// </summary>
    public X509Certificate2 CaCertificate
    {
        get;
    }

    /// <summary>
    /// The server certificate signed by the CA, used by Kafka for SSL listeners.
    /// </summary>
    public X509Certificate2 ServerCertificate
    {
        get;
    }

    /// <summary>
    /// The client certificate signed by the CA, used for mutual TLS authentication.
    /// </summary>
    public X509Certificate2 ClientCertificate
    {
        get;
    }

    internal string ServerPrivateKeyPem
    {
        get;
    }

    internal string ClientPrivateKeyPem
    {
        get;
    }

    /// <summary>
    /// Directory containing the generated certificate files.
    /// </summary>
    public string CertificateDirectory
    {
        get;
    }

    /// <summary>
    /// Path to the CA certificate PEM file.
    /// </summary>
    public string CaCertPemPath
    {
        get;
    }

    /// <summary>
    /// Path to the server keystore in PKCS12 format (for Kafka).
    /// </summary>
    public string ServerKeystorePath
    {
        get;
    }

    /// <summary>
    /// Path to the server truststore in PKCS12 format (for Kafka).
    /// </summary>
    public string ServerTruststorePath
    {
        get;
    }

    /// <summary>
    /// Path to the client certificate PEM file.
    /// </summary>
    public string ClientCertPemPath
    {
        get;
    }

    /// <summary>
    /// Path to the client private key PEM file.
    /// </summary>
    public string ClientKeyPemPath
    {
        get;
    }

    /// <summary>
    /// Password used for all keystores and truststores.
    /// </summary>
    public const string StorePassword = "test-password";

    public TestCertificateGenerator()
    {
        CertificateDirectory = Path.Combine(Path.GetTempPath(), $"dekaf-tls-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(CertificateDirectory);

        // Generate CA certificate
        CaCertificate = GenerateCaCertificate();

        // Generate server certificate signed by CA
        ServerCertificate = GenerateSignedCertificate(
            CaCertificate,
            "CN=kafka-broker, O=Dekaf Test, C=US",
            isServer: true,
            out string serverPrivateKeyPem);
        ServerPrivateKeyPem = serverPrivateKeyPem;

        // Generate client certificate signed by CA
        ClientCertificate = GenerateSignedCertificate(
            CaCertificate,
            "CN=dekaf-client, O=Dekaf Test, C=US",
            isServer: false,
            out string clientPrivateKeyPem);
        ClientPrivateKeyPem = clientPrivateKeyPem;

        // Export certificates to files
        CaCertPemPath = Path.Combine(CertificateDirectory, "ca-cert.pem");
        ServerKeystorePath = Path.Combine(CertificateDirectory, "server.p12");
        ServerTruststorePath = Path.Combine(CertificateDirectory, "truststore.p12");
        ClientCertPemPath = Path.Combine(CertificateDirectory, "client-cert.pem");
        ClientKeyPemPath = Path.Combine(CertificateDirectory, "client-key.pem");

        ExportCertificates();
    }

    private static X509Certificate2 GenerateCaCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Dekaf Test CA, O=Dekaf Test, C=US",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: true,
                hasPathLengthConstraint: true,
                pathLengthConstraint: 1,
                critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                critical: true));

        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        using X509Certificate2 cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(5));

        // Re-import to ensure private key is exportable
        return LoadPkcs12(
            cert.Export(X509ContentType.Pfx, StorePassword),
            StorePassword,
            X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 GenerateSignedCertificate(
        X509Certificate2 caCert,
        string subjectName,
        bool isServer,
        out string privateKeyPem,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        IReadOnlyList<string>? serverDnsNames = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            subjectName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: true));

        if (isServer)
        {
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                    critical: true));

            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    [new Oid("1.3.6.1.5.5.7.3.1")], // Server Authentication
                    critical: false));

            // Add Subject Alternative Names for the server certificate
            var sanBuilder = new SubjectAlternativeNameBuilder();
            if (serverDnsNames is not null)
            {
                // Only the given names, so a client that validates against any other host fails.
                foreach (string dnsName in serverDnsNames)
                {
                    sanBuilder.AddDnsName(dnsName);
                }
            }
            else
            {
                sanBuilder.AddDnsName("localhost");
                sanBuilder.AddDnsName("kafka");
                sanBuilder.AddDnsName("broker");
                sanBuilder.AddIpAddress(System.Net.IPAddress.Loopback);
                // Add a wildcard for container networking
                sanBuilder.AddDnsName("*.docker.internal");
            }

            request.CertificateExtensions.Add(sanBuilder.Build());
        }
        else
        {
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature,
                    critical: true));

            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    [new Oid("1.3.6.1.5.5.7.3.2")], // Client Authentication
                    critical: false));
        }

        // Sign with CA
        byte[] serialNumber = new byte[16];
        RandomNumberGenerator.Fill(serialNumber);
        serialNumber[0] &= 0x7F; // Ensure positive serial number

        using RSA caPrivateKey = caCert.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("CA certificate does not have an RSA private key");

        using X509Certificate2 cert = request.Create(
            caCert,
            notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-5),
            notAfter ?? DateTimeOffset.UtcNow.AddYears(2),
            serialNumber);

        // Combine signed certificate with private key
        using X509Certificate2 certWithKey = cert.CopyWithPrivateKey(rsa);
        privateKeyPem = rsa.ExportPkcs8PrivateKeyPem();

        // Re-import to ensure private key is exportable
        return LoadPkcs12(
            certWithKey.Export(X509ContentType.Pfx, StorePassword),
            StorePassword,
            X509KeyStorageFlags.Exportable);
    }

    /// <summary>
    /// Generates another TLS server certificate signed by this generator's CA, or by
    /// <paramref name="issuer"/> when given.
    /// </summary>
    /// <param name="dnsNames">
    /// Subject alternative names for the certificate. When null, the default test names
    /// (<c>localhost</c>, <c>kafka</c>, <c>broker</c>, 127.0.0.1, <c>*.docker.internal</c>) are used.
    /// </param>
    public X509Certificate2 GenerateServerCertificate(
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        X509Certificate2? issuer = null,
        IReadOnlyList<string>? dnsNames = null)
    {
        return GenerateSignedCertificate(
            issuer ?? CaCertificate,
            "CN=kafka-broker, O=Dekaf Test, C=US",
            isServer: true,
            out _,
            notBefore,
            notAfter,
            dnsNames);
    }

    /// <summary>
    /// Generates a TLS client certificate, with its private key, signed by <paramref name="issuer"/>.
    /// </summary>
    public static X509Certificate2 GenerateClientCertificate(X509Certificate2 issuer, out string privateKeyPem)
    {
        return GenerateSignedCertificate(
            issuer,
            "CN=kafka-intermediate-client, O=Dekaf Test, C=US",
            isServer: false,
            out privateKeyPem);
    }

    /// <summary>
    /// Generates an intermediate CA certificate, with its private key, signed by this generator's CA.
    /// </summary>
    public X509Certificate2 GenerateIntermediateCaCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Dekaf Test Intermediate CA, O=Dekaf Test, C=US",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: true,
                hasPathLengthConstraint: true,
                pathLengthConstraint: 0,
                critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                critical: true));

        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        byte[] serialNumber = new byte[16];
        RandomNumberGenerator.Fill(serialNumber);
        serialNumber[0] &= 0x7F; // Ensure positive serial number

        // Outlives the default two-year leaf it signs (CertificateRequest.Create rejects a leaf
        // that expires after its issuer) and stays inside the five-year root.
        using X509Certificate2 cert = request.Create(
            CaCertificate,
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(3),
            serialNumber);
        using X509Certificate2 certWithKey = cert.CopyWithPrivateKey(rsa);

        return LoadPkcs12(
            certWithKey.Export(X509ContentType.Pfx, StorePassword),
            StorePassword,
            X509KeyStorageFlags.Exportable);
    }

    private void ExportCertificates()
    {
        // Export CA certificate as PEM
        string caPem = ExportCertificateToPem(CaCertificate);
        File.WriteAllText(CaCertPemPath, caPem);

        // Export server keystore as PKCS12 (contains server cert + key)
        byte[] serverP12 = ServerCertificate.Export(X509ContentType.Pfx, StorePassword);
        File.WriteAllBytes(ServerKeystorePath, serverP12);

        // Export truststore as PKCS12 (contains CA cert only, no private key)
        using X509Certificate2 caCertOnly = LoadCertificate(CaCertificate.RawData);
        byte[] truststoreP12 = caCertOnly.Export(X509ContentType.Pfx, StorePassword);
        File.WriteAllBytes(ServerTruststorePath, truststoreP12);

        // Export client certificate as PEM
        string clientCertPem = ExportCertificateToPem(ClientCertificate);
        File.WriteAllText(ClientCertPemPath, clientCertPem);

        // Export client private key as PEM
        File.WriteAllText(ClientKeyPemPath, ClientPrivateKeyPem);
    }

    internal static string ExportCertificateToPem(X509Certificate2 cert)
    {
        return cert.ExportCertificatePem();
    }

    internal static void ExportCertificateToPemFile(X509Certificate2 cert, string path)
    {
        File.WriteAllText(path, ExportCertificateToPem(cert));
    }

    /// <summary>
    /// Generates a self-signed certificate that is NOT signed by the CA.
    /// Used for testing invalid certificate rejection.
    /// </summary>
    public static X509Certificate2 GenerateUntrustedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Untrusted Server, O=Evil Corp, C=XX",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true));

        using X509Certificate2 cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(1));

        return LoadPkcs12(
            cert.Export(X509ContentType.Pfx, "untrusted"),
            "untrusted",
            X509KeyStorageFlags.Exportable);
    }

    internal static X509Certificate2 LoadCertificate(byte[] rawData)
    {
        return X509CertificateLoader.LoadCertificate(rawData);
    }

    private static X509Certificate2 LoadPkcs12(byte[] rawData, string? password, X509KeyStorageFlags keyStorageFlags)
    {
        return X509CertificateLoader.LoadPkcs12(rawData, password, keyStorageFlags);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        CaCertificate.Dispose();
        ServerCertificate.Dispose();
        ClientCertificate.Dispose();

        try
        {
            if (Directory.Exists(CertificateDirectory))
            {
                Directory.Delete(CertificateDirectory, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp files
        }
    }
}
