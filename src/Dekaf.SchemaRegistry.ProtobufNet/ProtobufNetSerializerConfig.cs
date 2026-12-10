using ProtoBuf.Meta;

namespace Dekaf.SchemaRegistry.ProtobufNet;

/// <summary>
/// Configuration for the protobuf-net Schema Registry serializer.
/// </summary>
public sealed class ProtobufNetSerializerConfig
{
    /// <summary>
    /// Strategy for determining the subject name. Record-based strategies use the fully-qualified
    /// Protobuf message name (<c>package.Message</c>) that protobuf-net generates for the contract.
    /// Default is <see cref="SubjectNameStrategy.TopicName"/>.
    /// This is ignored if <see cref="CustomSubjectNameStrategy"/> or <see cref="AsyncSubjectNameStrategy"/> is set.
    /// </summary>
    public SubjectNameStrategy SubjectNameStrategy
    {
        get; init;
    } = SubjectNameStrategy.TopicName;

    /// <summary>
    /// A custom subject name strategy. It receives the fully-qualified Protobuf message name as
    /// the record type and takes precedence over <see cref="SubjectNameStrategy"/>.
    /// </summary>
    public ISubjectNameStrategy? CustomSubjectNameStrategy
    {
        get; init;
    }

    /// <summary>
    /// Custom asynchronous subject-name strategy. It receives the fully-qualified Protobuf message
    /// name as the record type. Used when <see cref="CustomSubjectNameStrategy"/> is null and takes
    /// precedence over <see cref="SubjectNameStrategy"/>.
    /// </summary>
    public IAsyncSubjectNameStrategy? AsyncSubjectNameStrategy
    {
        get; init;
    }

    /// <summary>
    /// Whether <see cref="SubjectNameStrategy.RecordName"/> and
    /// <see cref="SubjectNameStrategy.TopicRecordName"/> should retain Dekaf's legacy
    /// -key/-value suffix. Default is false.
    /// </summary>
    public bool UseLegacySubjectNames
    {
        get; init;
    }

    /// <summary>
    /// Whether to auto-register the generated schema when producing messages.
    /// When false, the schema must already be registered under the subject. Default is true.
    /// </summary>
    public bool AutoRegisterSchemas
    {
        get; init;
    } = true;

    /// <summary>
    /// Whether schema registration and lookup requests should include normalize=true.
    /// Default is false.
    /// </summary>
    public bool NormalizeSchemas
    {
        get; init;
    }

    /// <summary>
    /// The protobuf-net model that describes the contract types and generates their schema.
    /// Default is <see cref="RuntimeTypeModel.Default"/>.
    /// </summary>
    public RuntimeTypeModel? TypeModel
    {
        get; init;
    }

    /// <summary>
    /// The Protobuf syntax of the generated schema. Default is <see cref="ProtoSyntax.Proto3"/>.
    /// </summary>
    public ProtoSyntax Syntax
    {
        get; init;
    } = ProtoSyntax.Proto3;
}
