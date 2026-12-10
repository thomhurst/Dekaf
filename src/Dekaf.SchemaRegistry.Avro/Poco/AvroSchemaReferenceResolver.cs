using System.Globalization;
using AvroSchema = Avro.Schema;
using AvroSchemaNames = Avro.SchemaNames;
using RegistrySchema = Dekaf.SchemaRegistry.Schema;

namespace Dekaf.SchemaRegistry.Avro.Poco;

internal static class AvroSchemaReferenceResolver
{
    internal const int MaxReferenceDepth = 128;

    internal static async Task<AvroSchema> ParseAsync(
        ISchemaRegistryClient schemaRegistry,
        RegistrySchema schema,
        int maxSchemaDepth,
        CancellationToken cancellationToken)
    {
        if (schema.References is not { Count: > 0 })
        {
            return AvroSchemaParser.Parse(schema.SchemaString, maxSchemaDepth);
        }

        AvroSchemaNames names = await ResolveAsync(schemaRegistry, schema, maxSchemaDepth, cancellationToken)
            .ConfigureAwait(false);
        return AvroSchemaParser.Parse(schema.SchemaString, names, maxSchemaDepth);
    }

    internal static Task<AvroSchemaNames> ResolveAsync(
        ISchemaRegistryClient schemaRegistry,
        RegistrySchema schema,
        int maxSchemaDepth,
        CancellationToken cancellationToken)
    {
        return ResolveAsync(
            schemaRegistry,
            schema,
            new AvroSchemaNames(),
            static (json, names, maxDepth) => _ = AvroSchemaParser.Parse(json, names, maxDepth),
            maxSchemaDepth,
            cancellationToken);
    }

    /// <summary>Resolves references into the System.Text.Json schema model used by generated POCO preparation.</summary>
    internal static Task<AvroWriterSchemaNames> ResolveWriterSchemaNamesAsync(
        ISchemaRegistryClient schemaRegistry,
        RegistrySchema schema,
        int maxSchemaDepth,
        CancellationToken cancellationToken)
    {
        return ResolveAsync(
            schemaRegistry,
            schema,
            new AvroWriterSchemaNames(),
            static (json, names, maxDepth) => _ = AvroWriterSchema.Parse(json, names, maxDepth),
            maxSchemaDepth,
            cancellationToken);
    }

    private static async Task<TNames> ResolveAsync<TNames>(
        ISchemaRegistryClient schemaRegistry,
        RegistrySchema schema,
        TNames names,
        Action<string, TNames, int> parse,
        int maxSchemaDepth,
        CancellationToken cancellationToken)
    {
        await ResolveAsync(
                schemaRegistry,
                schema,
                names,
                parse,
                maxSchemaDepth,
                new HashSet<ReferenceKey>(),
                new HashSet<ReferenceKey>(),
                depth: 0,
                cancellationToken)
            .ConfigureAwait(false);
        return names;
    }

    private static async Task ResolveAsync<TNames>(
        ISchemaRegistryClient schemaRegistry,
        RegistrySchema schema,
        TNames names,
        Action<string, TNames, int> parse,
        int maxSchemaDepth,
        HashSet<ReferenceKey> resolved,
        HashSet<ReferenceKey> visiting,
        int depth,
        CancellationToken cancellationToken)
    {
        if (schema.References is not { Count: > 0 } references)
        {
            return;
        }

        if (depth >= MaxReferenceDepth)
        {
            throw new InvalidOperationException($"Avro schema reference depth exceeds {MaxReferenceDepth}.");
        }

        for (int index = 0; index < references.Count; index++)
        {
            SchemaReference reference = references[index];
            var key = new ReferenceKey(reference.Subject, reference.Version);
            if (resolved.Contains(key))
            {
                continue;
            }

            if (!visiting.Add(key))
            {
                throw new InvalidOperationException("Cyclic Avro schema references are not supported.");
            }

            RegisteredSchema registered = await schemaRegistry.GetSchemaBySubjectAsync(
                    reference.Subject,
                    reference.Version.ToString(CultureInfo.InvariantCulture),
                    cancellationToken)
                .ConfigureAwait(false);
            if (registered.Schema.SchemaType != SchemaType.Avro)
            {
                throw new InvalidOperationException($"Schema {registered.Id} is {registered.Schema.SchemaType}, not Avro.");
            }

            await ResolveAsync(
                    schemaRegistry,
                    registered.Schema,
                    names,
                    parse,
                    maxSchemaDepth,
                    resolved,
                    visiting,
                    depth + 1,
                    cancellationToken)
                .ConfigureAwait(false);
            parse(registered.Schema.SchemaString, names, maxSchemaDepth);
            visiting.Remove(key);
            resolved.Add(key);
        }
    }

    private readonly record struct ReferenceKey(string Subject, int Version);
}
