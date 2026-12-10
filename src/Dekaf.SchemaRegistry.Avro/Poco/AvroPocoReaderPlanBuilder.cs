using System.Globalization;

namespace Dekaf.SchemaRegistry.Avro.Poco;

internal static class AvroPocoReaderPlanBuilder
{
    internal static AvroPocoReaderPlan Build<T, TCodec>(
        string writerSchemaJson,
        AvroWriterSchemaNames? names = null,
        int maxSchemaDepth = SchemaDocumentDepth.DefaultMax)
        where TCodec : struct, IAvroPocoCodec<T>
    {
        return Build<T, TCodec>(AvroWriterSchema.Parse(writerSchemaJson, names, maxSchemaDepth));
    }

    internal static AvroPocoReaderPlan Build<T, TCodec>(AvroWriterSchema writerSchema)
        where TCodec : struct, IAvroPocoCodec<T>
    {
        if (writerSchema.Tag != AvroWriterSchemaTag.Record)
        {
            throw new InvalidOperationException("POCO Avro writer schema must be a record.");
        }

        if (!string.Equals(writerSchema.Fullname, TCodec.FullName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Writer record '{writerSchema.Fullname}' is incompatible with generated POCO record '{TCodec.FullName}'.");
        }

        return BuildRecord(writerSchema, TCodec.Fields.Span);
    }

    private static AvroPocoReaderPlan BuildRecord(
        AvroWriterSchema writerSchema,
        ReadOnlySpan<AvroPocoField> readerFields)
    {
        AvroWriterField[] writerFields = writerSchema.Fields;
        var operations = new AvroPocoReadOperation[writerFields.Length];
        bool[] matched = new bool[readerFields.Length];

        for (int writerIndex = 0; writerIndex < writerFields.Length; writerIndex++)
        {
            AvroWriterField writerField = writerFields[writerIndex];
            int readerIndex = FindReaderField(readerFields, writerField.Name);
            if (readerIndex < 0)
            {
                operations[writerIndex] = new AvroPocoReadOperation(-1, BuildSkipNode(writerField.Schema));
                continue;
            }

            AvroPocoField readerField = readerFields[readerIndex];
            if (matched[readerIndex])
            {
                throw new InvalidOperationException(
                    $"More than one writer field resolves to generated POCO field '{readerField.Name}'.");
            }

            AvroPocoReadNode writerNode = BuildNode(writerField.Schema, readerField.Type);
            operations[writerIndex] = new AvroPocoReadOperation(readerIndex, writerNode);
            matched[readerIndex] = true;
        }

        for (int readerIndex = 0; readerIndex < matched.Length; readerIndex++)
        {
            if (!matched[readerIndex] && readerFields[readerIndex].DefaultJson is null)
            {
                throw new InvalidOperationException(
                    $"Writer schema '{writerSchema.Fullname}' omits required POCO field " +
                    $"'{readerFields[readerIndex].Name}' and no Avro default is configured.");
            }
        }

        return new AvroPocoReaderPlan(operations);
    }

    private static int FindReaderField(ReadOnlySpan<AvroPocoField> fields, string writerName)
    {
        for (int index = 0; index < fields.Length; index++)
        {
            ref readonly AvroPocoField field = ref fields[index];
            if (string.Equals(field.Name, writerName, StringComparison.Ordinal))
            {
                return index;
            }

            ReadOnlySpan<string> aliases = field.Aliases.Span;
            for (int aliasIndex = 0; aliasIndex < aliases.Length; aliasIndex++)
            {
                if (string.Equals(aliases[aliasIndex], writerName, StringComparison.Ordinal))
                {
                    return index;
                }
            }
        }

        return -1;
    }

    private static AvroPocoReadNode BuildNode(AvroWriterSchema writer, AvroPocoType reader)
    {
        if (writer.Tag == AvroWriterSchemaTag.Logical)
        {
            return BuildLogicalNode(writer, reader);
        }

        if (writer.Tag == AvroWriterSchemaTag.Union)
        {
            bool readerIsUnion = reader.Kind == AvroPocoTypeKind.Union;
            ReadOnlySpan<AvroPocoType> readerBranches = readerIsUnion
                ? reader.Branches.Span
                : new ReadOnlySpan<AvroPocoType>([reader]);
            AvroWriterSchema[] writerBranches = writer.Branches;
            var branches = new AvroPocoReadNode[writerBranches.Length];
            bool requiresWriterUnionDispatch = !readerIsUnion;
            for (int index = 0; index < writerBranches.Length; index++)
            {
                AvroWriterSchema writerBranch = writerBranches[index];
                int readerBranchIndex = TryFindCompatibleReaderIndex(writerBranch, readerBranches);
                if (readerBranchIndex < 0)
                {
                    branches[index] = new AvroPocoReadNode(AvroPocoTypeKind.Null);
                    requiresWriterUnionDispatch = true;
                    continue;
                }

                branches[index] = BuildNode(writerBranch, readerBranches[readerBranchIndex]);
                branches[index].ReaderUnionBranchIndex = readerBranchIndex;
                requiresWriterUnionDispatch |= branches[index].RequiresWriterUnionDispatch;
            }

            return new AvroPocoReadNode(AvroPocoTypeKind.Union)
            {
                Branches = branches,
                RequiresWriterUnionDispatch = requiresWriterUnionDispatch
            };
        }

        if (reader.Kind == AvroPocoTypeKind.Union)
        {
            int readerBranchIndex = FindCompatibleReaderIndex(writer, reader.Branches.Span);
            AvroPocoReadNode node = BuildNode(writer, reader.Branches.Span[readerBranchIndex]);
            node.ReaderUnionBranchIndex = readerBranchIndex;
            return node;
        }

        return writer.Tag switch
        {
            AvroWriterSchemaTag.Record when reader.Kind == AvroPocoTypeKind.Record &&
                                            string.Equals(writer.Fullname, reader.FullName, StringComparison.Ordinal) =>
                BuildRecordNode(writer, reader),
            AvroWriterSchemaTag.Enumeration when reader.Kind == AvroPocoTypeKind.Enum &&
                                                 string.Equals(writer.Fullname, reader.FullName, StringComparison.Ordinal) =>
                new AvroPocoReadNode(AvroPocoTypeKind.Enum)
                {
                    EnumMap = BuildEnumMap(writer, reader.Symbols.Span),
                    EnumSymbolCount = writer.Symbols.Length
                },
            AvroWriterSchemaTag.Array when reader.Kind == AvroPocoTypeKind.Array =>
                BuildCollectionNode(AvroPocoTypeKind.Array, writer.Child!, reader.Item!),
            AvroWriterSchemaTag.Map when reader.Kind == AvroPocoTypeKind.Map =>
                BuildCollectionNode(AvroPocoTypeKind.Map, writer.Child!, reader.Item!),
            _ when IsPrimitiveCompatible(writer.Tag, reader.Kind) =>
                new AvroPocoReadNode(IsTemporalKind(reader.Kind) ? reader.Kind : ToKind(writer.Tag)),
            _ => throw Incompatible(writer, reader)
        };
    }

    private static AvroPocoReadNode BuildRecordNode(AvroWriterSchema writer, AvroPocoType reader)
    {
        AvroPocoReaderPlan plan = BuildRecord(writer, reader.Fields.Span);
        return new AvroPocoReadNode(AvroPocoTypeKind.Record)
        {
            RecordPlan = plan,
            Fields = BuildSkipNode(writer).Fields,
            RequiresWriterUnionDispatch = plan.RequiresWriterUnionDispatch
        };
    }

    private static AvroPocoReadNode BuildCollectionNode(
        AvroPocoTypeKind kind,
        AvroWriterSchema writerItem,
        AvroPocoType readerItem)
    {
        AvroPocoReadNode item = BuildNode(writerItem, readerItem);
        return new AvroPocoReadNode(kind)
        {
            Item = item,
            RequiresWriterUnionDispatch = item.RequiresWriterUnionDispatch
        };
    }

    private static AvroPocoReadNode BuildLogicalNode(AvroWriterSchema writer, AvroPocoType reader)
    {
        if (reader.Kind == AvroPocoTypeKind.Union)
        {
            int readerBranchIndex = FindCompatibleReaderIndex(writer, reader.Branches.Span);
            AvroPocoReadNode node = BuildLogicalNode(writer, reader.Branches.Span[readerBranchIndex]);
            node.ReaderUnionBranchIndex = readerBranchIndex;
            return node;
        }

        AvroPocoTypeKind? kind = GetLogicalKind(writer.LogicalTypeName!);

        if (kind is not { } logicalKind)
        {
            return BuildNode(writer.Child!, reader);
        }

        if (!LogicalKindsMatch(logicalKind, reader.Kind))
        {
            if (IsLogicalKind(reader.Kind))
            {
                throw Incompatible(writer, reader);
            }

            return BuildNode(writer.Child!, reader);
        }

        if (logicalKind == AvroPocoTypeKind.Decimal && !DecimalMatches(writer, reader))
        {
            throw Incompatible(writer, reader);
        }

        return new AvroPocoReadNode(logicalKind)
        {
            FixedSize = GetFixedSize(writer.Child!)
        };
    }

    private static int GetFixedSize(AvroWriterSchema schema)
    {
        return schema.Tag == AvroWriterSchemaTag.Fixed ? schema.Size : 0;
    }

    private static int FindCompatibleReaderIndex(
        AvroWriterSchema writer,
        ReadOnlySpan<AvroPocoType> readers)
    {
        int index = TryFindCompatibleReaderIndex(writer, readers);
        if (index >= 0)
        {
            return index;
        }

        throw new InvalidOperationException(
            $"Writer Avro type '{writer.Tag}' has no compatible generated POCO union branch.");
    }

    private static int TryFindCompatibleReaderIndex(
        AvroWriterSchema writer,
        ReadOnlySpan<AvroPocoType> readers)
    {
        for (int index = 0; index < readers.Length; index++)
        {
            if (IsExactMatch(writer, readers[index]))
            {
                return index;
            }
        }

        for (int index = 0; index < readers.Length; index++)
        {
            if (IsCompatible(writer, readers[index]))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsExactMatch(AvroWriterSchema writer, AvroPocoType reader)
    {
        if (writer.Tag == AvroWriterSchemaTag.Logical)
        {
            AvroPocoTypeKind? logicalKind = GetLogicalKind(writer.LogicalTypeName!);
            return logicalKind is null
                ? IsExactMatch(writer.Child!, reader)
                : reader.Kind == logicalKind && IsCompatible(writer, reader);
        }

        AvroPocoTypeKind? kind = writer.Tag switch
        {
            AvroWriterSchemaTag.Null => AvroPocoTypeKind.Null,
            AvroWriterSchemaTag.Boolean => AvroPocoTypeKind.Boolean,
            AvroWriterSchemaTag.Int => AvroPocoTypeKind.Int,
            AvroWriterSchemaTag.Long => AvroPocoTypeKind.Long,
            AvroWriterSchemaTag.Float => AvroPocoTypeKind.Float,
            AvroWriterSchemaTag.Double => AvroPocoTypeKind.Double,
            AvroWriterSchemaTag.Bytes => AvroPocoTypeKind.Bytes,
            AvroWriterSchemaTag.String => AvroPocoTypeKind.String,
            AvroWriterSchemaTag.Record => AvroPocoTypeKind.Record,
            AvroWriterSchemaTag.Enumeration => AvroPocoTypeKind.Enum,
            AvroWriterSchemaTag.Array => AvroPocoTypeKind.Array,
            AvroWriterSchemaTag.Map => AvroPocoTypeKind.Map,
            _ => (AvroPocoTypeKind?)null
        };
        return reader.Kind == kind && IsCompatible(writer, reader);
    }

    private static bool IsCompatible(AvroWriterSchema writer, AvroPocoType reader)
    {
        if (reader.Kind == AvroPocoTypeKind.Union)
        {
            ReadOnlySpan<AvroPocoType> branches = reader.Branches.Span;
            for (int index = 0; index < branches.Length; index++)
            {
                if (IsCompatible(writer, branches[index]))
                {
                    return true;
                }
            }

            return false;
        }

        if (writer.Tag == AvroWriterSchemaTag.Logical)
        {
            AvroPocoTypeKind? logicalKind = GetLogicalKind(writer.LogicalTypeName!);
            if (logicalKind is null)
            {
                return IsCompatible(writer.Child!, reader);
            }

            if (!LogicalKindsMatch(logicalKind.Value, reader.Kind))
            {
                return !IsLogicalKind(reader.Kind) && IsCompatible(writer.Child!, reader);
            }

            return logicalKind != AvroPocoTypeKind.Decimal || DecimalMatches(writer, reader);
        }

        return writer.Tag switch
        {
            AvroWriterSchemaTag.Record => reader.Kind == AvroPocoTypeKind.Record &&
                string.Equals(writer.Fullname, reader.FullName, StringComparison.Ordinal),
            AvroWriterSchemaTag.Enumeration => reader.Kind == AvroPocoTypeKind.Enum &&
                string.Equals(writer.Fullname, reader.FullName, StringComparison.Ordinal),
            AvroWriterSchemaTag.Array => reader.Kind == AvroPocoTypeKind.Array &&
                IsCompatible(writer.Child!, reader.Item!),
            AvroWriterSchemaTag.Map => reader.Kind == AvroPocoTypeKind.Map &&
                IsCompatible(writer.Child!, reader.Item!),
            _ => IsPrimitiveCompatible(writer.Tag, reader.Kind)
        };
    }

    private static bool IsPrimitiveCompatible(AvroWriterSchemaTag writer, AvroPocoTypeKind reader)
    {
        return writer switch
        {
            AvroWriterSchemaTag.Null => reader == AvroPocoTypeKind.Null,
            AvroWriterSchemaTag.Boolean => reader == AvroPocoTypeKind.Boolean,
            AvroWriterSchemaTag.Int => reader is AvroPocoTypeKind.Int or AvroPocoTypeKind.Long or
                AvroPocoTypeKind.Float or AvroPocoTypeKind.Double or AvroPocoTypeKind.Date or
                AvroPocoTypeKind.TimeMilliseconds,
            AvroWriterSchemaTag.Long => reader is AvroPocoTypeKind.Long or AvroPocoTypeKind.Float or
                AvroPocoTypeKind.Double or AvroPocoTypeKind.TimeMicroseconds or
                AvroPocoTypeKind.TimestampMilliseconds or AvroPocoTypeKind.TimestampMicroseconds or
                AvroPocoTypeKind.LocalTimestampMilliseconds or AvroPocoTypeKind.LocalTimestampMicroseconds,
            AvroWriterSchemaTag.Float => reader is AvroPocoTypeKind.Float or AvroPocoTypeKind.Double,
            AvroWriterSchemaTag.Double => reader == AvroPocoTypeKind.Double,
            AvroWriterSchemaTag.Bytes => reader is AvroPocoTypeKind.Bytes or AvroPocoTypeKind.String,
            AvroWriterSchemaTag.String => reader is AvroPocoTypeKind.String or AvroPocoTypeKind.Bytes or
                AvroPocoTypeKind.Uuid,
            _ => false
        };
    }

    private static AvroPocoReadNode BuildSkipNode(AvroWriterSchema writer)
    {
        return BuildSkipNode(
            writer,
            new Dictionary<AvroWriterSchema, AvroPocoReadNode>(ReferenceEqualityComparer.Instance));
    }

    private static AvroPocoReadNode BuildSkipNode(
        AvroWriterSchema writer,
        Dictionary<AvroWriterSchema, AvroPocoReadNode> records)
    {
        if (writer.Tag == AvroWriterSchemaTag.Logical)
        {
            AvroPocoTypeKind? kind = GetLogicalKind(writer.LogicalTypeName!);
            if (kind is not { } logicalKind)
            {
                return BuildSkipNode(writer.Child!, records);
            }

            return new AvroPocoReadNode(logicalKind)
            {
                FixedSize = GetFixedSize(writer.Child!)
            };
        }

        return writer.Tag switch
        {
            AvroWriterSchemaTag.Record => BuildSkipRecord(writer, records),
            AvroWriterSchemaTag.Array => BuildSkipCollection(writer, records),
            AvroWriterSchemaTag.Map => new AvroPocoReadNode(AvroPocoTypeKind.Map)
            {
                Item = BuildSkipNode(writer.Child!, records)
            },
            AvroWriterSchemaTag.Union => new AvroPocoReadNode(AvroPocoTypeKind.Union)
            {
                Branches = BuildSkipBranches(writer, records)
            },
            AvroWriterSchemaTag.Enumeration => new AvroPocoReadNode(AvroPocoTypeKind.Enum)
            {
                EnumSymbolCount = writer.Symbols.Length
            },
            AvroWriterSchemaTag.Fixed => new AvroPocoReadNode(AvroPocoTypeKind.Bytes)
            {
                FixedSize = writer.Size
            },
            _ => new AvroPocoReadNode(ToKind(writer.Tag))
            {
                IsZeroWidth = writer.Tag == AvroWriterSchemaTag.Null
            }
        };
    }

    private static AvroPocoReadNode BuildSkipRecord(
        AvroWriterSchema record,
        Dictionary<AvroWriterSchema, AvroPocoReadNode> records)
    {
        if (records.TryGetValue(record, out AvroPocoReadNode? existing))
        {
            return existing;
        }

        var node = new AvroPocoReadNode(AvroPocoTypeKind.Record);
        records.Add(record, node);
        node.Fields = BuildSkipFields(record, records);
        node.IsZeroWidth = AreZeroWidth(node.Fields.Span);
        return node;
    }

    private static AvroPocoReadNode BuildSkipCollection(
        AvroWriterSchema array,
        Dictionary<AvroWriterSchema, AvroPocoReadNode> records)
    {
        AvroPocoReadNode item = BuildSkipNode(array.Child!, records);
        return new AvroPocoReadNode(item.IsZeroWidth
            ? AvroPocoTypeKind.ZeroWidthArray
            : AvroPocoTypeKind.Array)
        {
            Item = item
        };
    }

    private static bool AreZeroWidth(ReadOnlySpan<AvroPocoReadNode> nodes)
    {
        for (int index = 0; index < nodes.Length; index++)
        {
            if (!nodes[index].IsZeroWidth)
            {
                return false;
            }
        }

        return true;
    }

    private static AvroPocoReadNode[] BuildSkipFields(
        AvroWriterSchema record,
        Dictionary<AvroWriterSchema, AvroPocoReadNode> records)
    {
        AvroWriterField[] fields = record.Fields;
        var nodes = new AvroPocoReadNode[fields.Length];
        for (int index = 0; index < nodes.Length; index++)
        {
            nodes[index] = BuildSkipNode(fields[index].Schema, records);
        }

        return nodes;
    }

    private static AvroPocoReadNode[] BuildSkipBranches(
        AvroWriterSchema union,
        Dictionary<AvroWriterSchema, AvroPocoReadNode> records)
    {
        AvroWriterSchema[] branches = union.Branches;
        var nodes = new AvroPocoReadNode[branches.Length];
        for (int index = 0; index < nodes.Length; index++)
        {
            nodes[index] = BuildSkipNode(branches[index], records);
        }

        return nodes;
    }

    private static int[] BuildEnumMap(AvroWriterSchema writer, ReadOnlySpan<string> readerSymbols)
    {
        string[] symbols = writer.Symbols;
        int[] map = new int[symbols.Length];
        for (int writerIndex = 0; writerIndex < symbols.Length; writerIndex++)
        {
            map[writerIndex] = readerSymbols.IndexOf(symbols[writerIndex]);
        }

        return map;
    }

    private static AvroPocoTypeKind ToKind(AvroWriterSchemaTag type)
    {
        return type switch
        {
            AvroWriterSchemaTag.Null => AvroPocoTypeKind.Null,
            AvroWriterSchemaTag.Boolean => AvroPocoTypeKind.Boolean,
            AvroWriterSchemaTag.Int => AvroPocoTypeKind.Int,
            AvroWriterSchemaTag.Long => AvroPocoTypeKind.Long,
            AvroWriterSchemaTag.Float => AvroPocoTypeKind.Float,
            AvroWriterSchemaTag.Double => AvroPocoTypeKind.Double,
            AvroWriterSchemaTag.Bytes => AvroPocoTypeKind.Bytes,
            AvroWriterSchemaTag.String => AvroPocoTypeKind.String,
            _ => throw new InvalidOperationException($"Unsupported Avro writer type '{type}'.")
        };
    }

    private static InvalidOperationException Incompatible(AvroWriterSchema writer, AvroPocoType reader)
    {
        return writer.Tag == AvroWriterSchemaTag.Logical
            ? new($"Writer Avro logical type '{writer.LogicalTypeName}' is incompatible with generated POCO type '{reader.Kind}'.")
            : new($"Writer Avro type '{writer.Tag}' is incompatible with generated POCO type '{reader.Kind}'.");
    }

    private static AvroPocoTypeKind? GetLogicalKind(string logicalTypeName)
    {
        return logicalTypeName switch
        {
            "date" => AvroPocoTypeKind.Date,
            "time-millis" => AvroPocoTypeKind.TimeMilliseconds,
            "time-micros" => AvroPocoTypeKind.TimeMicroseconds,
            "timestamp-millis" => AvroPocoTypeKind.TimestampMilliseconds,
            "timestamp-micros" => AvroPocoTypeKind.TimestampMicroseconds,
            "timestamp-nanos" => AvroPocoTypeKind.TimestampNanoseconds,
            "local-timestamp-millis" => AvroPocoTypeKind.LocalTimestampMilliseconds,
            "local-timestamp-micros" => AvroPocoTypeKind.LocalTimestampMicroseconds,
            "local-timestamp-nanos" => AvroPocoTypeKind.LocalTimestampNanoseconds,
            "uuid" => AvroPocoTypeKind.Uuid,
            "decimal" => AvroPocoTypeKind.Decimal,
            _ => null
        };
    }

    private static bool IsLogicalKind(AvroPocoTypeKind kind)
    {
        return kind is AvroPocoTypeKind.Date or AvroPocoTypeKind.Decimal or AvroPocoTypeKind.Uuid ||
            IsTemporalKind(kind);
    }

    private static bool IsTemporalKind(AvroPocoTypeKind kind)
    {
        return GetTemporalFamily(kind) != TemporalFamily.None;
    }

    /// <summary>
    /// Time, UTC timestamp and local timestamp values convert between units of the same family,
    /// because the generated reader scales the writer's value to ticks when it decodes it.
    /// </summary>
    private static bool LogicalKindsMatch(AvroPocoTypeKind writer, AvroPocoTypeKind reader)
    {
        if (writer == reader)
        {
            return true;
        }

        TemporalFamily family = GetTemporalFamily(writer);
        return family != TemporalFamily.None && family == GetTemporalFamily(reader);
    }

    private static TemporalFamily GetTemporalFamily(AvroPocoTypeKind kind)
    {
        return kind switch
        {
            AvroPocoTypeKind.TimeMilliseconds or AvroPocoTypeKind.TimeMicroseconds => TemporalFamily.Time,
            AvroPocoTypeKind.TimestampMilliseconds or AvroPocoTypeKind.TimestampMicroseconds or
                AvroPocoTypeKind.TimestampNanoseconds => TemporalFamily.Timestamp,
            AvroPocoTypeKind.LocalTimestampMilliseconds or AvroPocoTypeKind.LocalTimestampMicroseconds or
                AvroPocoTypeKind.LocalTimestampNanoseconds => TemporalFamily.LocalTimestamp,
            _ => TemporalFamily.None
        };
    }

    private enum TemporalFamily
    {
        None,
        Time,
        Timestamp,
        LocalTimestamp
    }

    private static bool DecimalMatches(AvroWriterSchema writer, AvroPocoType reader)
    {
        return int.TryParse(writer.GetPropertyText("precision"), NumberStyles.None, CultureInfo.InvariantCulture, out int precision) &&
        int.TryParse(writer.GetPropertyText("scale") ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out int scale) &&
        precision == reader.Precision && scale == reader.Scale;
    }
}
