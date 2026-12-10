namespace Dekaf.SchemaRegistry;

/// <summary>Bounds the JSON nesting depth accepted when parsing schema documents.</summary>
internal static class SchemaDocumentDepth
{
    /// <summary>
    /// Default maximum JSON nesting depth of a schema document. Each nested Avro record adds about three
    /// JSON levels, so the JSON parsers' default of 64 rejects schemas only about 20 records deep.
    /// </summary>
    internal const int DefaultMax = 256;
}
