using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using AvroSchema = global::Avro.Schema;
using AvroSchemaNames = global::Avro.SchemaNames;
using AvroSchemaParseException = global::Avro.SchemaParseException;

namespace Dekaf.SchemaRegistry.Avro;

/// <summary>
/// Parses Avro schema JSON like Apache.Avro's <c>Schema.Parse</c>, but with a configurable maximum JSON nesting
/// depth instead of Newtonsoft.Json's default of 64.
/// </summary>
/// <remarks>
/// Mirrors Apache.Avro 1.12 <c>Schema.ParseInternal</c>: the same reader settings apart from
/// <see cref="JsonReader.MaxDepth"/>, the same rejection of trailing content, and the same exception wrapping.
/// The parsed token is handed to Apache.Avro's own <c>ParseJson</c>, so the resulting schema is identical.
/// </remarks>
internal static class AvroSchemaParser
{
    internal static AvroSchema Parse(string json, int maxDepth)
    {
        if (string.IsNullOrEmpty(json))
        {
            throw new ArgumentNullException(nameof(json), "json cannot be null.");
        }

        return ParseCore(json.Trim(), new AvroSchemaNames(), maxDepth, json);
    }

    internal static AvroSchema Parse(string json, AvroSchemaNames names, int maxDepth)
    {
        if (string.IsNullOrEmpty(json))
        {
            throw new ArgumentNullException(nameof(json), "json cannot be null.");
        }

        return ParseCore(json.Trim(), names, maxDepth, json);
    }

    private static AvroSchema ParseCore(string json, AvroSchemaNames names, int maxDepth, string original)
    {
        bool isArray = json.StartsWith('[') && json.EndsWith(']');
        if (!isArray && !json.StartsWith('{'))
        {
            // Primitive names, quoted primitives and named references never nest, and any other
            // text fails exactly as Apache.Avro reports it.
            return AvroSchema.Parse(original, names);
        }

        try
        {
            JContainer container;
            using (var reader = new JsonTextReader(new StringReader(json)) { MaxDepth = maxDepth })
            {
                container = isArray ? JArray.Load(reader) : JObject.Load(reader);
                while (reader.Read())
                {
                    // Any content other than a comment throws in the reader.
                }
            }

            return ParseJson(null, container, names, null);
        }
        catch (JsonSerializationException exception)
        {
            throw new AvroSchemaParseException(
                "Could not parse. " + exception.Message + Environment.NewLine + json);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ParseJson")]
    private static extern AvroSchema ParseJson(AvroSchema? target, JToken jtok, AvroSchemaNames names, string? encspace);
}
