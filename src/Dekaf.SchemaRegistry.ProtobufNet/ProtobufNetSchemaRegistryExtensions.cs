using System.Diagnostics.CodeAnalysis;

namespace Dekaf.SchemaRegistry.ProtobufNet;

/// <summary>
/// Extension methods for using protobuf-net Schema Registry serialization with Dekaf builders.
/// </summary>
public static class ProtobufNetSchemaRegistryExtensions
{
    /// <summary>
    /// Configures the producer to serialize values as protobuf-net contracts with Schema Registry framing.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">protobuf-net contract value type.</typeparam>
    /// <param name="builder">The producer builder.</param>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="config">Optional serializer configuration.</param>
    /// <returns>The builder for chaining.</returns>
    [RequiresUnreferencedCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    [RequiresDynamicCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    public static ProducerBuilder<TKey, TValue> UseProtobufNetSchemaRegistry<TKey, TValue>(
        this ProducerBuilder<TKey, TValue> builder,
        ISchemaRegistryClient schemaRegistry,
        ProtobufNetSerializerConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithValueSerializer(ProtobufNetSchemaRegistry.CreateSerializer<TValue>(schemaRegistry, config));
    }

    /// <summary>
    /// Configures the producer to serialize keys and values as protobuf-net contracts with Schema Registry framing.
    /// </summary>
    /// <typeparam name="TKey">protobuf-net contract key type.</typeparam>
    /// <typeparam name="TValue">protobuf-net contract value type.</typeparam>
    /// <param name="builder">The producer builder.</param>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="keyConfig">Optional key serializer configuration.</param>
    /// <param name="valueConfig">Optional value serializer configuration.</param>
    /// <returns>The builder for chaining.</returns>
    [RequiresUnreferencedCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    [RequiresDynamicCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    public static ProducerBuilder<TKey, TValue> UseProtobufNetSchemaRegistryForKeyAndValue<TKey, TValue>(
        this ProducerBuilder<TKey, TValue> builder,
        ISchemaRegistryClient schemaRegistry,
        ProtobufNetSerializerConfig? keyConfig = null,
        ProtobufNetSerializerConfig? valueConfig = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .WithKeySerializer(ProtobufNetSchemaRegistry.CreateSerializer<TKey>(schemaRegistry, keyConfig))
            .WithValueSerializer(ProtobufNetSchemaRegistry.CreateSerializer<TValue>(schemaRegistry, valueConfig));
    }

    /// <summary>
    /// Configures the consumer to deserialize Schema Registry framed Protobuf values into protobuf-net contracts.
    /// </summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <typeparam name="TValue">protobuf-net contract value type.</typeparam>
    /// <param name="builder">The consumer builder.</param>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="config">Optional deserializer configuration.</param>
    /// <returns>The builder for chaining.</returns>
    [RequiresUnreferencedCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    [RequiresDynamicCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    public static ConsumerBuilder<TKey, TValue> UseProtobufNetSchemaRegistry<TKey, TValue>(
        this ConsumerBuilder<TKey, TValue> builder,
        ISchemaRegistryClient schemaRegistry,
        ProtobufNetDeserializerConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithValueDeserializer(ProtobufNetSchemaRegistry.CreateDeserializer<TValue>(schemaRegistry, config));
    }

    /// <summary>
    /// Configures the consumer to deserialize Schema Registry framed Protobuf keys and values into protobuf-net contracts.
    /// </summary>
    /// <typeparam name="TKey">protobuf-net contract key type.</typeparam>
    /// <typeparam name="TValue">protobuf-net contract value type.</typeparam>
    /// <param name="builder">The consumer builder.</param>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="keyConfig">Optional key deserializer configuration.</param>
    /// <param name="valueConfig">Optional value deserializer configuration.</param>
    /// <returns>The builder for chaining.</returns>
    [RequiresUnreferencedCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    [RequiresDynamicCode(ProtobufNetSchemaRegistry.ReflectionMessage)]
    public static ConsumerBuilder<TKey, TValue> UseProtobufNetSchemaRegistryForKeyAndValue<TKey, TValue>(
        this ConsumerBuilder<TKey, TValue> builder,
        ISchemaRegistryClient schemaRegistry,
        ProtobufNetDeserializerConfig? keyConfig = null,
        ProtobufNetDeserializerConfig? valueConfig = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .WithKeyDeserializer(ProtobufNetSchemaRegistry.CreateDeserializer<TKey>(schemaRegistry, keyConfig))
            .WithValueDeserializer(ProtobufNetSchemaRegistry.CreateDeserializer<TValue>(schemaRegistry, valueConfig));
    }
}
