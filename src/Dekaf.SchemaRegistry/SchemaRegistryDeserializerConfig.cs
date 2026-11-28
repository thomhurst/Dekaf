namespace Dekaf.SchemaRegistry;

/// <summary>
/// Subject-name configuration used when deserialization rules execute.
/// </summary>
public sealed class SchemaRegistryDeserializerConfig
{
    private SchemaIdDeserializerStrategy _schemaIdStrategy = SchemaIdDeserializerStrategy.Dual;

    /// <summary>
    /// Strategy used to read the schema identity. The default accepts a GUID header and falls back to the payload prefix.
    /// </summary>
    /// <remarks>
    /// The format-specific deserializers support all strategies. The generic custom deserializer supports
    /// <see cref="SchemaIdDeserializerStrategy.Prefix" /> only. For backward compatibility, the generic
    /// deserializer treats an unconfigured strategy as Prefix; explicitly selecting Dual or Header is rejected.
    /// </remarks>
    public SchemaIdDeserializerStrategy SchemaIdStrategy
    {
        get
        {
            return _schemaIdStrategy;
        }
        init
        {
            _schemaIdStrategy = value;
            IsSchemaIdStrategyConfigured = true;
        }
    }

    internal bool IsSchemaIdStrategyConfigured
    {
        get; private set;
    }

    /// <summary>
    /// Whether to use the latest registered subject version as the reader schema and execute
    /// any migration rules between the writer and reader versions.
    /// </summary>
    public bool UseLatestVersion
    {
        get; init;
    }

    /// <summary>
    /// Strategy used to reconstruct the subject associated with the consumed schema.
    /// </summary>
    public SubjectNameStrategy SubjectNameStrategy
    {
        get; init;
    } = SubjectNameStrategy.TopicName;

    /// <summary>
    /// Custom subject-name strategy. When set, this takes precedence over
    /// <see cref="SubjectNameStrategy" />.
    /// </summary>
    public ISubjectNameStrategy? CustomSubjectNameStrategy
    {
        get; init;
    }

    /// <summary>
    /// Custom asynchronous subject-name strategy. When set and
    /// <see cref="CustomSubjectNameStrategy" /> is null, this takes precedence over
    /// <see cref="SubjectNameStrategy" />.
    /// </summary>
    public IAsyncSubjectNameStrategy? AsyncSubjectNameStrategy
    {
        get; init;
    }

    /// <summary>
    /// Whether record-based strategies retain Dekaf's legacy -key/-value suffix.
    /// </summary>
    public bool UseLegacySubjectNames
    {
        get; init;
    }
}
