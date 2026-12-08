---
sidebar_position: 4
description: "Which .NET targets each Dekaf package supports, what differs in the netstandard2.0 assets, and how to run the package smoke test."
---

# Compatibility

See the [Kafka feature support matrix](kafka-feature-support.md) for KIP scope,
broker capabilities, runtime limits, and validation evidence.

The `Dekaf` and `Dekaf.Abstractions` packages ship `net11.0`, `net10.0`, and `netstandard2.0` assets. Every other Dekaf package requires .NET 10 or later.

## Current Support

| Area | Status |
| --- | --- |
| Core and Abstractions packages | `net11.0`, `net10.0`, `netstandard2.0` |
| Compression packages | `net10.0`, `net11.0` |
| Serialization packages | `net10.0`, `net11.0` |
| Schema Registry packages | `net10.0`, `net11.0` |
| Dependency Injection, Hosting, Health Checks, OpenTelemetry, Aspire | `net10.0`, `net11.0` |
| Outbox packages | `net10.0`, `net11.0` |
| Streams packages | `net10.0`, `net11.0` |
| Testing package | `net10.0`, `net11.0` |
| Benchmarks, stress tests, profiling and trace analysis | `net11.0` |
| Other tools | `net10.0` |

The modern targets stay the primary optimization target; benchmarks and stress tests measure `net11.0`. The `netstandard2.0` code is compiled conditionally, so it does not slow down the modern assets.

## .NET 11 package asset and Runtime Async

The `net11.0` assets share the `net10.0` source and public API. They are compiled
with Runtime Async (`<Features>runtime-async=on</Features>`, set for every
`net11.0` build in `Directory.Build.targets`), so the .NET 11 runtime suspends and
resumes async methods instead of compiler-generated state machines. Runtime Async
is a preview feature of .NET 11.

## netstandard2.0 assets

Runtimes older than .NET 10 that implement .NET Standard 2.0 resolve the
`netstandard2.0` assets of `Dekaf` and `Dekaf.Abstractions`. They differ from the
`net10.0` and `net11.0` assets in these ways:

| Area | `netstandard2.0` behavior |
| --- | --- |
| Record checksums | CRC32C is computed in software, without SSE4.2 or Arm CRC32 instructions. |
| Consumer sets | `Assignment`, `Paused`, and `Subscription` return `IReadOnlyCollection<T>` instead of `IReadOnlySet<T>`. |
| Custom serializers | The `TWriter` type parameter of `ISerializer<T>.Serialize` does not have the `allows ref struct` constraint. |
| Compression | Gzip uses array-based stream calls instead of span-based ones, with an extra copy when decompressing. |
| GSSAPI (Kerberos) | The configuration types exist, but authenticating throws `PlatformNotSupportedException`. |
| PEM certificates | Encrypted PEM client keys throw `PlatformNotSupportedException`. Other PEM files need a runtime that can load them. Use PFX/P12 files otherwise. |
| Mutual TLS | Only the client certificate is sent. Intermediate certificates in the client certificate file are ignored. |
| TCP keepalive | `WithTcpKeepAlive` turns keepalive on or off; its time, interval, and retry count are ignored. |
| Trimming and Native AOT | Not supported, because protocol metadata is read through reflection. |

Use .NET 10 or later for the optimized paths, GSSAPI, trimming, or Native AOT.

### Libraries that target netstandard2.0

A .NET 10 or .NET 11 application loads the modern Dekaf asset, even when a library it
references was compiled against the `netstandard2.0` one. A library that targets only
`netstandard2.0` then fails at runtime if it uses an API whose shape differs:

- Reading `Assignment`, `Paused`, or `Subscription` throws `MissingMethodException`.
- Loading a custom `ISerializer<T>` implementation throws `TypeLoadException`.

If your library uses these APIs, target both `netstandard2.0` and `net10.0`.

### .NET 8

The dedicated `net8.0` assets were removed, so .NET 8 applications resolve the
`netstandard2.0` assets. These are slower and allocate more than the removed `net8.0`
assets did. That cost is not measured in CI, which benchmarks the `net11.0` asset only.

## GSSAPI platforms

On .NET 10 and later, GSSAPI needs no additional authentication package. It uses
Windows SSPI, Linux Kerberos libraries and credentials, or macOS
Heimdal. CI exercises a local MIT KDC and authenticated admin/produce/consume
round trips for clean .NET 10 and .NET 11 NuGet consumers on Linux, including
rejection of an invalid service identity. Windows and macOS coverage is based on
the implementation; these Kerberos round trips do not certify those platforms.
Windows explicit `KeytabPath` remains unsupported; use the Windows credential store
or run under the desired service identity. See [SASL authentication](security/sasl.md).

## Package smoke test

The smoke test checks that `Dekaf` and `Dekaf.Abstractions` contain all three assets and
that no other package contains a `netstandard2.0` library. It then builds a
`netstandard2.0` library against the packages and runs it from a .NET 10 console
application. The run therefore uses the `net10.0` asset; it does not execute the
`netstandard2.0` asset or connect to a broker. CI runs it on the packages it builds.

Run it locally after packing:

```powershell
dotnet pack src/Dekaf.Abstractions/Dekaf.Abstractions.csproj --configuration Release
dotnet pack src/Dekaf/Dekaf.csproj --configuration Release
./scripts/RunNetStandardPackageSmoke.ps1
```
