using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Dekaf.Serialization;

namespace Dekaf.SchemaRegistry;

/// <summary>
/// JSON serializer that integrates with Schema Registry.
/// Uses the Schema Registry wire format: [magic byte (0)] [schema ID (4 bytes)] [JSON payload].
/// </summary>
/// <remarks>
/// <para>
/// This serializer uses lazy caching for schema IDs. The first time a schema is needed for a
/// particular subject, a synchronous blocking call to the Schema Registry is made.
/// After the first fetch, subsequent serialization calls use the cached schema ID without blocking.
/// </para>
/// <para>
/// The blocking call includes a timeout to prevent indefinite hangs.
/// </para>
/// </remarks>
/// <typeparam name="T">The type to serialize.</typeparam>
public sealed class JsonSchemaRegistrySerializer<T> :
    ISerializer<T>,
    IAsyncSerializerPreparer<T>,
    IRecordHeaderSerializer,
    IAsyncSerializerPreparationAdmission<T>,
    IPreparedSerializer<T>,
    IAsyncDisposable
{
    private const byte MagicByte = 0x00;
    private const int MaxAssociatedNameInvalidationRetries = 4;
    private static readonly TimeSpan s_schemaRegistryTimeout = TimeSpan.FromSeconds(30);

    [ThreadStatic]
    private static JsonWriterCache? s_threadWriterCache;

    private delegate void JsonPayloadSerializer(Utf8JsonWriter writer, T value);

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly JsonPayloadSerializer _serializePayload;
    private readonly JsonSerializerOptions? _jsonOptions;
    private readonly JsonTypeInfo<T>? _jsonTypeInfo;
    private readonly SubjectNameStrategy _subjectNameStrategy;
    private readonly ISubjectNameStrategy? _customSubjectNameStrategy;
    private readonly IAsyncSubjectNameStrategy? _asyncSubjectNameStrategy;
    private readonly bool _autoRegisterSchemas;
    private readonly SchemaSelectionMode _schemaSelectionMode;
    private readonly int? _useSchemaId;
    private readonly SchemaIdSerializerStrategy _schemaIdStrategy;
    private readonly bool _normalizeSchemas;
    private readonly bool _useLegacySubjectNames;
    private readonly Schema _schema;
    private readonly string _recordName;
    private readonly bool _ownsClient;
    private readonly ISchemaRegistryRuleExecutor? _ruleExecutor;
    private readonly IJsonSchemaValidatorFactory? _validatorFactory;
    private readonly IJsonSchemaValidatorFactory? _validationRulesFactory;
    private readonly ValidationRulesExecution _validationRulesExecution;
    private readonly bool _validationRulesFailFast;
    private readonly int _maxSchemaDepth = SchemaDocumentDepth.DefaultMax;

    private readonly SchemaResolutionCache<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> _schemaCache = new();
    private readonly SubjectSchemaIdCache _subjectSchemaIdCache = new();

    bool IRecordHeaderSerializer.ProducesRecordHeaders =>
        _schemaIdStrategy == SchemaIdSerializerStrategy.Header;

    /// <summary>
    /// Creates a new JSON Schema Registry serializer.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonSerializerOptions? jsonOptions = null,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            jsonSchema,
            useLegacySubjectNames: false,
            jsonOptions,
            subjectNameStrategy,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
    }

    /// <summary>Creates a JSON Schema Registry serializer with identity and schema-selection configuration.</summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonSerializerOptions? jsonOptions,
        JsonSchemaSerializerConfig config,
        bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _jsonOptions = CreateJsonOptions(jsonOptions);
        _serializePayload = SerializeWithOptions;
        _subjectNameStrategy = config.SubjectNameStrategy;
        _customSubjectNameStrategy = config.CustomSubjectNameStrategy;
        _asyncSubjectNameStrategy = config.CustomSubjectNameStrategy is null
            ? CreateAsyncSubjectNameStrategy(schemaRegistry, config.SubjectNameStrategy)
            : null;
        _autoRegisterSchemas = config.AutoRegisterSchemas;
        _normalizeSchemas = config.NormalizeSchemas;
        _useLegacySubjectNames = config.UseLegacySubjectNames;
        _ownsClient = ownsClient;
        _ruleExecutor = config.RuleExecutor;
        _useSchemaId = config.UseSchemaId;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            config.UseSchemaId,
            config.UseLatestVersion,
            config.AutoRegisterSchemas);
        _schemaIdStrategy = config.SchemaIdStrategy;
        if (_schemaIdStrategy is not (SchemaIdSerializerStrategy.Prefix or SchemaIdSerializerStrategy.Header))
        {
            throw new ArgumentOutOfRangeException(nameof(config), _schemaIdStrategy, "Unknown schema identity strategy.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(config.MaxSchemaDocumentDepth, 1);
        _maxSchemaDepth = config.MaxSchemaDocumentDepth;
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name, _maxSchemaDepth);
        SubscribeToAssociatedNameInvalidation();
    }

    /// <summary>Creates a JSON Schema Registry serializer with identity configuration and payload validation.</summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonSerializerOptions? jsonOptions,
        JsonSchemaValidationOptions validationOptions,
        JsonSchemaSerializerConfig config,
        bool ownsClient = false)
        : this(schemaRegistry, jsonSchema, jsonOptions, config, ownsClient)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(config.RuleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new JSON Schema Registry serializer with optional payload validation.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonSerializerOptions? jsonOptions,
        JsonSchemaValidationOptions validationOptions,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            jsonSchema,
            useLegacySubjectNames: false,
            jsonOptions,
            subjectNameStrategy,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new JSON Schema Registry serializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="jsonSchema">The JSON schema string for type T.</param>
    /// <param name="jsonOptions">JSON serializer options.</param>
    /// <param name="subjectNameStrategy">Strategy for determining subject names.</param>
    /// <param name="autoRegisterSchemas">Whether to auto-register schemas.</param>
    /// <param name="ownsClient">Whether this serializer owns the client and should dispose it.</param>
    /// <param name="ruleExecutor">Optional rule executor applied to JSON payload bytes.</param>
    /// <param name="normalizeSchemas">Whether to normalize schemas during registration.</param>
    /// <param name="useLegacySubjectNames">Whether RecordName and TopicRecordName should use Dekaf's legacy -key/-value suffixes.</param>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        bool useLegacySubjectNames,
        JsonSerializerOptions? jsonOptions = null,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _jsonOptions = CreateJsonOptions(jsonOptions);
        _serializePayload = SerializeWithOptions;
        _subjectNameStrategy = subjectNameStrategy;
        _asyncSubjectNameStrategy = CreateAsyncSubjectNameStrategy(schemaRegistry, subjectNameStrategy);
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _useLegacySubjectNames = useLegacySubjectNames;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            useSchemaId: null,
            useLatestVersion: false,
            autoRegisterSchemas);
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name);
        SubscribeToAssociatedNameInvalidation();
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry serializer.
    /// </summary>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonTypeInfo<T> jsonTypeInfo,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            jsonSchema,
            jsonTypeInfo,
            useLegacySubjectNames: false,
            subjectNameStrategy,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
    }

    /// <summary>Creates a NativeAOT-safe JSON Schema Registry serializer with identity configuration.</summary>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonTypeInfo<T> jsonTypeInfo,
        JsonSchemaSerializerConfig config,
        bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _jsonTypeInfo = jsonTypeInfo ?? throw new ArgumentNullException(nameof(jsonTypeInfo));
        _serializePayload = SerializeWithTypeInfo;
        _subjectNameStrategy = config.SubjectNameStrategy;
        _customSubjectNameStrategy = config.CustomSubjectNameStrategy;
        _asyncSubjectNameStrategy = config.CustomSubjectNameStrategy is null
            ? CreateAsyncSubjectNameStrategy(schemaRegistry, config.SubjectNameStrategy)
            : null;
        _autoRegisterSchemas = config.AutoRegisterSchemas;
        _normalizeSchemas = config.NormalizeSchemas;
        _useLegacySubjectNames = config.UseLegacySubjectNames;
        _ownsClient = ownsClient;
        _ruleExecutor = config.RuleExecutor;
        _useSchemaId = config.UseSchemaId;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            config.UseSchemaId,
            config.UseLatestVersion,
            config.AutoRegisterSchemas);
        _schemaIdStrategy = config.SchemaIdStrategy;
        if (_schemaIdStrategy is not (SchemaIdSerializerStrategy.Prefix or SchemaIdSerializerStrategy.Header))
        {
            throw new ArgumentOutOfRangeException(nameof(config), _schemaIdStrategy, "Unknown schema identity strategy.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(config.MaxSchemaDocumentDepth, 1);
        _maxSchemaDepth = config.MaxSchemaDocumentDepth;
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name, _maxSchemaDepth);
        SubscribeToAssociatedNameInvalidation();
    }

    /// <summary>Creates a NativeAOT-safe JSON Schema Registry serializer with identity configuration and payload validation.</summary>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonTypeInfo<T> jsonTypeInfo,
        JsonSchemaSerializerConfig config,
        JsonSchemaValidationOptions validationOptions,
        bool ownsClient = false)
        : this(schemaRegistry, jsonSchema, jsonTypeInfo, config, ownsClient)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(config.RuleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry serializer with optional payload validation.
    /// </summary>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonTypeInfo<T> jsonTypeInfo,
        JsonSchemaValidationOptions validationOptions,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            jsonSchema,
            jsonTypeInfo,
            useLegacySubjectNames: false,
            subjectNameStrategy,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry serializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="jsonSchema">The JSON schema string for type T.</param>
    /// <param name="jsonTypeInfo">Source-generated metadata for type T.</param>
    /// <param name="subjectNameStrategy">Strategy for determining subject names.</param>
    /// <param name="autoRegisterSchemas">Whether to auto-register schemas.</param>
    /// <param name="ownsClient">Whether this serializer owns the client and should dispose it.</param>
    /// <param name="ruleExecutor">Optional rule executor applied to JSON payload bytes.</param>
    /// <param name="normalizeSchemas">Whether to normalize schemas during registration.</param>
    /// <param name="useLegacySubjectNames">Whether RecordName and TopicRecordName should use Dekaf's legacy -key/-value suffixes.</param>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        JsonTypeInfo<T> jsonTypeInfo,
        bool useLegacySubjectNames,
        SubjectNameStrategy subjectNameStrategy = SubjectNameStrategy.TopicName,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _jsonTypeInfo = jsonTypeInfo ?? throw new ArgumentNullException(nameof(jsonTypeInfo));
        _serializePayload = SerializeWithTypeInfo;
        _subjectNameStrategy = subjectNameStrategy;
        _asyncSubjectNameStrategy = CreateAsyncSubjectNameStrategy(schemaRegistry, subjectNameStrategy);
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _useLegacySubjectNames = useLegacySubjectNames;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            useSchemaId: null,
            useLatestVersion: false,
            autoRegisterSchemas);
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name);
        SubscribeToAssociatedNameInvalidation();
    }

    /// <summary>
    /// Creates a new JSON Schema Registry serializer with a custom subject strategy and payload validation.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        ISubjectNameStrategy customSubjectNameStrategy,
        JsonSerializerOptions? jsonOptions,
        JsonSchemaValidationOptions validationOptions,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            jsonSchema,
            customSubjectNameStrategy,
            jsonOptions,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new JSON Schema Registry serializer with a custom subject name strategy.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="jsonSchema">The JSON schema string for type T.</param>
    /// <param name="customSubjectNameStrategy">Custom strategy for determining subject names.</param>
    /// <param name="jsonOptions">JSON serializer options.</param>
    /// <param name="autoRegisterSchemas">Whether to auto-register schemas.</param>
    /// <param name="ownsClient">Whether this serializer owns the client and should dispose it.</param>
    /// <param name="ruleExecutor">Optional rule executor applied to JSON payload bytes.</param>
    /// <param name="normalizeSchemas">Whether to normalize schemas during registration.</param>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        ISubjectNameStrategy customSubjectNameStrategy,
        JsonSerializerOptions? jsonOptions = null,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _customSubjectNameStrategy = customSubjectNameStrategy ?? throw new ArgumentNullException(nameof(customSubjectNameStrategy));
        _jsonOptions = CreateJsonOptions(jsonOptions);
        _serializePayload = SerializeWithOptions;
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            useSchemaId: null,
            useLatestVersion: false,
            autoRegisterSchemas);
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name);
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry serializer with a custom subject strategy and payload validation.
    /// </summary>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        ISubjectNameStrategy customSubjectNameStrategy,
        JsonTypeInfo<T> jsonTypeInfo,
        JsonSchemaValidationOptions validationOptions,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            jsonSchema,
            customSubjectNameStrategy,
            jsonTypeInfo,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry serializer with a custom subject name strategy.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="jsonSchema">The JSON schema string for type T.</param>
    /// <param name="customSubjectNameStrategy">Custom strategy for determining subject names.</param>
    /// <param name="jsonTypeInfo">Source-generated metadata for type T.</param>
    /// <param name="autoRegisterSchemas">Whether to auto-register schemas.</param>
    /// <param name="ownsClient">Whether this serializer owns the client and should dispose it.</param>
    /// <param name="ruleExecutor">Optional rule executor applied to JSON payload bytes.</param>
    /// <param name="normalizeSchemas">Whether to normalize schemas during registration.</param>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        string jsonSchema,
        ISubjectNameStrategy customSubjectNameStrategy,
        JsonTypeInfo<T> jsonTypeInfo,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _customSubjectNameStrategy = customSubjectNameStrategy ?? throw new ArgumentNullException(nameof(customSubjectNameStrategy));
        _jsonTypeInfo = jsonTypeInfo ?? throw new ArgumentNullException(nameof(jsonTypeInfo));
        _serializePayload = SerializeWithTypeInfo;
        _autoRegisterSchemas = autoRegisterSchemas;
        _normalizeSchemas = normalizeSchemas;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            useSchemaId: null,
            useLatestVersion: false,
            autoRegisterSchemas);
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name);
    }

    /// <summary>
    /// Creates a new JSON Schema Registry serializer with an asynchronous subject-name strategy.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        IAsyncSubjectNameStrategy asyncSubjectNameStrategy,
        string jsonSchema,
        JsonSerializerOptions? jsonOptions = null,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _asyncSubjectNameStrategy = CreateAsyncSubjectNameStrategyState(
            asyncSubjectNameStrategy ?? throw new ArgumentNullException(nameof(asyncSubjectNameStrategy)));
        _jsonOptions = CreateJsonOptions(jsonOptions);
        _serializePayload = SerializeWithOptions;
        _autoRegisterSchemas = autoRegisterSchemas;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            useSchemaId: null,
            useLatestVersion: false,
            autoRegisterSchemas);
        _normalizeSchemas = normalizeSchemas;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name);
        SubscribeToAssociatedNameInvalidation();
    }

    /// <summary>
    /// Creates a JSON Schema Registry serializer with an asynchronous subject-name strategy
    /// and optional payload validation.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        IAsyncSubjectNameStrategy asyncSubjectNameStrategy,
        string jsonSchema,
        JsonSerializerOptions? jsonOptions,
        JsonSchemaValidationOptions validationOptions,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            asyncSubjectNameStrategy,
            jsonSchema,
            jsonOptions,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a NativeAOT-safe JSON Schema Registry serializer with an asynchronous
    /// subject-name strategy.
    /// </summary>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        IAsyncSubjectNameStrategy asyncSubjectNameStrategy,
        string jsonSchema,
        JsonTypeInfo<T> jsonTypeInfo,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _asyncSubjectNameStrategy = CreateAsyncSubjectNameStrategyState(
            asyncSubjectNameStrategy ?? throw new ArgumentNullException(nameof(asyncSubjectNameStrategy)));
        _jsonTypeInfo = jsonTypeInfo ?? throw new ArgumentNullException(nameof(jsonTypeInfo));
        _serializePayload = SerializeWithTypeInfo;
        _autoRegisterSchemas = autoRegisterSchemas;
        _schemaSelectionMode = SchemaRegistrySerializerConfigValidator.ValidateAndResolve(
            useSchemaId: null,
            useLatestVersion: false,
            autoRegisterSchemas);
        _normalizeSchemas = normalizeSchemas;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
        _schema = new Schema
        {
            SchemaType = SchemaType.Json,
            SchemaString = jsonSchema
        };
        _recordName = SubjectNameResolver.GetRecordName(_schema, typeof(T).FullName ?? typeof(T).Name);
        SubscribeToAssociatedNameInvalidation();
    }

    /// <summary>
    /// Creates a NativeAOT-safe JSON Schema Registry serializer with an asynchronous
    /// subject-name strategy and optional payload validation.
    /// </summary>
    public JsonSchemaRegistrySerializer(
        ISchemaRegistryClient schemaRegistry,
        IAsyncSubjectNameStrategy asyncSubjectNameStrategy,
        string jsonSchema,
        JsonTypeInfo<T> jsonTypeInfo,
        JsonSchemaValidationOptions validationOptions,
        bool autoRegisterSchemas = true,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null,
        bool normalizeSchemas = false)
        : this(
            schemaRegistry,
            asyncSubjectNameStrategy,
            jsonSchema,
            jsonTypeInfo,
            autoRegisterSchemas,
            ownsClient,
            ruleExecutor,
            normalizeSchemas)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        _validatorFactory = validationOptions.GetSerializerFactory();
        _validationRulesFactory = validationOptions.GetValidationRulesFactory(ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Resolves and caches the subject, schema ID, and schema for a serialization context.
    /// </summary>
    public ValueTask<ResolvedSchemaContext> PrepareAsync(
        string topic,
        T value,
        bool isKey = false,
        CancellationToken cancellationToken = default)
    {
        if (_subjectSchemaIdCache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            return new ValueTask<ResolvedSchemaContext>(ToResolvedContext(cached));
        }

        return PrepareCoreAsync(topic, isKey, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask PrepareAsync(
        T value,
        SerializationContext context,
        CancellationToken cancellationToken = default)
    {
        ValueTask<ResolvedSchemaContext> preparation = PrepareAsync(
            context.Topic,
            value,
            context.Component == SerializationComponent.Key,
            cancellationToken);
        if (preparation.IsCompletedSuccessfully)
        {
            _ = preparation.Result;
            return ValueTask.CompletedTask;
        }

        return AwaitPreparationAsync(preparation);

        static async ValueTask AwaitPreparationAsync(ValueTask<ResolvedSchemaContext> preparation)
        {
            _ = await preparation.ConfigureAwait(false);
        }
    }

    ValueTask<SerializerPreparationAdmission>
        IAsyncSerializerPreparationAdmission<T>.PrepareForSerializationAsync(
            T value,
            SerializationContext context,
            CancellationToken cancellationToken)
    {
        ValueTask<ResolvedSchemaContext> preparation = PrepareAsync(
            context.Topic,
            value,
            context.Component == SerializationComponent.Key,
            cancellationToken);
        return preparation.IsCompletedSuccessfully
            ? new ValueTask<SerializerPreparationAdmission>(
                ToAdmission(preparation.Result))
            : AwaitAdmissionAsync(this, preparation);

        static async ValueTask<SerializerPreparationAdmission> AwaitAdmissionAsync(
            JsonSchemaRegistrySerializer<T> serializer,
            ValueTask<ResolvedSchemaContext> pending)
        {
            return serializer.ToAdmission(await pending.ConfigureAwait(false));
        }
    }

    public void Serialize<TWriter>(T value, ref TWriter destination, SerializationContext context)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry = GetSchemaForContext(context.Topic, context.Component == SerializationComponent.Key);
        int schemaId = schemaEntry.SchemaId;

        using var payloadLease = new SchemaRegistryBuffers.Lease();
        ArrayBufferWriter<byte> payloadBuffer = payloadLease.Buffer;

        JsonWriterCache writerCache = s_threadWriterCache ?? new JsonWriterCache();
        s_threadWriterCache = null;
        try
        {
            Utf8JsonWriter jsonWriter = writerCache.GetWriter(payloadBuffer, _jsonTypeInfo?.Options ?? _jsonOptions!);

            try
            {
                _serializePayload(jsonWriter, value);
                jsonWriter.Flush();
            }
            catch
            {
                writerCache.DiscardCurrent();
                throw;
            }

            ReadOnlyMemory<byte> payload = payloadBuffer.WrittenMemory;
            IJsonSchemaValidator? validator = _validatorFactory?.GetOrCreate(schemaEntry.Schema!);
            IJsonSchemaValidator? validationRules = _validationRulesFactory?.GetOrCreate(schemaEntry.Schema!);

            if (_ruleExecutor is null)
            {
                if (validationRules is null)
                {
                    validator?.Validate(payload.Span, schemaId);
                }
                else
                {
                    if (_validationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
                    {
                        validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                    }

                    validator?.Validate(payload.Span, schemaId);
                    if (_validationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                    {
                        validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                    }
                }
            }
            else
            {
                var ruleContext = SchemaRegistryRuleContext.Rent(
                    context.Topic,
                    context.Component,
                    schemaId,
                    schemaEntry.Subject,
                    schemaEntry.Schema,
                    SchemaRegistryPayloadFormat.Json);
                try
                {
                    if (_ruleExecutor is SchemaRegistryRuleExecutor builtInRuleExecutor &&
                        (validator is not null || validationRules is not null))
                    {
                        payload = builtInRuleExecutor.TransformSerializedPayload(
                            payload,
                            ruleContext,
                            validator,
                            schemaId,
                            validationRules,
                            _validationRulesExecution,
                            _validationRulesFailFast);
                    }
                    else
                    {
                        if (validationRules is not null &&
                            _validationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
                        {
                            validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                        }

                        validator?.Validate(payload.Span, schemaId);
                        payload = _ruleExecutor.TransformSerializedPayload(payload, ruleContext);
                        if (validationRules is not null &&
                            _validationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                        {
                            validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                        }
                    }
                }
                finally
                {
                    ruleContext.Return();
                }
            }

            int totalSize;
            if (_schemaIdStrategy == SchemaIdSerializerStrategy.Prefix)
            {
                totalSize = SchemaIdentityFraming.SchemaIdFrameSize + payload.Length;
                Span<byte> span = destination.GetSpan(totalSize);
                span[0] = MagicByte;
                BinaryPrimitives.WriteInt32BigEndian(span.Slice(1, 4), schemaId);
                payload.Span.CopyTo(span.Slice(SchemaIdentityFraming.SchemaIdFrameSize));
            }
            else
            {
                totalSize = payload.Length;
                Span<byte> span = destination.GetSpan(totalSize);
                SchemaIdentitySerialization.WriteIdentity(
                    span,
                    context,
                    in schemaEntry,
                    SchemaIdSerializerStrategy.Header);
                payload.Span.CopyTo(span);
            }

            destination.Advance(totalSize);
        }
        finally
        {
            if (payloadBuffer.Capacity > 1024 * 1024)
            {
                writerCache.DiscardCurrent();
            }

            s_threadWriterCache = writerCache;
        }
    }

    void IAsyncSerializerPreparationAdmission<T>.SerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        in SerializerPreparationAdmission admission)
    {
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry = SubjectSchemaIdCache.FromAdmission(
            context.Topic,
            context.Component == SerializationComponent.Key,
            admission);
        SerializeCore(value, ref destination, context, schemaEntry);
    }

    bool IPreparedSerializer<T>.TrySerializePrepared<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context)
    {
        bool isKey = context.Component == SerializationComponent.Key;
        if (!_subjectSchemaIdCache.TryGet(context.Topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry)
            && (_asyncSubjectNameStrategy is not SerializerSubjectNameStrategyState state
                || !Volatile.Read(ref state.Cache).TryGet(context.Topic, isKey, out schemaEntry)))
        {
            return false;
        }

        SerializeCore(value, ref destination, context, schemaEntry);
        return true;
    }

    // Keep the public Serialize body inline; routing it through this helper measured 5.5% slower.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SerializeCore<TWriter>(
        T value,
        ref TWriter destination,
        SerializationContext context,
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry schemaEntry)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        int schemaId = schemaEntry.SchemaId;

        using var payloadLease = new SchemaRegistryBuffers.Lease();
        ArrayBufferWriter<byte> payloadBuffer = payloadLease.Buffer;

        JsonWriterCache writerCache = s_threadWriterCache ?? new JsonWriterCache();
        s_threadWriterCache = null;
        try
        {
            Utf8JsonWriter jsonWriter = writerCache.GetWriter(payloadBuffer, _jsonTypeInfo?.Options ?? _jsonOptions!);

            try
            {
                _serializePayload(jsonWriter, value);
                jsonWriter.Flush();
            }
            catch
            {
                writerCache.DiscardCurrent();
                throw;
            }

            ReadOnlyMemory<byte> payload = payloadBuffer.WrittenMemory;
            IJsonSchemaValidator? validator = _validatorFactory?.GetOrCreate(schemaEntry.Schema!);
            IJsonSchemaValidator? validationRules = _validationRulesFactory?.GetOrCreate(schemaEntry.Schema!);
            if (_ruleExecutor is null)
            {
                if (validationRules is null)
                {
                    validator?.Validate(payload.Span, schemaId);
                }
                else
                {
                    if (_validationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
                    {
                        validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                    }

                    validator?.Validate(payload.Span, schemaId);
                    if (_validationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                    {
                        validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                    }
                }
            }
            else
            {
                var ruleContext = SchemaRegistryRuleContext.Rent(
                    context.Topic,
                    context.Component,
                    schemaId,
                    schemaEntry.Subject,
                    schemaEntry.Schema,
                    SchemaRegistryPayloadFormat.Json);
                try
                {
                    if (_ruleExecutor is SchemaRegistryRuleExecutor builtInRuleExecutor &&
                        (validator is not null || validationRules is not null))
                    {
                        payload = builtInRuleExecutor.TransformSerializedPayload(
                            payload,
                            ruleContext,
                            validator,
                            schemaId,
                            validationRules,
                            _validationRulesExecution,
                            _validationRulesFailFast);
                    }
                    else
                    {
                        if (validationRules is not null &&
                            _validationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
                        {
                            validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                        }

                        validator?.Validate(payload.Span, schemaId);
                        payload = _ruleExecutor.TransformSerializedPayload(payload, ruleContext);
                        if (validationRules is not null &&
                            _validationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                        {
                            validationRules.ValidateRules(payload, schemaId, _validationRulesFailFast);
                        }
                    }
                }
                finally
                {
                    ruleContext.Return();
                }
            }

            int totalSize;
            if (_schemaIdStrategy == SchemaIdSerializerStrategy.Prefix)
            {
                totalSize = SchemaIdentityFraming.SchemaIdFrameSize + payload.Length;
                Span<byte> span = destination.GetSpan(totalSize);
                span[0] = MagicByte;
                BinaryPrimitives.WriteInt32BigEndian(span.Slice(1, 4), schemaId);
                payload.Span.CopyTo(span.Slice(SchemaIdentityFraming.SchemaIdFrameSize));
            }
            else
            {
                totalSize = payload.Length;
                Span<byte> span = destination.GetSpan(totalSize);
                SchemaIdentitySerialization.WriteIdentity(
                    span,
                    context,
                    in schemaEntry,
                    SchemaIdSerializerStrategy.Header);
                payload.Span.CopyTo(span);
            }

            destination.Advance(totalSize);
        }
        finally
        {
            if (payloadBuffer.Capacity > 1024 * 1024)
            {
                writerCache.DiscardCurrent();
            }

            s_threadWriterCache = writerCache;
        }
    }

    private SerializerPreparationAdmission ToAdmission(in ResolvedSchemaContext context)
    {
        byte[]? schemaGuidFrame = _schemaIdStrategy == SchemaIdSerializerStrategy.Header
            ? context.SchemaGuidFrame
            : null;
        return new(context.Subject, context.SchemaId, context.Schema, schemaGuidFrame);
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry GetSchemaForContext(string topic, bool isKey)
    {
        if (_subjectSchemaIdCache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            return cached;
        }

        return GetSchemaForContextSlow(topic, isKey);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SubjectSchemaIdCache.SubjectSchemaIdCacheEntry GetSchemaForContextSlow(string topic, bool isKey)
    {
        var state = _asyncSubjectNameStrategy as SerializerSubjectNameStrategyState;
        SubjectSchemaIdCache cache = state is not null
            ? Volatile.Read(ref state.Cache)
            : _subjectSchemaIdCache;
        if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
        {
            return cached;
        }

        if (state is not null)
        {
            throw new InvalidOperationException(
                "The asynchronous subject-name strategy requires PrepareAsync before serialization.");
        }

        return cache.GetOrAdd(
            topic,
            isKey,
            this,
            static (serializer, topic, isKey) => serializer.GetSubjectName(topic, isKey),
            static (serializer, subject) => serializer.ResolveSchema(subject));
    }

    private SubjectSchemaIdCache.SubjectSchemaIdCacheValue ResolveSchema(string subject)
    {
        return _schemaCache.Resolve(
            subject,
            _schema,
            this,
            static (serializer, resolvedSubject, schema) =>
                serializer.FetchSchemaWithTimeoutAsync(resolvedSubject, schema),
            s_schemaRegistryTimeout);
    }

    private ValueTask<ResolvedSchemaContext> PrepareCoreAsync(
        string topic,
        bool isKey,
        CancellationToken cancellationToken)
    {
        if (_asyncSubjectNameStrategy is not null)
        {
            var state = (SerializerSubjectNameStrategyState)_asyncSubjectNameStrategy;
            SubjectSchemaIdCache cache = Volatile.Read(ref state.Cache);
            if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached))
            {
                return new ValueTask<ResolvedSchemaContext>(ToResolvedContext(cached));
            }

            return PrepareAssociatedCoreAsync(
                topic,
                isKey,
                cache,
                cancellationToken);
        }

        SubjectSchemaIdCache standardCache = _subjectSchemaIdCache;
        string subject = GetSubjectName(topic, isKey);
        ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolved = _schemaCache.ResolveAsync(
            subject,
            _schema,
            this,
            static (serializer, resolvedSubject, schema) =>
                serializer.FetchSchemaWithTimeoutAsync(resolvedSubject, schema),
            cancellationToken);
        if (resolved.IsCompletedSuccessfully)
        {
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = resolved.Result;
            return new ValueTask<ResolvedSchemaContext>(ToResolvedContext(
                standardCache.CacheEntry(
                    topic,
                    isKey,
                    subject,
                    in value)));
        }

        return AwaitSchemaAsync(topic, isKey, subject, standardCache, resolved);

        static async ValueTask<ResolvedSchemaContext> AwaitSchemaAsync(
            string topic,
            bool isKey,
            string subject,
            SubjectSchemaIdCache cache,
            ValueTask<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> resolved)
        {
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await resolved.ConfigureAwait(false);
            return ToResolvedContext(cache.CacheEntry(
                topic,
                isKey,
                subject,
                in value));
        }
    }

    private async ValueTask<ResolvedSchemaContext> PrepareAssociatedCoreAsync(
        string topic,
        bool isKey,
        SubjectSchemaIdCache cache,
        CancellationToken cancellationToken)
    {
        var state = (SerializerSubjectNameStrategyState)_asyncSubjectNameStrategy!;
        for (int attempt = 0; attempt < MaxAssociatedNameInvalidationRetries; attempt++)
        {
            string subject = await state.GetSubjectNameAsync(
                topic,
                _recordName,
                isKey,
                cancellationToken).ConfigureAwait(false);
            SubjectSchemaIdCache.SubjectSchemaIdCacheValue value = await _schemaCache.ResolveAsync(
                subject,
                _schema,
                this,
                static (serializer, resolvedSubject, schema) =>
                    serializer.FetchSchemaWithTimeoutAsync(resolvedSubject, schema),
                cancellationToken).ConfigureAwait(false);
            if (ReferenceEquals(cache, Volatile.Read(ref state.Cache)))
            {
                SubjectSchemaIdCache.SubjectSchemaIdCacheEntry cached = cache.CacheEntry(
                    topic,
                    isKey,
                    subject,
                    in value);
                if (ReferenceEquals(cache, Volatile.Read(ref state.Cache)))
                {
                    return ToResolvedContext(cached);
                }
            }

            cache = Volatile.Read(ref state.Cache);
            if (cache.TryGet(topic, isKey, out SubjectSchemaIdCache.SubjectSchemaIdCacheEntry current))
            {
                return ToResolvedContext(current);
            }
        }

        throw new InvalidOperationException(
            "Associated-name cache changed repeatedly while preparing the JSON serializer.");
    }

    private Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> FetchSchemaWithTimeoutAsync(
        string subject,
        Schema schema)
    {
        return SchemaRegistryOperationTimeout.ExecuteAsync(
            cancellationToken => FetchSchemaAsync(subject, schema, cancellationToken),
            s_schemaRegistryTimeout,
            "Schema Registry resolution timed out.");
    }

    private async Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> FetchSchemaAsync(
        string subject,
        Schema schema,
        CancellationToken cancellationToken)
    {
        if (_schemaSelectionMode == SchemaSelectionMode.ExplicitId)
        {
            int schemaId = _useSchemaId!.Value;
            Schema explicitSchema = await _schemaRegistry.GetSchemaAsync(
                    schemaId,
                    subject,
                    cancellationToken)
                .ConfigureAwait(false);
            ValidateSchemaFormat(schemaId, explicitSchema);
            ValidateSelectedSchema(schemaId, explicitSchema, schema, _maxSchemaDepth);
            return await CreateResolvedValueAsync(
                    subject,
                    schemaId,
                    explicitSchema,
                    registeredSchema: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (_schemaSelectionMode == SchemaSelectionMode.Latest)
        {
            RegisteredSchema latest = await _schemaRegistry.GetSchemaBySubjectAsync(
                    subject,
                    "latest",
                    cancellationToken)
                .ConfigureAwait(false);
            ValidateSchemaFormat(latest.Id, latest.Schema);
            return await CreateResolvedValueAsync(
                    subject,
                    latest.Id,
                    latest.Schema,
                    latest,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (_schemaSelectionMode == SchemaSelectionMode.AutoRegister)
        {
            int schemaId = _normalizeSchemas
                ? await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    schema,
                    normalize: true,
                    cancellationToken).ConfigureAwait(false)
                : await _schemaRegistry.GetOrRegisterSchemaAsync(
                    subject,
                    schema,
                    cancellationToken).ConfigureAwait(false);
            Schema registeredSchema = _ruleExecutor is SchemaRegistryRuleExecutor
                ? await _schemaRegistry.GetSchemaAsync(schemaId, subject, cancellationToken).ConfigureAwait(false)
                : _validatorFactory is not null || _validationRulesFactory is not null
                    ? await _schemaRegistry.GetSchemaAsync(schemaId, cancellationToken).ConfigureAwait(false)
                    : schema;
            return await CreateResolvedValueAsync(
                    subject,
                    schemaId,
                    registeredSchema,
                    registeredSchema: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        RegisteredSchema registered = await LookupConfiguredSchemaAsync(subject, schema, cancellationToken)
            .ConfigureAwait(false);
        ValidateSchemaFormat(registered.Id, registered.Schema);
        return await CreateResolvedValueAsync(
                subject,
                registered.Id,
                registered.Schema,
                registered,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<RegisteredSchema> LookupConfiguredSchemaAsync(
        string subject,
        Schema configuredSchema,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _schemaRegistry.LookupSchemaAsync(
                    subject,
                    configuredSchema,
                    ignoreDeletedSchemas: true,
                    normalize: _normalizeSchemas,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SchemaRegistryException exception) when (exception.ErrorCode is 404 or 40403)
        {
            // Schema Registry includes metadata and rules in lookup equality. Constructor-created
            // JSON schemas do not carry those fields, so recover the newest semantic match and
            // retain its registered rule metadata on this cached cold path.
            var documentOptions = new JsonDocumentOptions { MaxDepth = _maxSchemaDepth };
            var configuredDocument = JsonNode.Parse(configuredSchema.SchemaString, documentOptions: documentOptions);
            IReadOnlyList<int> versions = await _schemaRegistry.GetVersionsAsync(subject, cancellationToken)
                .ConfigureAwait(false);
            for (int index = versions.Count - 1; index >= 0; index--)
            {
                RegisteredSchema candidate = await _schemaRegistry.GetSchemaBySubjectAsync(
                        subject,
                        versions[index].ToString(CultureInfo.InvariantCulture),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (candidate.Schema.SchemaType == SchemaType.Json &&
                    JsonNode.DeepEquals(
                        JsonNode.Parse(candidate.Schema.SchemaString, documentOptions: documentOptions),
                        configuredDocument))
                {
                    return candidate;
                }
            }

            throw;
        }
    }

    private Task<SubjectSchemaIdCache.SubjectSchemaIdCacheValue> CreateResolvedValueAsync(
        string subject,
        int schemaId,
        Schema schema,
        RegisteredSchema? registeredSchema,
        CancellationToken cancellationToken)
    {
        return SchemaIdentityResolution.CreateSerializerValueAsync(
            _schemaRegistry,
            subject,
            schemaId,
            schema,
            _schemaIdStrategy,
            _normalizeSchemas,
            registeredSchema,
            cancellationToken);
    }

    private static void ValidateSchemaFormat(int schemaId, Schema schema)
    {
        if (schema.SchemaType != SchemaType.Json)
        {
            throw new InvalidOperationException(
                $"Schema ID {schemaId} has format {schema.SchemaType}; expected {SchemaType.Json}.");
        }
    }

    private static void ValidateSelectedSchema(
        int schemaId,
        Schema selectedSchema,
        Schema configuredSchema,
        int maxSchemaDepth)
    {
        var documentOptions = new JsonDocumentOptions { MaxDepth = maxSchemaDepth };
        if (!JsonNode.DeepEquals(
                JsonNode.Parse(selectedSchema.SchemaString, documentOptions: documentOptions),
                JsonNode.Parse(configuredSchema.SchemaString, documentOptions: documentOptions)))
        {
            throw new InvalidOperationException(
                $"Schema ID {schemaId} does not match the configured JSON schema.");
        }
    }

    private static ResolvedSchemaContext ToResolvedContext(
        SubjectSchemaIdCache.SubjectSchemaIdCacheEntry entry)
    {
        return new(entry.Subject!, entry.SchemaId, entry.Schema!)
        {
            SchemaGuidFrame = entry.SchemaGuidFrame
        };
    }

    private string GetSubjectName(string topic, bool isKey)
    {
        if (_customSubjectNameStrategy is not null)
        {
            return _customSubjectNameStrategy.GetSubjectName(topic, _recordName, isKey);
        }

        return SubjectNameResolver.GetSubjectName(
            _subjectNameStrategy,
            topic,
            _recordName,
            isKey,
            _useLegacySubjectNames);
    }

    private static IAsyncSubjectNameStrategy? CreateAsyncSubjectNameStrategy(
        ISchemaRegistryClient schemaRegistry,
        SubjectNameStrategy strategy)
    {
        return strategy == SubjectNameStrategy.AssociatedName
            ? CreateAsyncSubjectNameStrategyState(new AssociatedNameStrategy(schemaRegistry))
            : null;
    }

    private static SerializerSubjectNameStrategyState CreateAsyncSubjectNameStrategyState(
        IAsyncSubjectNameStrategy strategy)
    {
        return new(strategy);
    }

    private void SubscribeToAssociatedNameInvalidation()
    {
        if (_asyncSubjectNameStrategy is SerializerSubjectNameStrategyState
            {
                Strategy: AssociatedNameStrategy associatedNameStrategy
            } state)
        {
            associatedNameStrategy.RegisterCacheInvalidationTarget(state);
        }
    }

    private sealed class SerializerSubjectNameStrategyState(IAsyncSubjectNameStrategy strategy) :
        IAsyncSubjectNameStrategy,
        IAssociatedNameCacheInvalidationTarget
    {
        internal IAsyncSubjectNameStrategy Strategy
        {
            get;
        } = strategy;
        internal SubjectSchemaIdCache Cache = new();

        public ValueTask<string> GetSubjectNameAsync(
            string topic,
            string? recordType,
            bool isKey,
            CancellationToken cancellationToken = default)
        {
            return Strategy.GetSubjectNameAsync(topic, recordType, isKey, cancellationToken);
        }

        void IAssociatedNameCacheInvalidationTarget.InvalidateAssociatedNameCache()
        {
            Volatile.Write(ref Cache, new SubjectSchemaIdCache());
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _schemaRegistry.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private static JsonSerializerOptions CreateJsonOptions(JsonSerializerOptions? jsonOptions)
    {
        return jsonOptions ?? new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON serialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON serialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    private void SerializeWithOptions(Utf8JsonWriter writer, T value)
    {
        JsonSerializer.Serialize(writer, value, _jsonOptions);
    }

    private void SerializeWithTypeInfo(Utf8JsonWriter writer, T value)
    {
        JsonSerializer.Serialize(writer, value, _jsonTypeInfo!);
    }
}

/// <summary>
/// JSON deserializer that integrates with Schema Registry.
/// Handles the wire format: [magic byte (0)] [schema ID (4 bytes)] [JSON payload].
/// </summary>
/// <remarks>
/// <para>
/// This deserializer fetches the schema from Schema Registry for validation on first access.
/// Schemas are cached internally by the Schema Registry client after first fetch.
/// </para>
/// <para>
/// The blocking call includes a timeout to prevent indefinite hangs.
/// </para>
/// <para>
/// Kafka value tombstones return <see langword="default"/> without reading Confluent framing
/// or contacting Schema Registry. This is <see langword="null"/> for reference and nullable
/// types; non-nullable value types receive their normal default value.
/// </para>
/// </remarks>
/// <typeparam name="T">The type to deserialize.</typeparam>
public sealed class JsonSchemaRegistryDeserializer<T> :
    IDeserializer<T>,
    IRecordHeaderDeserializer<T>,
    ICallerOwnedHeaderDeserializer<T>,
    IRecordHeaderRoutingProvider,
    IAsyncDeserializerPreparer<T>,
    IRecordHeaderAsyncDeserializerPreparer<T>,
    IAsyncDeserializerPreparationRequirement,
    IAsyncDisposable
{
    private const int MaxCachedGuidSchemas = 1024;
    private static readonly TimeSpan s_schemaRegistryTimeout = TimeSpan.FromSeconds(30);
    private static readonly string s_fallbackRecordName = typeof(T).FullName ?? typeof(T).Name;

    private delegate T JsonPayloadDeserializer(ReadOnlySpan<byte> payload);

    private readonly ISchemaRegistryClient _schemaRegistry;
    private readonly JsonPayloadDeserializer _deserializePayload;
    private readonly JsonSerializerOptions? _jsonOptions;
    private readonly JsonTypeInfo<T>? _jsonTypeInfo;
    private readonly bool _ownsClient;
    private readonly ISchemaRegistryRuleExecutor? _ruleExecutor;
    private readonly IJsonSchemaValidatorFactory? _validatorFactory;
    private readonly IJsonSchemaValidatorFactory? _validationRulesFactory;
    private readonly ValidationRulesExecution _validationRulesExecution;
    private readonly bool _validationRulesFailFast;
    private readonly DeserializerSubjectNameCache? _subjectNames;
    private readonly SchemaRegistryMigrationRunner? _migrationRunner;
    private readonly ConcurrentDictionary<GuidTopicKey, Lazy<Task<GuidResolvedSchema>>> _guidSchemaCache = new();
    private readonly ConcurrentQueue<KeyValuePair<GuidTopicKey, Lazy<Task<GuidResolvedSchema>>>>
        _guidSchemaEvictionQueue = new();
    private int _cachedGuidSchemaCount;
    private readonly SchemaIdDeserializerStrategy _schemaIdStrategy = SchemaIdDeserializerStrategy.Dual;

    /// <summary>
    /// Creates a new JSON Schema Registry deserializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="jsonOptions">JSON serializer options.</param>
    /// <param name="ownsClient">Whether this deserializer owns the client and should dispose it.</param>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON deserialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON deserialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonSerializerOptions? jsonOptions = null,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _jsonOptions = CreateJsonOptions(jsonOptions);
        _deserializePayload = DeserializeWithOptions;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
    }

    /// <summary>
    /// Creates a new JSON Schema Registry deserializer with subject-name configuration for read rules.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON deserialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON deserialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonSerializerOptions? jsonOptions,
        SchemaRegistryDeserializerConfig config,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
        : this(schemaRegistry, jsonOptions, ownsClient, ruleExecutor)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateSchemaIdStrategy(config.SchemaIdStrategy);
        _schemaIdStrategy = config.SchemaIdStrategy;
        _subjectNames = DeserializerSubjectNameCache.Create(schemaRegistry, config);
        if (config.UseLatestVersion)
        {
            (_migrationRunner, _ruleExecutor) = SchemaRegistryMigrationRunner.Create(
                schemaRegistry,
                ruleExecutor,
                s_schemaRegistryTimeout);
        }
    }

    /// <summary>
    /// Creates a new JSON Schema Registry deserializer with optional payload validation.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON deserialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON deserialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonSerializerOptions? jsonOptions,
        JsonSchemaValidationOptions validationOptions,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
        : this(schemaRegistry, jsonOptions, ownsClient, ruleExecutor)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        (_validatorFactory, _validationRulesFactory) = GetDeserializerValidationFactories(
            validationOptions,
            _ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new JSON Schema Registry deserializer with validation and subject-name configuration.
    /// </summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON deserialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON deserialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [OverloadResolutionPriority(1)]
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonSerializerOptions? jsonOptions,
        JsonSchemaValidationOptions validationOptions,
        SchemaRegistryDeserializerConfig config,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
        : this(schemaRegistry, jsonOptions, config, ownsClient, ruleExecutor)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        (_validatorFactory, _validationRulesFactory) = GetDeserializerValidationFactories(
            validationOptions,
            _ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry deserializer.
    /// </summary>
    /// <param name="schemaRegistry">The Schema Registry client.</param>
    /// <param name="jsonTypeInfo">Source-generated metadata for type T.</param>
    /// <param name="ownsClient">Whether this deserializer owns the client and should dispose it.</param>
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonTypeInfo<T> jsonTypeInfo,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
    {
        _schemaRegistry = schemaRegistry ?? throw new ArgumentNullException(nameof(schemaRegistry));
        _jsonTypeInfo = jsonTypeInfo ?? throw new ArgumentNullException(nameof(jsonTypeInfo));
        _deserializePayload = DeserializeWithTypeInfo;
        _ownsClient = ownsClient;
        _ruleExecutor = ruleExecutor;
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry deserializer with subject-name configuration.
    /// </summary>
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonTypeInfo<T> jsonTypeInfo,
        SchemaRegistryDeserializerConfig config,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
        : this(schemaRegistry, jsonTypeInfo, ownsClient, ruleExecutor)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateSchemaIdStrategy(config.SchemaIdStrategy);
        _schemaIdStrategy = config.SchemaIdStrategy;
        _subjectNames = DeserializerSubjectNameCache.Create(schemaRegistry, config);
        if (config.UseLatestVersion)
        {
            (_migrationRunner, _ruleExecutor) = SchemaRegistryMigrationRunner.Create(
                schemaRegistry,
                ruleExecutor,
                s_schemaRegistryTimeout);
        }
    }

    /// <summary>
    /// Creates a new NativeAOT-safe JSON Schema Registry deserializer with optional payload validation.
    /// </summary>
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonTypeInfo<T> jsonTypeInfo,
        JsonSchemaValidationOptions validationOptions,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
        : this(schemaRegistry, jsonTypeInfo, ownsClient, ruleExecutor)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        (_validatorFactory, _validationRulesFactory) = GetDeserializerValidationFactories(
            validationOptions,
            _ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    /// <summary>
    /// Creates a NativeAOT-safe JSON Schema Registry deserializer with validation and subject-name configuration.
    /// </summary>
    public JsonSchemaRegistryDeserializer(
        ISchemaRegistryClient schemaRegistry,
        JsonTypeInfo<T> jsonTypeInfo,
        JsonSchemaValidationOptions validationOptions,
        SchemaRegistryDeserializerConfig config,
        bool ownsClient = false,
        ISchemaRegistryRuleExecutor? ruleExecutor = null)
        : this(schemaRegistry, jsonTypeInfo, config, ownsClient, ruleExecutor)
    {
        ArgumentNullException.ThrowIfNull(validationOptions);
        (_validatorFactory, _validationRulesFactory) = GetDeserializerValidationFactories(
            validationOptions,
            _ruleExecutor);
        _validationRulesExecution = validationOptions.ValidationRulesExecution;
        _validationRulesFailFast = validationOptions.ValidationRulesFailFast;
    }

    bool IAsyncDeserializerPreparationRequirement.RequiresPreparation =>
        _schemaIdStrategy != SchemaIdDeserializerStrategy.Prefix
        || _ruleExecutor is not null && _subjectNames is { RequiresPreparation: true };

    ValueTask IAsyncDeserializerPreparer<T>.PrepareAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        return PrepareCoreAsync(data, context, FindCallerIdentityHeader(context), cancellationToken);
    }

    ValueTask IRecordHeaderAsyncDeserializerPreparer<T>.PrepareAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        RecordHeaderRoutingLookup headers,
        CancellationToken cancellationToken)
    {
        return PrepareCoreAsync(data, context, FindRoutedIdentityHeader(context, in headers), cancellationToken);
    }

    private ValueTask PrepareCoreAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        Header? identityHeader,
        CancellationToken cancellationToken)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            return default;
        }

        if (_schemaIdStrategy == SchemaIdDeserializerStrategy.Prefix)
        {
            return _ruleExecutor is not null
                && _subjectNames is { RequiresPreparation: true } prefixSubjectNames
                && DeserializerSubjectNameCache.TryReadSchemaId(data, out int prefixSchemaId)
                    ? prefixSubjectNames.PrepareAsync(
                        _schemaRegistry,
                        prefixSchemaId,
                        context.Topic,
                        context.Component == SerializationComponent.Key,
                        s_fallbackRecordName,
                        cancellationToken)
                    : default;
        }

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out _);
        if (identity.SchemaGuid is { } schemaGuid)
        {
            return new ValueTask(GetGuidSchemaAsync(
                new GuidTopicKey(
                    schemaGuid,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    _subjectNames?.Generation ?? 0),
                cancellationToken));
        }

        return _ruleExecutor is not null
            && _subjectNames is { RequiresPreparation: true } subjectNames
            ? subjectNames.PrepareAsync(
                _schemaRegistry,
                identity.SchemaId!.Value,
                context.Topic,
                context.Component == SerializationComponent.Key,
                s_fallbackRecordName,
                cancellationToken)
            : default;
    }

    bool IAsyncDeserializerPreparer<T>.TryDeserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        out T value)
    {
        return TryDeserializeCore(data, context, FindCallerIdentityHeader(context), out value);
    }

    bool IRecordHeaderAsyncDeserializerPreparer<T>.TryDeserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers,
        out T value)
    {
        return TryDeserializeCore(data, context, FindRoutedIdentityHeader(context, in headers), out value);
    }

    private bool TryDeserializeCore(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        Header? identityHeader,
        out T value)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            value = default!;
            return true;
        }

        string? preparedSubject = null;
        if (_schemaIdStrategy == SchemaIdDeserializerStrategy.Prefix)
        {
            if (_ruleExecutor is not null
                && _subjectNames is { RequiresPreparation: true } prefixSubjectNames
                && DeserializerSubjectNameCache.TryReadSchemaId(data, out int prefixSchemaId))
            {
                if (!prefixSubjectNames.TryGetPreparedSubject(
                        prefixSchemaId,
                        context.Topic,
                        context.Component == SerializationComponent.Key,
                        out DeserializerSubjectNameCache.PreparedSubject prepared))
                {
                    value = default!;
                    return false;
                }

                preparedSubject = prepared.Subject;
            }

            value = DeserializeCore(data, context, identityHeader, preparedSubject);
            return true;
        }

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out int payloadOffset);
        if (identity.SchemaGuid is { } schemaGuid)
        {
            var key = new GuidTopicKey(
                schemaGuid,
                context.Topic,
                context.Component == SerializationComponent.Key,
                _subjectNames?.Generation ?? 0);
            if (!HasResolvedGuidSchema(key))
            {
                value = default!;
                return false;
            }
        }
        else if (_ruleExecutor is not null
                 && _subjectNames is { RequiresPreparation: true } subjectNames)
        {
            if (!subjectNames.TryGetPreparedSubject(
                    identity.SchemaId!.Value,
                    context.Topic,
                    context.Component == SerializationComponent.Key,
                    out DeserializerSubjectNameCache.PreparedSubject prepared))
            {
                value = default!;
                return false;
            }

            preparedSubject = prepared.Subject;
        }

        value = DeserializeCore(data, context, identity, payloadOffset, preparedSubject);
        return true;
    }

    public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
    {
        return DeserializeCore(data, context, FindCallerIdentityHeader(context), preparedSubject: null);
    }

    T ICallerOwnedHeaderDeserializer<T>.DeserializeCallerOwned(
        ReadOnlyMemory<byte> data,
        SerializationContext context)
    {
        return Deserialize(data, context);
    }

    T IRecordHeaderDeserializer<T>.Deserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers)
    {
        Header? identityHeader = headers.TryGetLast(GetIdentityHeaderName(context.Component), out Header header)
            ? header
            : null;
        return DeserializeCore(data, context, identityHeader, preparedSubject: null);
    }

    void IRecordHeaderRoutingProvider.CollectHeaderNames(List<string> names)
    {
        if (_schemaIdStrategy == SchemaIdDeserializerStrategy.Prefix)
        {
            return;
        }

        AddHeaderName(names, SchemaIdentityHeaderNames.Key);
        AddHeaderName(names, SchemaIdentityHeaderNames.Value);
    }

    private T DeserializeCore(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        Header? identityHeader,
        string? preparedSubject)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value })
        {
            return default!;
        }

        SchemaIdentity identity = ReadIdentity(data, identityHeader, out int payloadOffset);
        return DeserializeCore(data, context, identity, payloadOffset, preparedSubject);
    }

    private T DeserializeCore(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        SchemaIdentity identity,
        int payloadOffset,
        string? preparedSubject)
    {
        int schemaId = identity.SchemaId ?? -1;
        GuidResolvedSchema? guidSchema = identity.SchemaGuid is { } schemaGuid
            ? GetGuidSchemaCached(schemaGuid, context)
            : null;

        // Extract JSON payload and deserialize
        ReadOnlyMemory<byte> payload = data[payloadOffset..];
        Schema schema;
        if (_ruleExecutor is not null)
        {
            string subject;
            if (guidSchema is not null)
            {
                schemaId = guidSchema.SchemaId;
                subject = guidSchema.Subject!;
                schema = guidSchema.Schema;
            }
            else if (preparedSubject is not null)
            {
                subject = preparedSubject;
                schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
            }
            else if (_subjectNames is null)
            {
                subject = SubjectNameResolver.GetTopicSubjectName(
                    context.Topic,
                    context.Component == SerializationComponent.Key);
                schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
            }
            else
            {
                schema = _schemaRegistry.GetSchemaSync(schemaId, s_schemaRegistryTimeout);
                subject = GetSubjectName(schemaId, schema, context);
                schema = _schemaRegistry.GetSchemaSync(schemaId, subject, s_schemaRegistryTimeout);
            }

            if (_migrationRunner is null)
            {
                var ruleContext = SchemaRegistryRuleContext.Rent(
                    context.Topic,
                    context.Component,
                    schemaId,
                    subject,
                    schema,
                    SchemaRegistryPayloadFormat.Json);
                try
                {
                    IJsonSchemaValidator? validationRules = _validationRulesFactory?.GetOrCreate(schema);
                    if (_ruleExecutor is SchemaRegistryRuleExecutor builtInRuleExecutor && validationRules is not null)
                    {
                        payload = builtInRuleExecutor.TransformDeserializedPayload(
                            payload,
                            ruleContext,
                            validationRules,
                            schemaId,
                            _validationRulesExecution,
                            _validationRulesFailFast);
                    }
                    else
                    {
                        if (_validationRulesExecution == ValidationRulesExecution.BeforeDomainRules)
                        {
                            validationRules!.ValidateRules(payload, schemaId, _validationRulesFailFast);
                        }

                        payload = _ruleExecutor!.TransformDeserializedPayload(payload, ruleContext);
                        if (_validationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                        {
                            validationRules!.ValidateRules(payload, schemaId, _validationRulesFailFast);
                        }
                    }
                }
                finally
                {
                    ruleContext.Return();
                }
            }
            else
            {
                SchemaRegistryMigrationRunner.MigrationResult migration = _validationRulesExecution == ValidationRulesExecution.BeforeDomainRules
                    ? _migrationRunner.TransformWithBeforeDomainValidation(
                        payload,
                        schemaId,
                        subject,
                        schema,
                        context,
                        SchemaRegistryPayloadFormat.Json,
                        new JsonInlineValidationRuleExecutor(_validationRulesFactory!),
                        _validationRulesFailFast)
                    : _migrationRunner.Transform(
                        payload,
                        schemaId,
                        subject,
                        schema,
                        context,
                        SchemaRegistryPayloadFormat.Json);
                payload = migration.Payload;
                schema = migration.PayloadSchema;
                schemaId = migration.PayloadSchemaId;
                if (_validationRulesExecution == ValidationRulesExecution.AfterDomainRules)
                {
                    _validationRulesFactory!
                        .GetOrCreate(schema)
                        .ValidateRules(payload, schemaId, _validationRulesFailFast);
                }
            }
        }
        else
        {
            // Verify the schema exists. Cache hits avoid Task allocation and sync-over-async.
            schema = guidSchema?.Schema ?? _schemaRegistry.GetSchemaSync(schemaId, s_schemaRegistryTimeout);
            if (guidSchema is not null)
            {
                schemaId = guidSchema.SchemaId;
            }
        }

        if (_validatorFactory is not null)
        {
            _validatorFactory.GetOrCreate(schema).Validate(payload, schemaId);
        }

        return _deserializePayload(payload.Span);
    }

    private static (IJsonSchemaValidatorFactory? ValidatorFactory, IJsonSchemaValidatorFactory? ValidationRulesFactory)
        GetDeserializerValidationFactories(
            JsonSchemaValidationOptions validationOptions,
            ISchemaRegistryRuleExecutor? ruleExecutor)
    {
        IJsonSchemaValidatorFactory? validatorFactory = validationOptions.GetDeserializerFactory();
        IJsonSchemaValidatorFactory? validationRulesFactory = validationOptions.GetValidationRulesFactory(ruleExecutor);
        if (ruleExecutor is not null || validationRulesFactory is null)
        {
            return (validatorFactory, validationRulesFactory);
        }

        return (
            new JsonSchemaValidationPipelineFactory(
                validatorFactory,
                validationRulesFactory,
                validationOptions.ValidationRulesExecution,
                validationOptions.ValidationRulesFailFast),
            null);
    }

    private GuidResolvedSchema GetGuidSchemaCached(Guid schemaGuid, SerializationContext context)
    {
        var key = new GuidTopicKey(
            schemaGuid,
            context.Topic,
            context.Component == SerializationComponent.Key,
            _subjectNames?.Generation ?? 0);
        if (!_guidSchemaCache.TryGetValue(key, out Lazy<Task<GuidResolvedSchema>>? lazy))
        {
            lazy = _guidSchemaCache.GetOrAdd(
                key,
                static (cacheKey, deserializer) => deserializer.CreateGuidSchemaLazy(cacheKey),
                this);
        }

        Task<GuidResolvedSchema> task = lazy.Value;
        return task.IsCompletedSuccessfully
            ? task.Result
            : task.WaitAsync(s_schemaRegistryTimeout).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    private bool HasResolvedGuidSchema(GuidTopicKey key)
    {
        return _guidSchemaCache.TryGetValue(key, out Lazy<Task<GuidResolvedSchema>>? lazy)
        && lazy.IsValueCreated
        && lazy.Value.IsCompletedSuccessfully;
    }

    private Task<GuidResolvedSchema> GetGuidSchemaAsync(
        GuidTopicKey key,
        CancellationToken cancellationToken)
    {
        Lazy<Task<GuidResolvedSchema>> lazy = _guidSchemaCache.GetOrAdd(
            key,
            static (cacheKey, deserializer) => deserializer.CreateGuidSchemaLazy(cacheKey),
            this);
        return lazy.Value.WaitAsync(cancellationToken);
    }

    private Lazy<Task<GuidResolvedSchema>> CreateGuidSchemaLazy(GuidTopicKey key)
    {
        return new(() => TaskFaultObserver.Observe(FetchGuidSchemaAsync(key)));
    }

    private async Task<GuidResolvedSchema> FetchGuidSchemaAsync(GuidTopicKey key)
    {
        try
        {
            GuidResolvedSchema resolved = await SchemaRegistryOperationTimeout.ExecuteAsync(
                    cancellationToken => FetchGuidSchemaCoreAsync(key, cancellationToken),
                    s_schemaRegistryTimeout,
                    $"Schema GUID {key.SchemaGuid:D} resolution timed out.")
                .ConfigureAwait(false);
            BoundedSchemaIdentityCache.RecordSuccessfulResolution(
                _guidSchemaCache,
                _guidSchemaEvictionQueue,
                key,
                ref _cachedGuidSchemaCount,
                MaxCachedGuidSchemas);
            return resolved;
        }
        catch
        {
            _guidSchemaCache.TryRemove(key, out _);
            throw;
        }
    }

    private async Task<GuidResolvedSchema> FetchGuidSchemaCoreAsync(
        GuidTopicKey key,
        CancellationToken cancellationToken)
    {
        Schema unscopedSchema = await _schemaRegistry.GetSchemaByGuidAsync(
                key.SchemaGuid.ToString("D"),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (unscopedSchema.SchemaType != SchemaType.Json)
        {
            throw new InvalidOperationException(
                $"Schema with GUID {key.SchemaGuid:D} is not a JSON schema. Type: {unscopedSchema.SchemaType}");
        }

        if (_ruleExecutor is null && _migrationRunner is null)
        {
            return new GuidResolvedSchema(-1, null, unscopedSchema);
        }

        string subject = _subjectNames is null
            ? SubjectNameResolver.GetTopicSubjectName(key.Topic, key.IsKey)
            : await _subjectNames.ResolveSubjectNameAsync(
                    unscopedSchema,
                    key.Topic,
                    key.IsKey,
                    s_fallbackRecordName,
                    cancellationToken)
                .ConfigureAwait(false);
        RegisteredSchema registered = await _schemaRegistry.LookupSchemaAsync(
                subject,
                unscopedSchema,
                ignoreDeletedSchemas: true,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!Guid.TryParse(registered.Guid, out Guid registeredGuid) || registeredGuid != key.SchemaGuid)
        {
            throw new InvalidDataException(
                $"Schema Registry returned a conflicting GUID for subject '{subject}'.");
        }

        var resolved = new GuidResolvedSchema(registered.Id, subject, registered.Schema);
        return resolved;
    }

    private static void ValidateSchemaIdStrategy(SchemaIdDeserializerStrategy strategy)
    {
        if (strategy is not (
            SchemaIdDeserializerStrategy.Dual
            or SchemaIdDeserializerStrategy.Prefix
            or SchemaIdDeserializerStrategy.Header))
        {
            throw new ArgumentOutOfRangeException(nameof(strategy), strategy, "Unknown schema identity strategy.");
        }
    }

    private static void AddHeaderName(List<string> names, string name)
    {
        if (!names.Contains(name))
        {
            names.Add(name);
        }
    }

    private static string GetIdentityHeaderName(SerializationComponent component)
    {
        return component switch
        {
            SerializationComponent.Key => SchemaIdentityHeaderNames.Key,
            SerializationComponent.Value => SchemaIdentityHeaderNames.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(component), component, "Unknown serialization component.")
        };
    }

    private SchemaIdentity ReadIdentity(
        ReadOnlyMemory<byte> data,
        Header? identityHeader,
        out int payloadOffset)
    {
        SchemaIdentity identity = SchemaIdentityFraming.Read(
            data.Span,
            identityHeader,
            _schemaIdStrategy,
            out payloadOffset,
            out ReadOnlyMemory<byte> trailingHeaderData);
        if (!trailingHeaderData.IsEmpty)
        {
            throw new InvalidDataException("JSON schema identity headers cannot contain trailing data.");
        }

        return identity;
    }

    private Header? FindCallerIdentityHeader(SerializationContext context)
    {
        if (context is { IsNull: true, Component: SerializationComponent.Value }
            || _schemaIdStrategy == SchemaIdDeserializerStrategy.Prefix
            || context.Headers is not { } headers)
        {
            return null;
        }

        return headers.TryGetLastSchemaIdentity(context.Component, out Header header)
            ? header
            : null;
    }

    private Header? FindRoutedIdentityHeader(
        SerializationContext context,
        in RecordHeaderRoutingLookup headers)
    {
        return context is not { IsNull: true, Component: SerializationComponent.Value }
        && _schemaIdStrategy != SchemaIdDeserializerStrategy.Prefix
        && headers.TryGetLast(GetIdentityHeaderName(context.Component), out Header header)
            ? header
            : null;
    }

    private readonly record struct GuidTopicKey(
        Guid SchemaGuid,
        string Topic,
        bool IsKey,
        int SubjectGeneration);

    private sealed record GuidResolvedSchema(int SchemaId, string? Subject, Schema Schema);

    private string GetSubjectName(int schemaId, Schema schema, SerializationContext context)
    {
        bool isKey = context.Component == SerializationComponent.Key;
        return _subjectNames?.GetSubjectName(
                schemaId,
                schema,
                context.Topic,
                isKey,
                s_fallbackRecordName)
            ?? SubjectNameResolver.GetTopicSubjectName(context.Topic, isKey);
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
        {
            _schemaRegistry.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private static JsonSerializerOptions CreateJsonOptions(JsonSerializerOptions? jsonOptions)
    {
        return jsonOptions ?? new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON deserialization uses reflection. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON deserialization may require runtime code generation. Use the JsonTypeInfo<T> constructor for NativeAOT.")]
    private T DeserializeWithOptions(ReadOnlySpan<byte> payload)
    {
        return JsonSerializer.Deserialize<T>(payload, _jsonOptions)!;
    }

    private T DeserializeWithTypeInfo(ReadOnlySpan<byte> payload)
    {
        return JsonSerializer.Deserialize(payload, _jsonTypeInfo!)!;
    }
}
