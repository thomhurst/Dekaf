---
sidebar_position: 1
description: "Encrypt broker connections with TLS, supply a custom CA certificate, configure mutual TLS, and troubleshoot common handshake failures."
---

# TLS Encryption

Encrypt communication between Dekaf and Kafka brokers using TLS.

## Basic TLS

Enable TLS for encrypted connections:

```csharp
using Dekaf;

var fileCertificateProducer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9093")
    .UseTls()
    .BuildAsync();
```

This uses system CA certificates to validate the broker's certificate.

## Custom CA Certificate

If your Kafka uses a private CA:

```csharp
using Dekaf;

var tlsConfig = new TlsConfig
{
    CaCertificatePath = "/path/to/ca.crt"
};

var inMemoryCertificateProducer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9093")
    .UseTls(tlsConfig)
    .BuildAsync();
```

`CaCertificatePath` accepts these formats:

| Format | File | Trusted certificates |
| --- | --- | --- |
| PEM | any extension except `.pfx` and `.p12` | every certificate in the file |
| DER (binary) | any extension except `.pfx` and `.p12`, usually `.crt` or `.cer` | the one certificate in the file |
| PKCS#12 without a password | `.pfx` or `.p12` | every certificate in the file |

If the file contains no certificate, is damaged, or is a PKCS#12 file with a password, the connection fails with an `AuthenticationException` that names the file.

## Mutual TLS (mTLS)

For client certificate authentication:

```csharp
using Dekaf;

// Using file paths
var certificateProducer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9093")
    .UseMutualTls(
        caCertPath: "/path/to/ca.crt",
        clientCertPath: "/path/to/client.crt",
        clientKeyPath: "/path/to/client.key",
        keyPassword: "optional-password"
    )
    .BuildAsync();

// Using X509Certificate2
var clientCert = new X509Certificate2("client.pfx", "password");
var caCert = new X509Certificate2("ca.crt");

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9093")
    .UseMutualTls(clientCert, caCert)
    .BuildAsync();
```

### Intermediate certificates

If an intermediate CA issued your client certificate, and the broker trusts only the root CA, put the intermediates in the client certificate file. Dekaf sends them to the broker with the client certificate.

- **PEM:** the client certificate comes first, then the intermediates. The private key stays in its own file.
- **PFX/P12:** include the intermediates when you export the file.

```bash
cat client.crt intermediate.crt > client-chain.crt
```

Dekaf reads the file each time it opens a connection, so new connections use a replaced file.

An `X509Certificate2` object holds one certificate. Use a file to send intermediates. The [`netstandard2.0` asset](../compatibility.md#netstandard20-assets) sends only the client certificate, so with it the broker must trust the intermediate CA.

## TLS Configuration Options

```csharp
using Dekaf;

var tlsConfig = new TlsConfig
{
    // CA certificate for server validation
    CaCertificatePath = "/path/to/ca.crt",

    // Client certificate for mTLS
    ClientCertificatePath = "/path/to/client.crt",
    ClientKeyPath = "/path/to/client.key",
    ClientKeyPassword = "password",

    // Validate the broker certificate chain
    ValidateServerCertificate = true,

    // Verify that the certificate matches the connection host name
    ValidateServerCertificateHostName = true,

    // Allowed TLS protocols
    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
};

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("kafka.example.com:9093")
    .UseTls(tlsConfig)
    .BuildAsync();
```

## Share Consumers

The share consumer builder uses `WithTls()` and `WithTlsConfig(tlsConfig)` instead of `UseTls` and `UseMutualTls`. See [Connecting a share consumer with TLS and SASL](../consumer/share-consumers.md#connecting-with-tls-and-sasl).

## Common Configurations

### AWS MSK with IAM

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("broker1.msk.us-east-1.amazonaws.com:9098")
    .UseTls()
    .WithAwsMskIam()
    .BuildAsync();
```

### Confluent Cloud

```csharp
using Dekaf;

var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("pkc-xxxxx.us-east-1.aws.confluent.cloud:9092")
    .UseTls()
    .WithSaslPlain(apiKey, apiSecret)
    .BuildAsync();
```

## Troubleshooting

### Certificate Validation Fails

```
AuthenticationException: The remote certificate was rejected
```

Solutions:
1. Ensure CA certificate is correct
2. Check certificate chain is complete
3. Verify server hostname matches certificate

### Host Name Mismatch Only

If the broker certificate chain is trusted but the certificate host name does not match the address used by clients, disable only host-name verification:

```csharp
var tlsConfig = new TlsConfig
{
    CaCertificatePath = "/path/to/ca.crt",
    ValidateServerCertificate = true,
    ValidateServerCertificateHostName = false
};
```

### For Development Only

```csharp
// ⚠️ NEVER use in production
var tlsConfig = new TlsConfig
{
    ValidateServerCertificate = false
};
```

### Debug Certificate Issues

```csharp
var cert = X509CertificateLoader.LoadCertificateFromFile("/path/to/ca.crt");
Console.WriteLine($"Subject: {cert.Subject}");
Console.WriteLine($"Issuer: {cert.Issuer}");

var tlsConfig = new TlsConfig
{
    CaCertificateObject = cert,
    ValidateServerCertificate = true
};
```
