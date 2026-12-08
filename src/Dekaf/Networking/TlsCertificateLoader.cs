using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dekaf.Errors;
using Dekaf.Security;
#if NETSTANDARD2_0
using System.Reflection;
using System.Runtime.ExceptionServices;
#endif

namespace Dekaf.Networking;

/// <summary>
/// Loads the certificate files named by <see cref="TlsConfig"/>. The caller owns every returned certificate.
/// </summary>
internal static class TlsCertificateLoader
{
    /// <summary>
    /// Loads every certificate in a PEM, DER or PKCS#12 file.
    /// </summary>
    internal static X509Certificate2Collection LoadCaCertificates(string path)
    {
        X509Certificate2Collection certificates;
        try
        {
            certificates = IsPkcs12(path)
                ? LoadPkcs12CaCertificates(path)
                : LoadPemCertificates(path);
        }
        catch (CryptographicException ex)
        {
            // A damaged file, or a PKCS#12 file with a password.
            throw CreateCaFileException($"The CA certificate file '{path}' could not be read: {ex.Message}", ex);
        }

        if (certificates.Count != 0)
        {
            return certificates;
        }

        if (!IsPkcs12(path))
        {
            certificates.Add(LoadDerCaCertificate(path));
            return certificates;
        }

        throw CreateNoCaCertificateException(
            path,
            new CryptographicException("The PKCS#12 file contains no certificate."));
    }

    /// <summary>
    /// Loads the client certificate with its private key as the first element, followed by the other
    /// certificates in the file. The netstandard2.0 SslStream API cannot send intermediates, so that
    /// target loads only the client certificate.
    /// </summary>
    internal static X509Certificate2Collection LoadClientCertificates(TlsConfig tlsConfig)
    {
        string path = tlsConfig.ClientCertificatePath!;
        string? password = string.IsNullOrEmpty(tlsConfig.ClientKeyPassword) ? null : tlsConfig.ClientKeyPassword;

        if (IsPkcs12(path))
        {
            return LoadPkcs12ClientCertificates(path, password);
        }

#if NETSTANDARD2_0
        if (password is not null)
        {
            throw new PlatformNotSupportedException(
                "Encrypted PEM client certificates require net10.0 or later. Use a PFX/P12 client certificate for netstandard2.0.");
        }
#endif

        if (tlsConfig.ClientKeyPath is null)
        {
            throw new InvalidOperationException(
                "Client key path is required when using PEM certificate format");
        }

        return LoadPemClientCertificates(path, tlsConfig.ClientKeyPath, password);
    }

    internal static void DisposeAll(X509Certificate2Collection? certificates)
    {
        if (certificates is null)
        {
            return;
        }

        foreach (X509Certificate2 certificate in certificates)
        {
            certificate.Dispose();
        }
    }

    private static bool IsPkcs12(string path)
    {
        string extension = Path.GetExtension(path);
        return string.Equals(extension, ".pfx", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(extension, ".p12", StringComparison.OrdinalIgnoreCase);
    }

    private static X509Certificate2 LoadDerCaCertificate(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        try
        {
#if NETSTANDARD2_0
            // The constructor accepts an empty array and returns an object without a certificate.
            return bytes.Length == 0
                ? throw new CryptographicException("The file is empty.")
                : new X509Certificate2(bytes);
#else
            return X509CertificateLoader.LoadCertificate(bytes);
#endif
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw CreateNoCaCertificateException(path, ex);
        }
    }

    private static AuthenticationException CreateNoCaCertificateException(string path, Exception innerException)
    {
        return CreateCaFileException(
            $"No certificate was found in the CA certificate file '{path}'.",
            innerException);
    }

    // Fatal like a rejected handshake: every broker connection reads the same file, so trying
    // the other brokers only hides the cause.
    private static AuthenticationException CreateCaFileException(string message, Exception innerException)
    {
        return AuthenticationException.FromTlsHandshake(message, innerException);
    }

    /// <summary>
    /// Re-imports a PEM certificate/key pair through PKCS#12 so Windows Schannel receives
    /// a persisted key-provider handle. The ephemeral key returned by CreateFromPem can
    /// otherwise fail client-credential acquisition with SEC_E_UNKNOWN_CREDENTIALS.
    /// </summary>
    private static X509Certificate2 PreparePemClientCertificate(X509Certificate2 certificate)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return certificate;
        }

        byte[]? pkcs12 = null;
        try
        {
            pkcs12 = certificate.Export(X509ContentType.Pfx);
#if NETSTANDARD2_0
            return new X509Certificate2(pkcs12, password: (string?)null, X509KeyStorageFlags.DefaultKeySet);
#else
            return X509CertificateLoader.LoadPkcs12(pkcs12, password: null, X509KeyStorageFlags.DefaultKeySet);
#endif
        }
        finally
        {
            if (pkcs12 is not null)
            {
                CryptographicOperations.ZeroMemory(pkcs12);
            }

            certificate.Dispose();
        }
    }

#if NETSTANDARD2_0
    private static X509Certificate2Collection LoadPkcs12CaCertificates(string path)
    {
        var certificates = new X509Certificate2Collection();
        certificates.Import(path, password: null, X509KeyStorageFlags.DefaultKeySet);
        return certificates;
    }

    private static X509Certificate2Collection LoadPemCertificates(string path)
    {
        var certificates = new X509Certificate2Collection();

        // A DER file needs no PEM support from the runtime, so look for PEM data first.
        if (File.ReadAllText(path).IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal) < 0)
        {
            return certificates;
        }

        MethodInfo? method = typeof(X509Certificate2Collection).GetMethod(
            "ImportFromPemFile",
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: [typeof(string)],
            modifiers: null);

        if (method is null)
        {
            throw new PlatformNotSupportedException(
                "PEM CA certificate files require a runtime with X509Certificate2Collection.ImportFromPemFile support. Use a DER or PFX/P12 CA file instead.");
        }

        InvokeCertificateApi(() => method.Invoke(certificates, [path]));
        return certificates;
    }

    private static X509Certificate2Collection LoadPkcs12ClientCertificates(string path, string? password)
    {
        return [password is null ? new X509Certificate2(path) : new X509Certificate2(path, password)];
    }

    private static X509Certificate2Collection LoadPemClientCertificates(string path, string keyPath, string? password)
    {
        MethodInfo? method = typeof(X509Certificate2).GetMethod(
            "CreateFromPemFile",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: [typeof(string), typeof(string)],
            modifiers: null);

        if (method is null)
        {
            throw new PlatformNotSupportedException(
                "PEM client certificates require a runtime with X509Certificate2.CreateFromPemFile support. Use a PFX/P12 client certificate instead.");
        }

        var certificate = (X509Certificate2)InvokeCertificateApi(() => method.Invoke(obj: null, [path, keyPath]))!;
        return [PreparePemClientCertificate(certificate)];
    }

    private static object? InvokeCertificateApi(Func<object?> action)
    {
        try
        {
            return action();
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
#else
    // Only the client certificate needs its key. Skipping the other keys also keeps Windows from
    // writing them to a key container.
    private static readonly Pkcs12LoaderLimits s_certificatesOnly = new() { IgnorePrivateKeys = true };

    private static X509Certificate2Collection LoadPkcs12CaCertificates(string path)
    {
        return X509CertificateLoader.LoadPkcs12CollectionFromFile(
            path,
            password: null,
            X509KeyStorageFlags.DefaultKeySet,
            s_certificatesOnly);
    }

    private static X509Certificate2Collection LoadPemCertificates(string path)
    {
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPemFile(path);
        return certificates;
    }

    private static X509Certificate2Collection LoadPkcs12ClientCertificates(string path, string? password)
    {
        // Read once, so a file replaced in between cannot pair a certificate with another chain.
        byte[] bytes = File.ReadAllBytes(path);
        try
        {
            X509Certificate2 clientCertificate = X509CertificateLoader.LoadPkcs12(bytes, password);
            try
            {
                return PutClientCertificateFirst(
                    clientCertificate,
                    X509CertificateLoader.LoadPkcs12Collection(
                        bytes,
                        password,
                        X509KeyStorageFlags.DefaultKeySet,
                        s_certificatesOnly));
            }
            catch
            {
                clientCertificate.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static X509Certificate2Collection LoadPemClientCertificates(string path, string keyPath, string? password)
    {
        // Read once, so a file replaced in between cannot pair a certificate with another chain.
        string certificatePem = File.ReadAllText(path);
        string keyPem = File.ReadAllText(keyPath);
        X509Certificate2 clientCertificate = PreparePemClientCertificate(password is null
            ? X509Certificate2.CreateFromPem(certificatePem, keyPem)
            : X509Certificate2.CreateFromEncryptedPem(certificatePem, keyPem, password));
        try
        {
            var fileCertificates = new X509Certificate2Collection();
            fileCertificates.ImportFromPem(certificatePem);
            return PutClientCertificateFirst(clientCertificate, fileCertificates);
        }
        catch
        {
            clientCertificate.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Replaces the key-less copy of the client certificate in <paramref name="fileCertificates"/>
    /// with <paramref name="clientCertificate"/>, as the first element.
    /// </summary>
    private static X509Certificate2Collection PutClientCertificateFirst(
        X509Certificate2 clientCertificate,
        X509Certificate2Collection fileCertificates)
    {
        var certificates = new X509Certificate2Collection(clientCertificate);
        foreach (X509Certificate2 certificate in fileCertificates)
        {
            if (certificate.RawDataMemory.Span.SequenceEqual(clientCertificate.RawDataMemory.Span))
            {
                certificate.Dispose();
            }
            else
            {
                certificates.Add(certificate);
            }
        }

        return certificates;
    }
#endif
}
