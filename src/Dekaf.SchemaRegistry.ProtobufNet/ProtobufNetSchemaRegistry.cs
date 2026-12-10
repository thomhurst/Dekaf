using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using ProtoBuf.Meta;

namespace Dekaf.SchemaRegistry.ProtobufNet;

/// <summary>
/// Creates Schema Registry serializers and deserializers for protobuf-net contract types
/// (<c>[ProtoContract]</c> / <c>[ProtoMember]</c>).
/// </summary>
/// <remarks>
/// <para>
/// The serializer derives the <c>.proto</c> schema from the contract with protobuf-net, registers or
/// looks it up under the configured subject, and writes the Confluent Protobuf wire format: magic byte,
/// schema ID, message-index array, then the Protobuf payload. Consumers that use Google.Protobuf
/// generated types, in Dekaf or in other clients, can read the data, and the deserializer reads data
/// that those producers write.
/// </para>
/// <para>
/// protobuf-net builds its serializers through reflection, so these APIs are not trimming or
/// Native AOT compatible.
/// </para>
/// </remarks>
public static class ProtobufNetSchemaRegistry
{
    internal const string ReflectionMessage =
        "protobuf-net reflects over contract types and generates serializers at runtime.";

    /// <summary>
    /// Creates a Schema Registry serializer for a protobuf-net contract type.
    /// </summary>
    /// <typeparam name="T">The protobuf-net contract type.</typeparam>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="config">Optional serializer configuration.</param>
    /// <returns>The serializer.</returns>
    /// <exception cref="NotSupportedException">
    /// The generated schema imports a file Schema Registry does not provide, such as <c>protobuf-net/bcl.proto</c>.
    /// </exception>
    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static SchemaRegistrySerializer<T> CreateSerializer<T>(
        ISchemaRegistryClient schemaRegistry,
        ProtobufNetSerializerConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(schemaRegistry);
        config ??= new ProtobufNetSerializerConfig();
        RuntimeTypeModel model = config.TypeModel ?? RuntimeTypeModel.Default;
        var contract = ProtobufNetContract.Create(typeof(T), model, config.Syntax);

        byte[] messageIndexes = contract.MessageIndexes;
        Action<T, IBufferWriter<byte>> serialize = (value, writer) =>
        {
            writer.Write(messageIndexes);
            model.Serialize(writer, value);
        };
        Schema schema = contract.Schema;

        if (config.CustomSubjectNameStrategy is { } custom)
        {
            return new SchemaRegistrySerializer<T>(
                schemaRegistry,
                serialize,
                _ => schema,
                new MessageNameSubjectNameStrategy(custom, contract.FullName),
                config.AutoRegisterSchemas,
                normalizeSchemas: config.NormalizeSchemas);
        }

        if (config.AsyncSubjectNameStrategy is { } asyncStrategy)
        {
            return new SchemaRegistrySerializer<T>(
                schemaRegistry,
                serialize,
                new MessageNameAsyncSubjectNameStrategy(asyncStrategy, contract.FullName),
                () => schema,
                config.AutoRegisterSchemas,
                normalizeSchemas: config.NormalizeSchemas);
        }

        if (config.SubjectNameStrategy is SubjectNameStrategy.RecordName or SubjectNameStrategy.TopicRecordName)
        {
            return new SchemaRegistrySerializer<T>(
                schemaRegistry,
                serialize,
                _ => schema,
                new RecordSubjectNameStrategy(
                    config.SubjectNameStrategy,
                    contract.FullName,
                    config.UseLegacySubjectNames),
                config.AutoRegisterSchemas,
                normalizeSchemas: config.NormalizeSchemas);
        }

        return new SchemaRegistrySerializer<T>(
            schemaRegistry,
            serialize,
            () => schema,
            config.UseLegacySubjectNames,
            config.SubjectNameStrategy,
            config.AutoRegisterSchemas,
            normalizeSchemas: config.NormalizeSchemas);
    }

    /// <summary>
    /// Creates a Schema Registry deserializer for a protobuf-net contract type.
    /// </summary>
    /// <remarks>
    /// The deserializer skips the message-index array and reads the payload into
    /// <typeparamref name="T" />, so the writer's message must be wire-compatible with the contract.
    /// </remarks>
    /// <typeparam name="T">The protobuf-net contract type.</typeparam>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="config">Optional deserializer configuration.</param>
    /// <returns>The deserializer.</returns>
    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static SchemaRegistryDeserializer<T> CreateDeserializer<T>(
        ISchemaRegistryClient schemaRegistry,
        ProtobufNetDeserializerConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(schemaRegistry);
        TypeModel model = config?.TypeModel ?? RuntimeTypeModel.Default;

        return SchemaRegistryDeserializer.Create<T>(
            schemaRegistry,
            (payload, schema) =>
            {
                if (schema.SchemaType != SchemaType.Protobuf)
                {
                    throw new InvalidOperationException(
                        $"Expected a Protobuf schema but the payload references a {schema.SchemaType} schema.");
                }

                int indexesLength = ProtobufNetContract.ReadMessageIndexesLength(payload.Span);
                return model.Deserialize<T>(payload[indexesLength..]);
            });
    }

    private sealed class MessageNameSubjectNameStrategy(ISubjectNameStrategy inner, string messageName)
        : ISubjectNameStrategy
    {
        public string GetSubjectName(string topic, string? recordType, bool isKey)
        {
            return inner.GetSubjectName(topic, messageName, isKey);
        }
    }

    // Forwards the Protobuf message name as the record type. IDelegatingAsyncSubjectNameStrategy lets the
    // serializer subscribe to a wrapped AssociatedNameStrategy's cache updates.
    private sealed class MessageNameAsyncSubjectNameStrategy(IAsyncSubjectNameStrategy inner, string messageName)
        : IAsyncSubjectNameStrategy, IDelegatingAsyncSubjectNameStrategy
    {
        public IAsyncSubjectNameStrategy InnerStrategy => inner;

        public ValueTask<string> GetSubjectNameAsync(
            string topic,
            string? recordType,
            bool isKey,
            CancellationToken cancellationToken = default)
        {
            return inner.GetSubjectNameAsync(topic, messageName, isKey, cancellationToken);
        }
    }

    private sealed class RecordSubjectNameStrategy(
        SubjectNameStrategy strategy,
        string messageName,
        bool useLegacySubjectNames) : ISubjectNameStrategy
    {
        public string GetSubjectName(string topic, string? recordType, bool isKey)
        {
            string suffix = useLegacySubjectNames ? (isKey ? "-key" : "-value") : string.Empty;
            return strategy == SubjectNameStrategy.RecordName
                ? messageName + suffix
                : topic + "-" + messageName + suffix;
        }
    }
}
