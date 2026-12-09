using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Microsoft.Extensions.Configuration;

namespace Dekaf.Extensions.DependencyInjection;

[RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
[RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
internal static class ConfluentConfigurationBinding
{
    private const int ConfluentFetchWaitMaxMsDefault = 500;

    private static readonly HashSet<string> s_clientProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "BootstrapServers",
        "ClientDnsLookup",
        "ClientId",
        "ClientRack",
        "ConnectionsMaxIdleMs",
        "EnableMetricsPush",
        "EnableSslCertificateVerification",
        "MetadataMaxAgeMs",
        "MetadataRecoveryRebootstrapTriggerMs",
        "MetadataRecoveryStrategy",
        "ReconnectBackoffMaxMs",
        "ReconnectBackoffMs",
        "RetryBackoffMaxMs",
        "RetryBackoffMs",
        "SaslKerberosKeytab",
        "SaslKerberosPrincipal",
        "SaslKerberosServiceName",
        "SaslMechanism",
        "SaslOauthbearerClientId",
        "SaslOauthbearerClientSecret",
        "SaslOauthbearerGrantType",
        "SaslOauthbearerMethod",
        "SaslOauthbearerScope",
        "SaslOauthbearerTokenEndpointUrl",
        "SaslPassword",
        "SaslUsername",
        "SecurityProtocol",
        "SocketConnectionSetupTimeoutMs",
        "SocketKeepaliveEnable",
        "SocketNagleDisable",
        "SocketReceiveBufferBytes",
        "SocketSendBufferBytes",
        "SslCaLocation",
        "SslCertificateLocation",
        "SslEndpointIdentificationAlgorithm",
        "SslKeyLocation",
        "SslKeyPassword",
        "SslKeystoreLocation",
        "SslKeystorePassword"
    };

    private static readonly HashSet<string> s_producerProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "Acks",
        "BatchNumMessages",
        "BatchSize",
        "CompressionLevel",
        "CompressionType",
        "EnableIdempotence",
        "LingerMs",
        "MaxInFlight",
        "MessageMaxBytes",
        "MessageSendMaxRetries",
        "MessageTimeoutMs",
        "Partitioner",
        "QueueBufferingMaxKbytes",
        "QueueBufferingMaxMessages",
        "RequestTimeoutMs",
        "SocketTimeoutMs",
        "TopicMetadataPropagationMaxMs",
        "TransactionTimeoutMs",
        "TransactionalId"
    };

    private static readonly HashSet<string> s_consumerProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "AutoCommitIntervalMs",
        "AutoOffsetReset",
        "CheckCrcs",
        "ConsumeResultFields",
        "EnableAutoCommit",
        "EnableAutoOffsetStore",
        "EnablePartitionEof",
        "FetchMaxBytes",
        "FetchMinBytes",
        "FetchWaitMaxMs",
        "GroupId",
        "GroupInstanceId",
        "GroupProtocol",
        "GroupProtocolType",
        "GroupRemoteAssignor",
        "IsolationLevel",
        "MaxPartitionFetchBytes",
        "MaxPollIntervalMs",
        "PartitionAssignmentStrategy",
        "QueuedMaxMessagesKbytes",
        "QueuedMinMessages"
    };

    public static void ApplyProducer<TKey, TValue>(
        IConfiguration configuration,
        ProducerBuilder<TKey, TValue> builder)
    {
        ValidateProducerProperties(configuration);

        if (TryGetEnum(configuration, "Acks", out Acks acks))
        {
            builder.WithAcks(acks);
        }

        if (TryGetWholeMilliseconds(configuration, "LingerMs", out TimeSpan linger))
        {
            builder.WithLinger(linger);
        }

        if (TryGet(configuration, "BatchSize", out int batchSize))
        {
            builder.WithBatchSize(batchSize);
        }

        if (TryGet(configuration, "BatchNumMessages", out int batchNumMessages))
        {
            builder.WithMaxRecordsPerBatch(batchNumMessages);
        }

        if (TryGet(configuration, "QueueBufferingMaxKbytes", out int bufferMemoryKbytes))
        {
            ArgumentOutOfRangeException.ThrowIfNegative(bufferMemoryKbytes);
            builder.WithBufferMemory(checked((ulong)bufferMemoryKbytes * 1024));
        }

        if (TryGet(configuration, "QueueBufferingMaxMessages", out int maxBufferedRecords))
        {
            // librdkafka treats 0 as no record-count limit, which is also Dekaf's default.
            ArgumentOutOfRangeException.ThrowIfNegative(maxBufferedRecords);
            if (maxBufferedRecords > 0)
            {
                builder.WithMaxBufferedRecords(maxBufferedRecords);
            }
        }

        if (TryGet(configuration, "MaxInFlight", out int maxInFlight))
        {
            builder.WithMaxInFlightRequestsPerConnection(maxInFlight);
        }

        if (TryGet(configuration, "MessageSendMaxRetries", out int retries))
        {
            builder.WithRetries(retries);
        }

        if (TryGet(configuration, "MessageTimeoutMs", out int deliveryTimeoutMs))
        {
            if (deliveryTimeoutMs == 0)
            {
                throw new NotSupportedException(
                    "Confluent property 'MessageTimeoutMs' value '0' means infinite delivery time, " +
                    "which Dekaf cannot represent exactly.");
            }

            builder.WithDeliveryTimeout(TimeSpan.FromMilliseconds(deliveryTimeoutMs));
        }

        if (TryGet(configuration, "RequestTimeoutMs", out int requestTimeoutMs))
        {
            builder.WithRequestTimeout(TimeSpan.FromMilliseconds(requestTimeoutMs));
        }

        // librdkafka's socket.timeout.ms bounds the client's wait for a response, while
        // request.timeout.ms is the broker-side produce timeout.
        if (TryGet(configuration, "SocketTimeoutMs", out int socketTimeoutMs))
        {
            builder.WithResponseTimeout(TimeSpan.FromMilliseconds(socketTimeoutMs));
        }

        if (TryGet(configuration, "TopicMetadataPropagationMaxMs", out int topicMetadataPropagationMaxMs))
        {
            builder.WithTopicMetadataPropagationTimeout(TimeSpan.FromMilliseconds(topicMetadataPropagationMaxMs));
        }

        if (TryGet(configuration, "MessageMaxBytes", out int maxRequestSize))
        {
            builder.WithMaxRequestSize(maxRequestSize);
        }

        bool hasTransactionalId = TryGet(configuration, "TransactionalId", out string transactionalId);
        builder.WithIdempotence(
            TryGet(configuration, "EnableIdempotence", out bool enableIdempotence)
                ? enableIdempotence
                : hasTransactionalId);
        if (hasTransactionalId)
        {
            builder.WithTransactionalId(transactionalId);
        }

        if (TryGet(configuration, "TransactionTimeoutMs", out int transactionTimeoutMs))
        {
            builder.WithTransactionTimeout(TimeSpan.FromMilliseconds(transactionTimeoutMs));
        }

        if (TryGetEnum(configuration, "CompressionType", out ConfluentCompressionType compressionType))
        {
            builder.UseCompression(MapCompressionType(compressionType));
        }

        if (TryGet(configuration, "CompressionLevel", out int compressionLevel) && compressionLevel != -1)
        {
            builder.WithCompressionLevel(compressionLevel);
        }
        // Confluent defaults to consistent_random; Dekaf's default (Murmur2) would route keys elsewhere.
        builder.WithPartitioner(
            TryGetEnum(configuration, "Partitioner", out ConfluentPartitioner partitioner)
                ? MapPartitioner(partitioner)
                : PartitionerType.ConsistentRandom);

        var clientBuilder = new ProducerClientBuilder<TKey, TValue>(builder);
        ApplySharedClient(configuration, clientBuilder);
        ApplySecurity(configuration, clientBuilder);
    }

    public static void ApplyConsumer<TKey, TValue>(
        IConfiguration configuration,
        ConsumerBuilder<TKey, TValue> builder)
    {
        ValidateConsumerProperties(configuration);

        if (TryGet(configuration, "GroupId", out string groupId))
        {
            builder.WithGroupId(groupId);
        }

        if (TryGet(configuration, "GroupInstanceId", out string groupInstanceId))
        {
            builder.WithGroupInstanceId(groupInstanceId);
        }

        ApplyGroupProtocol(configuration, builder);

        bool autoCommitEnabled = !TryGet(configuration, "EnableAutoCommit", out bool enableAutoCommit) ||
                                enableAutoCommit;
        if (TryGet(configuration, "AutoCommitIntervalMs", out int autoCommitIntervalMs))
        {
            ArgumentOutOfRangeException.ThrowIfNegative(autoCommitIntervalMs);
            if (autoCommitIntervalMs == 0)
            {
                autoCommitEnabled = false;
            }
            else
            {
                builder.WithAutoCommitInterval(TimeSpan.FromMilliseconds(autoCommitIntervalMs));
            }
        }

        builder.WithOffsetCommitMode(autoCommitEnabled ? OffsetCommitMode.Auto : OffsetCommitMode.Manual);
        // librdkafka stores offsets when records are delivered, unlike Dekaf's safer default.
        builder.WithOffsetStoreTiming(OffsetStoreTiming.OnDelivery);
        if (TryGet(configuration, "EnableAutoOffsetStore", out bool enableAutoOffsetStore))
        {
            builder.WithAutoOffsetStore(enableAutoOffsetStore);
        }

        if (TryGetEnum(configuration, "AutoOffsetReset", out ConfluentAutoOffsetReset autoOffsetReset))
        {
            builder.WithAutoOffsetReset(MapAutoOffsetReset(autoOffsetReset));
        }

        if (TryGet(configuration, "FetchMinBytes", out int fetchMinBytes))
        {
            builder.WithFetchMinBytes(fetchMinBytes);
        }

        if (TryGet(configuration, "FetchMaxBytes", out int fetchMaxBytes))
        {
            builder.WithFetchMaxBytes(fetchMaxBytes);
        }

        if (TryGet(configuration, "MaxPartitionFetchBytes", out int maxPartitionFetchBytes))
        {
            builder.WithMaxPartitionFetchBytes(maxPartitionFetchBytes);
        }

        builder.WithFetchMaxWait(TimeSpan.FromMilliseconds(
            TryGet(configuration, "FetchWaitMaxMs", out int fetchWaitMaxMs)
                ? fetchWaitMaxMs
                : ConfluentFetchWaitMaxMsDefault));
        if (TryGet(configuration, "MaxPollIntervalMs", out int maxPollIntervalMs))
        {
            builder.WithMaxPollInterval(TimeSpan.FromMilliseconds(maxPollIntervalMs));
        }

        if (TryGet(configuration, "QueuedMinMessages", out int queuedMinMessages))
        {
            builder.WithConfluentQueuedMinMessages(queuedMinMessages);
        }

        if (TryGet(configuration, "QueuedMaxMessagesKbytes", out int queuedMaxMessagesKbytes))
        {
            builder.WithQueuedMaxMessagesKbytes(queuedMaxMessagesKbytes);
        }

        if (TryGet(configuration, "EnablePartitionEof", out bool enablePartitionEof))
        {
            builder.WithPartitionEof(enablePartitionEof);
        }

        builder.WithCheckCrcs(TryGet(configuration, "CheckCrcs", out bool checkCrcs) && checkCrcs);
        builder.WithIsolationLevel(
            TryGetEnum(configuration, "IsolationLevel", out IsolationLevel isolationLevel)
                ? isolationLevel
                : IsolationLevel.ReadCommitted);
        ValidateConsumeResultFields(configuration);

        var clientBuilder = new ConsumerClientBuilder<TKey, TValue>(builder);
        ApplySharedClient(configuration, clientBuilder);
        ApplySecurity(configuration, clientBuilder);
    }

    private static void ApplySharedClient<TBuilder>(
        IConfiguration configuration,
        TBuilder builder)
        where TBuilder : struct, IConfluentClientBuilder
    {
        if (TryGet(configuration, "BootstrapServers", out string bootstrapServers))
        {
            builder.WithBootstrapServers(bootstrapServers);
        }

        if (TryGet(configuration, "ClientId", out string clientId))
        {
            builder.WithClientId(clientId);
        }

        if (TryGet(configuration, "ClientRack", out string clientRack))
        {
            builder.WithClientRack(clientRack);
        }

        if (TryGetEnum(configuration, "ClientDnsLookup", out ClientDnsLookup clientDnsLookup))
        {
            builder.WithClientDnsLookup(clientDnsLookup);
        }

        if (TryGet(configuration, "ConnectionsMaxIdleMs", out int connectionsMaxIdleMs))
        {
            builder.WithConnectionsMaxIdle(connectionsMaxIdleMs == 0
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromMilliseconds(connectionsMaxIdleMs));
        }

        if (TryGet(configuration, "MetadataMaxAgeMs", out int metadataMaxAgeMs))
        {
            builder.WithMetadataMaxAge(TimeSpan.FromMilliseconds(metadataMaxAgeMs));
        }

        if (TryGetEnum(
                configuration,
                "MetadataRecoveryStrategy",
                out MetadataRecoveryStrategy metadataRecoveryStrategy))
        {
            builder.WithMetadataRecoveryStrategy(metadataRecoveryStrategy);
        }

        if (TryGet(
                configuration,
                "MetadataRecoveryRebootstrapTriggerMs",
                out int metadataRecoveryRebootstrapTriggerMs))
        {
            builder.WithMetadataRecoveryRebootstrapTrigger(
                TimeSpan.FromMilliseconds(metadataRecoveryRebootstrapTriggerMs));
        }

        if (TryGet(configuration, "RetryBackoffMs", out int retryBackoffMs))
        {
            builder.WithRetryBackoff(TimeSpan.FromMilliseconds(retryBackoffMs));
        }

        if (TryGet(configuration, "RetryBackoffMaxMs", out int retryBackoffMaxMs))
        {
            builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(retryBackoffMaxMs));
        }

        if (TryGet(configuration, "ReconnectBackoffMs", out int reconnectBackoffMs))
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(reconnectBackoffMs));
        }

        if (TryGet(configuration, "ReconnectBackoffMaxMs", out int reconnectBackoffMaxMs))
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(reconnectBackoffMaxMs));
        }

        if (TryGet(configuration, "SocketConnectionSetupTimeoutMs", out int connectionTimeoutMs))
        {
            builder.WithConnectionTimeout(TimeSpan.FromMilliseconds(connectionTimeoutMs));
        }

        if (TryGet(configuration, "EnableMetricsPush", out bool enableMetricsPush))
        {
            builder.WithMetricsPush(enableMetricsPush);
        }

        if (TryGet(configuration, "SocketKeepaliveEnable", out bool enableTcpKeepAlive))
        {
            builder.WithTcpKeepAlive(enableTcpKeepAlive);
        }

        if (TryGet(configuration, "SocketNagleDisable", out bool disableNagle) && !disableNagle)
        {
            throw new NotSupportedException(
                "Confluent property 'SocketNagleDisable' value 'false' cannot be represented exactly; " +
                "Dekaf always disables Nagle's algorithm.");
        }

        if (TryGet(configuration, "SocketSendBufferBytes", out int socketSendBufferBytes))
        {
            builder.WithSocketSendBufferBytes(socketSendBufferBytes);
        }

        if (TryGet(configuration, "SocketReceiveBufferBytes", out int socketReceiveBufferBytes))
        {
            builder.WithSocketReceiveBufferBytes(socketReceiveBufferBytes);
        }
    }

    private static void ApplySecurity<TBuilder>(
        IConfiguration configuration,
        TBuilder builder)
        where TBuilder : struct, IConfluentClientBuilder
    {
        ConfluentSecurityProtocol protocol = GetSecurityProtocol(configuration);
        bool tlsEnabled = protocol is ConfluentSecurityProtocol.Ssl or ConfluentSecurityProtocol.SaslSsl;
        bool saslEnabled = protocol is ConfluentSecurityProtocol.SaslPlaintext or ConfluentSecurityProtocol.SaslSsl;

        bool hasTlsSettings = HasAny(
            configuration,
            "EnableSslCertificateVerification",
            "SslCaLocation",
            "SslCertificateLocation",
            "SslEndpointIdentificationAlgorithm",
            "SslKeyLocation",
            "SslKeyPassword",
            "SslKeystoreLocation",
            "SslKeystorePassword");
        if (hasTlsSettings && !tlsEnabled)
        {
            throw new InvalidOperationException(
                "Confluent TLS properties require SecurityProtocol to be Ssl or SaslSsl.");
        }

        if (tlsEnabled)
        {
            builder.UseTls(CreateTlsConfig(configuration));
        }

        bool hasSaslSettings = HasAny(
            configuration,
            "SaslKerberosKeytab",
            "SaslKerberosPrincipal",
            "SaslKerberosServiceName",
            "SaslMechanism",
            "SaslOauthbearerClientId",
            "SaslOauthbearerClientSecret",
            "SaslOauthbearerGrantType",
            "SaslOauthbearerMethod",
            "SaslOauthbearerScope",
            "SaslOauthbearerTokenEndpointUrl",
            "SaslPassword",
            "SaslUsername");
        if (hasSaslSettings && !saslEnabled)
        {
            throw new InvalidOperationException(
                "Confluent SASL properties require SecurityProtocol to be SaslPlaintext or SaslSsl.");
        }

        if (!saslEnabled)
        {
            return;
        }

        SaslMechanism mechanism = TryGetEnum(configuration, "SaslMechanism", out ConfluentSaslMechanism configuredMechanism)
            ? MapSaslMechanism(configuredMechanism)
            : SaslMechanism.Gssapi;
        TryGet(configuration, "SaslUsername", out string? username);
        TryGet(configuration, "SaslPassword", out string? password);

        GssapiConfig? gssapi = null;
        OAuthBearerConfig? oauth = null;
        switch (mechanism)
        {
            case SaslMechanism.Plain or SaslMechanism.ScramSha256 or SaslMechanism.ScramSha512:
                if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
                {
                    throw new InvalidOperationException(
                        $"SaslUsername and SaslPassword are required for {mechanism}.");
                }

                break;
            case SaslMechanism.Gssapi:
                gssapi = new GssapiConfig
                {
                    ServiceName = Get(configuration, "SaslKerberosServiceName") ?? "kafka",
                    Principal = Get(configuration, "SaslKerberosPrincipal"),
                    KeytabPath = Get(configuration, "SaslKerberosKeytab")
                };
                break;
            case SaslMechanism.OAuthBearer:
                oauth = CreateOAuthConfig(configuration);
                break;
            default:
                throw new UnreachableException();
        }

        builder.WithSaslOptions(mechanism, username, password, gssapi, oauth);
    }

    private static TlsConfig CreateTlsConfig(IConfiguration configuration)
    {
        string? certificateLocation = Get(configuration, "SslCertificateLocation");
        string? keyLocation = Get(configuration, "SslKeyLocation");
        string? keystoreLocation = Get(configuration, "SslKeystoreLocation");
        if (certificateLocation is not null && keystoreLocation is not null)
        {
            throw new InvalidOperationException(
                "SslCertificateLocation and SslKeystoreLocation cannot both be configured.");
        }

        return new TlsConfig
        {
            CaCertificatePath = Get(configuration, "SslCaLocation"),
            ClientCertificatePath = certificateLocation ?? keystoreLocation,
            ClientKeyPath = keyLocation,
            ClientKeyPassword = Get(configuration, "SslKeyPassword")
                ?? Get(configuration, "SslKeystorePassword"),
            ValidateServerCertificate = !TryGet(
                configuration,
                "EnableSslCertificateVerification",
                out bool validateCertificate) || validateCertificate,
            ValidateServerCertificateHostName = GetEndpointIdentification(configuration)
        };
    }

    private static OAuthBearerConfig CreateOAuthConfig(IConfiguration configuration)
    {
        string method = Get(configuration, "SaslOauthbearerMethod") ?? "Default";
        if (!method.Equals("Oidc", StringComparison.OrdinalIgnoreCase))
        {
            throw UnsupportedValue("SaslOauthbearerMethod", method);
        }

        string? grantType = Get(configuration, "SaslOauthbearerGrantType");
        if (grantType is not null &&
            !grantType.Equals("client_credentials", StringComparison.OrdinalIgnoreCase) &&
            !grantType.Equals("ClientCredentials", StringComparison.OrdinalIgnoreCase))
        {
            throw UnsupportedValue("SaslOauthbearerGrantType", grantType);
        }

        return new OAuthBearerConfig
        {
            TokenEndpointUrl = GetRequired(configuration, "SaslOauthbearerTokenEndpointUrl"),
            ClientId = GetRequired(configuration, "SaslOauthbearerClientId"),
            ClientSecret = Get(configuration, "SaslOauthbearerClientSecret"),
            Scope = Get(configuration, "SaslOauthbearerScope")
        };
    }

    private static ConfluentSecurityProtocol GetSecurityProtocol(IConfiguration configuration)
    {
        string? raw = Get(configuration, "SecurityProtocol");
        if (raw is null)
        {
            return ConfluentSecurityProtocol.Plaintext;
        }

        return Enum.TryParse<ConfluentSecurityProtocol>(NormalizeEnumValue(raw), ignoreCase: true, out ConfluentSecurityProtocol protocol) &&
               Enum.IsDefined(protocol)
            ? protocol
            : throw UnsupportedValue("SecurityProtocol", raw);
    }

    private static bool GetEndpointIdentification(IConfiguration configuration)
    {
        return !TryGetEnum(
            configuration,
            "SslEndpointIdentificationAlgorithm",
            out ConfluentSslEndpointIdentificationAlgorithm algorithm) ||
        algorithm == ConfluentSslEndpointIdentificationAlgorithm.Https;
    }

    private static bool TryGetWholeMilliseconds(
        IConfiguration configuration,
        string key,
        out TimeSpan value)
    {
        if (!TryGet(configuration, key, out double milliseconds))
        {
            value = default;
            return false;
        }

        if (milliseconds != Math.Truncate(milliseconds))
        {
            throw new NotSupportedException(
                $"Confluent property '{key}' value '{milliseconds}' cannot be represented exactly by Dekaf; " +
                "use a whole number of milliseconds.");
        }

        value = TimeSpan.FromMilliseconds(milliseconds);
        return true;
    }

    private static bool TryGetEnum<TEnum>(
        IConfiguration configuration,
        string key,
        out TEnum value)
        where TEnum : struct, Enum
    {
        string? raw = Get(configuration, key);
        if (raw is null)
        {
            value = default;
            return false;
        }

        if (Enum.TryParse<TEnum>(NormalizeEnumValue(raw), ignoreCase: true, out value) &&
            Enum.IsDefined(value))
        {
            return true;
        }

        throw UnsupportedValue(key, raw);
    }

    // Separators are stripped from names only. A numeric value keeps its sign, so Acks "-1"
    // stays All instead of becoming "1" (Leader); undefined numbers still fail Enum.IsDefined.
    private static string NormalizeEnumValue(string value)
    {
        ReadOnlySpan<char> trimmed = value.AsSpan().TrimStart();
        return trimmed.Length > 0 && char.IsLetter(trimmed[0])
            ? value.Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal)
            : value;
    }

    private static void ValidateProducerProperties(IConfiguration configuration)
    {
        ValidateProperties(configuration, s_producerProperties, "ProducerConfig");
    }

    private static void ValidateConsumerProperties(IConfiguration configuration)
    {
        ValidateProperties(configuration, s_consumerProperties, "ConsumerConfig");
    }

    private static void ValidateProperties(
        IConfiguration configuration,
        IReadOnlySet<string> roleProperties,
        string configType)
    {
        foreach (IConfigurationSection child in configuration.GetChildren())
        {
            if (s_clientProperties.Contains(child.Key) || roleProperties.Contains(child.Key))
            {
                continue;
            }

            throw new NotSupportedException(
                $"Confluent {configType} property '{child.Key}' has no exact Dekaf equivalent. " +
                "Remove it or configure the corresponding Dekaf builder API explicitly.");
        }
    }

    private static void ApplyGroupProtocol<TKey, TValue>(
        IConfiguration configuration,
        ConsumerBuilder<TKey, TValue> builder)
    {
        if (TryGetEnum(configuration, "GroupProtocol", out ConfluentGroupProtocol groupProtocol) &&
            groupProtocol != ConfluentGroupProtocol.Consumer)
        {
            throw UnsupportedValue("GroupProtocol", groupProtocol.ToString());
        }

        string? groupProtocolType = Get(configuration, "GroupProtocolType");
        if (groupProtocolType is not null &&
            !groupProtocolType.Equals("consumer", StringComparison.OrdinalIgnoreCase))
        {
            throw UnsupportedValue("GroupProtocolType", groupProtocolType);
        }

        string? assignor = null;
        if (TryGetEnum(
                configuration,
                "PartitionAssignmentStrategy",
                out ConfluentPartitionAssignmentStrategy assignmentStrategy))
        {
            if (assignmentStrategy != ConfluentPartitionAssignmentStrategy.Range)
            {
                throw UnsupportedValue("PartitionAssignmentStrategy", assignmentStrategy.ToString());
            }

            assignor = "range";
        }

        string? remoteAssignor = Get(configuration, "GroupRemoteAssignor");
        if (remoteAssignor is not null)
        {
            if (!remoteAssignor.Equals("range", StringComparison.OrdinalIgnoreCase) &&
                !remoteAssignor.Equals("uniform", StringComparison.OrdinalIgnoreCase))
            {
                throw UnsupportedValue("GroupRemoteAssignor", remoteAssignor);
            }

            if (assignor is not null && !remoteAssignor.Equals(assignor, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "PartitionAssignmentStrategy and GroupRemoteAssignor select different assignors.");
            }

            assignor = remoteAssignor.Equals("range", StringComparison.OrdinalIgnoreCase)
                ? "range"
                : "uniform";
        }

        if (assignor is not null)
        {
            builder.WithGroupRemoteAssignor(assignor);
        }
    }

    private static void ValidateConsumeResultFields(IConfiguration configuration)
    {
        string? fields = Get(configuration, "ConsumeResultFields");
        if (fields is not null && !fields.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            throw UnsupportedValue("ConsumeResultFields", fields);
        }
    }

    private static bool HasAny(IConfiguration configuration, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (configuration.GetSection(key).Exists())
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGet<T>(IConfiguration configuration, string key, out T value)
    {
        IConfigurationSection section = configuration.GetSection(key);
        if (!section.Exists())
        {
            value = default!;
            return false;
        }

        T? bound = section.Get<T>();
        if (bound is null)
        {
            throw new InvalidOperationException(
                $"Confluent property '{key}' could not be bound to {typeof(T).Name}.");
        }

        value = bound;
        return true;
    }

    private static string? Get(IConfiguration configuration, string key)
    {
        IConfigurationSection section = configuration.GetSection(key);
        if (!section.Exists())
        {
            return null;
        }

        return section.Value ?? throw new InvalidOperationException(
            $"Confluent property '{key}' must be a scalar value.");
    }

    private static string GetRequired(IConfiguration configuration, string key)
    {
        string? value = Get(configuration, key);
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"{key} is required for Confluent OAUTHBEARER configuration.");
    }

    private static CompressionType MapCompressionType(ConfluentCompressionType compressionType)
    {
        return compressionType switch
        {
            ConfluentCompressionType.None => CompressionType.None,
            ConfluentCompressionType.Gzip => CompressionType.Gzip,
            ConfluentCompressionType.Snappy => CompressionType.Snappy,
            ConfluentCompressionType.Lz4 => CompressionType.Lz4,
            ConfluentCompressionType.Zstd => CompressionType.Zstd,
            _ => throw new UnreachableException()
        };
    }

    private static PartitionerType MapPartitioner(ConfluentPartitioner partitioner)
    {
        return partitioner switch
        {
            ConfluentPartitioner.Random => PartitionerType.Random,
            ConfluentPartitioner.Consistent => PartitionerType.Consistent,
            ConfluentPartitioner.ConsistentRandom => PartitionerType.ConsistentRandom,
            ConfluentPartitioner.Murmur2 => PartitionerType.Murmur2,
            ConfluentPartitioner.Murmur2Random => PartitionerType.Murmur2Random,
            ConfluentPartitioner.Fnv1a => PartitionerType.Fnv1A,
            ConfluentPartitioner.Fnv1aRandom => PartitionerType.Fnv1ARandom,
            _ => throw new UnreachableException()
        };
    }

    private static AutoOffsetReset MapAutoOffsetReset(ConfluentAutoOffsetReset autoOffsetReset)
    {
        return autoOffsetReset switch
        {
            ConfluentAutoOffsetReset.Earliest => AutoOffsetReset.Earliest,
            ConfluentAutoOffsetReset.Latest => AutoOffsetReset.Latest,
            ConfluentAutoOffsetReset.Error => AutoOffsetReset.None,
            _ => throw new UnreachableException()
        };
    }

    private static SaslMechanism MapSaslMechanism(ConfluentSaslMechanism mechanism)
    {
        return mechanism switch
        {
            ConfluentSaslMechanism.Gssapi => SaslMechanism.Gssapi,
            ConfluentSaslMechanism.Plain => SaslMechanism.Plain,
            ConfluentSaslMechanism.ScramSha256 => SaslMechanism.ScramSha256,
            ConfluentSaslMechanism.ScramSha512 => SaslMechanism.ScramSha512,
            ConfluentSaslMechanism.OAuthBearer => SaslMechanism.OAuthBearer,
            _ => throw new UnreachableException()
        };
    }

    private static NotSupportedException UnsupportedValue(string key, string value)
    {
        return new($"Confluent property '{key}' value '{value}' has no exact Dekaf equivalent.");
    }

    private enum ConfluentSecurityProtocol
    {
        Plaintext,
        Ssl,
        SaslPlaintext,
        SaslSsl
    }

    // Numeric values follow Confluent.Kafka's enum numbering, not Dekaf's.
    private enum ConfluentSaslMechanism
    {
        Gssapi,
        Plain,
        ScramSha256,
        ScramSha512,
        OAuthBearer
    }

    private enum ConfluentSslEndpointIdentificationAlgorithm
    {
        None,
        Https
    }

    private enum ConfluentCompressionType
    {
        None,
        Gzip,
        Snappy,
        Lz4,
        Zstd
    }

    private enum ConfluentPartitioner
    {
        Random,
        Consistent,
        ConsistentRandom,
        Murmur2,
        Murmur2Random,
        Fnv1a,
        Fnv1aRandom
    }

    // Numeric values follow Confluent.Kafka's enum numbering, not Dekaf's.
    private enum ConfluentAutoOffsetReset
    {
        Latest = 0,
        Earliest = 1,
        Error = 2
    }

    private enum ConfluentGroupProtocol
    {
        Classic,
        Consumer
    }

    private enum ConfluentPartitionAssignmentStrategy
    {
        Range,
        RoundRobin,
        CooperativeSticky
    }

    private interface IConfluentClientBuilder
    {
        void WithBootstrapServers(string servers);
        void WithClientId(string clientId);
        void WithClientRack(string clientRack);
        void WithClientDnsLookup(ClientDnsLookup lookup);
        void WithConnectionsMaxIdle(TimeSpan idle);
        void WithMetadataMaxAge(TimeSpan interval);
        void WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy);
        void WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger);
        void WithRetryBackoff(TimeSpan backoff);
        void WithRetryBackoffMax(TimeSpan backoff);
        void WithReconnectBackoff(TimeSpan backoff);
        void WithReconnectBackoffMax(TimeSpan backoff);
        void WithConnectionTimeout(TimeSpan timeout);
        void WithTcpKeepAlive(bool enabled);
        void WithMetricsPush(bool enabled);
        void WithSocketSendBufferBytes(int bytes);
        void WithSocketReceiveBufferBytes(int bytes);
        void UseTls(TlsConfig config);
        void WithSaslOptions(
            SaslMechanism mechanism,
            string? username,
            string? password,
            GssapiConfig? gssapi,
            OAuthBearerConfig? oauth);
    }

    private readonly struct ProducerClientBuilder<TKey, TValue>(ProducerBuilder<TKey, TValue> builder)
        : IConfluentClientBuilder
    {
        public void WithBootstrapServers(string servers)
        {
            builder.WithBootstrapServers(servers);
        }
        public void WithClientId(string clientId)
        {
            builder.WithClientId(clientId);
        }
        public void WithClientRack(string clientRack)
        {
            builder.WithClientRack(clientRack);
        }
        public void WithClientDnsLookup(ClientDnsLookup lookup)
        {
            builder.WithClientDnsLookup(lookup);
        }
        public void WithConnectionsMaxIdle(TimeSpan idle)
        {
            builder.WithConnectionsMaxIdle(idle);
        }
        public void WithMetadataMaxAge(TimeSpan interval)
        {
            builder.WithMetadataMaxAge(interval);
        }
        public void WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy)
        {
            builder.WithMetadataRecoveryStrategy(strategy);
        }
        public void WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger)
        {
            builder.WithMetadataRecoveryRebootstrapTrigger(trigger);
        }
        public void WithRetryBackoff(TimeSpan backoff)
        {
            builder.WithRetryBackoff(backoff);
        }
        public void WithRetryBackoffMax(TimeSpan backoff)
        {
            builder.WithRetryBackoffMax(backoff);
        }
        public void WithReconnectBackoff(TimeSpan backoff)
        {
            builder.WithReconnectBackoff(backoff);
        }
        public void WithReconnectBackoffMax(TimeSpan backoff)
        {
            builder.WithReconnectBackoffMax(backoff);
        }
        public void WithConnectionTimeout(TimeSpan timeout)
        {
            builder.WithConnectionTimeout(timeout);
        }
        public void WithTcpKeepAlive(bool enabled)
        {
            builder.WithTcpKeepAlive(enabled);
        }
        public void WithMetricsPush(bool enabled)
        {
            builder.WithMetricsPush(enabled);
        }
        public void WithSocketSendBufferBytes(int bytes)
        {
            builder.WithSocketSendBufferBytes(bytes);
        }
        public void WithSocketReceiveBufferBytes(int bytes)
        {
            builder.WithSocketReceiveBufferBytes(bytes);
        }
        public void UseTls(TlsConfig config)
        {
            builder.UseTls(config);
        }
        public void WithSaslOptions(
            SaslMechanism mechanism,
            string? username,
            string? password,
            GssapiConfig? gssapi,
            OAuthBearerConfig? oauth)
        {
            builder.WithSaslOptions(mechanism, username, password, gssapi, oauth, awsMskIamConfig: null);
        }
    }

    private readonly struct ConsumerClientBuilder<TKey, TValue>(ConsumerBuilder<TKey, TValue> builder)
        : IConfluentClientBuilder
    {
        public void WithBootstrapServers(string servers)
        {
            builder.WithBootstrapServers(servers);
        }
        public void WithClientId(string clientId)
        {
            builder.WithClientId(clientId);
        }
        public void WithClientRack(string clientRack)
        {
            builder.WithClientRack(clientRack);
        }
        public void WithClientDnsLookup(ClientDnsLookup lookup)
        {
            builder.WithClientDnsLookup(lookup);
        }
        public void WithConnectionsMaxIdle(TimeSpan idle)
        {
            builder.WithConnectionsMaxIdle(idle);
        }
        public void WithMetadataMaxAge(TimeSpan interval)
        {
            builder.WithMetadataMaxAge(interval);
        }
        public void WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy)
        {
            builder.WithMetadataRecoveryStrategy(strategy);
        }
        public void WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger)
        {
            builder.WithMetadataRecoveryRebootstrapTrigger(trigger);
        }
        public void WithRetryBackoff(TimeSpan backoff)
        {
            builder.WithRetryBackoff(backoff);
        }
        public void WithRetryBackoffMax(TimeSpan backoff)
        {
            builder.WithRetryBackoffMax(backoff);
        }
        public void WithReconnectBackoff(TimeSpan backoff)
        {
            builder.WithReconnectBackoff(backoff);
        }
        public void WithReconnectBackoffMax(TimeSpan backoff)
        {
            builder.WithReconnectBackoffMax(backoff);
        }
        public void WithConnectionTimeout(TimeSpan timeout)
        {
            builder.WithConnectionTimeout(timeout);
        }
        public void WithTcpKeepAlive(bool enabled)
        {
            builder.WithTcpKeepAlive(enabled);
        }
        public void WithMetricsPush(bool enabled)
        {
            builder.WithMetricsPush(enabled);
        }
        public void WithSocketSendBufferBytes(int bytes)
        {
            builder.WithSocketSendBufferBytes(bytes);
        }
        public void WithSocketReceiveBufferBytes(int bytes)
        {
            builder.WithSocketReceiveBufferBytes(bytes);
        }
        public void UseTls(TlsConfig config)
        {
            builder.UseTls(config);
        }
        public void WithSaslOptions(
            SaslMechanism mechanism,
            string? username,
            string? password,
            GssapiConfig? gssapi,
            OAuthBearerConfig? oauth)
        {
            builder.WithSaslOptions(mechanism, username, password, gssapi, oauth, awsMskIamConfig: null);
        }
    }
}
