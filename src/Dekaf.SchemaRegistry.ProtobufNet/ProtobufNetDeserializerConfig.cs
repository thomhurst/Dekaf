using ProtoBuf.Meta;

namespace Dekaf.SchemaRegistry.ProtobufNet;

/// <summary>
/// Configuration for the protobuf-net Schema Registry deserializer.
/// </summary>
public sealed class ProtobufNetDeserializerConfig
{
    /// <summary>
    /// The protobuf-net model used to read payloads.
    /// Default is <see cref="RuntimeTypeModel.Default"/>.
    /// </summary>
    public TypeModel? TypeModel
    {
        get; init;
    }
}
