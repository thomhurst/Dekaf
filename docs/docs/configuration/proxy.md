---
sidebar_position: 6
description: "Connect Dekaf clients to Kafka brokers through a SOCKS5 proxy, with credentials, environment variables, and configuration binding."
---

# SOCKS5 Proxy

Use `WithProxy` when brokers are reachable only through a bastion host or an egress proxy. Every broker connection then goes through the proxy, including connections to brokers discovered from cluster metadata.

```csharp
using System;
using System.Net;
using Dekaf;
using Dekaf.Networking;

var proxyPassword = Environment.GetEnvironmentVariable("KAFKA_PROXY_PASSWORD")
    ?? throw new InvalidOperationException("KAFKA_PROXY_PASSWORD is not set.");

var proxy = new ProxyConfig("socks5h://proxy.example:1080")
{
    Credentials = new NetworkCredential("proxy-user", proxyPassword)
};

await using var producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers("broker.internal:9092")
    .WithProxy(proxy)
    .BuildAsync();
```

Omit `Credentials` when the proxy does not require authentication. Producer, consumer, share consumer, and admin client builders all have `WithProxy`.

Clients created from a shared `KafkaClient` use its connections, so set the proxy on the shared client's builder. Calling `WithProxy` on a child builder throws `InvalidOperationException`.

```csharp
var proxy = new ProxyConfig("socks5h://proxy.example:1080");

await using var client = Kafka.Connect("broker.internal:9092", builder => builder
    .WithProxy(proxy));

await using var producer = client.CreateProducer<string, string>().Build();
```

## Proxy URI

The format is `socks5h://[user[:password]@]host[:port]`. The supported schemes are `socks5://` and `socks5h://`, and the port defaults to 1080.

Credentials in the URI also work, but `ProxyConfig.Uri` then contains the password, so do not log it. Percent-encode reserved characters such as `@`, `:` and `/` in the user name or password. `Credentials` takes precedence over the URI when both are set. The user name must be 1 to 255 UTF-8 bytes and the password at most 255.

## DNS and TLS

- **Broker hostnames** are resolved by the proxy with both `socks5://` and `socks5h://`. This differs from curl, where `socks5://` resolves names on the client. Broker names therefore do not need to resolve on the client machine.
- **The proxy hostname** is resolved by the client. [`ClientDnsLookup`](./client-dns-lookup.md) applies only to this lookup.
- **TLS** server name indication and certificate validation use the broker hostname, or `TlsConfig.TargetHost` when set. They never use the proxy hostname.

## Environment variables

Dekaf does not read proxy environment variables unless you ask it to with `ProxyConfig.FromEnvironment()`:

```csharp
await using var consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers("broker.internal:9092")
    .WithGroupId("orders")
    .WithProxy(ProxyConfig.FromEnvironment())
    .BuildAsync();
```

It reads `all_proxy`, then `ALL_PROXY`, and uses the first one that is not blank. It throws `InvalidOperationException` when neither is set or the value is not a supported proxy URI; it does not fall back to a direct connection. Other variables, such as `HTTPS_PROXY` and `NO_PROXY`, are not read.

## Configuration binding

Producer, consumer, share consumer, and admin client [configuration sections](../dependency-injection.md#configuration-from-appsettingsjson) accept the proxy URI as the `Proxy` key:

```json
{
  "Kafka": {
    "BootstrapServers": "broker.internal:9092",
    "Proxy": "socks5h://proxy.example:1080"
  }
}
```

The section supports credentials only inside the URI. Store such a URI in a secret store rather than in `appsettings.json`, or supply the credentials separately by calling `WithProxy` in the fluent callback, which replaces the configured proxy.

Omit the key to connect directly. A null or empty value, a nested object, or an unsupported URI throws `InvalidOperationException` naming the `Proxy` key, without printing the URI.
