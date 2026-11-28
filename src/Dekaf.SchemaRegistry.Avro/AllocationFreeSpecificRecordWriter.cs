using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Dekaf.SchemaRegistry.Avro;

internal sealed unsafe class AllocationFreeSpecificRecordWriter<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>
{
    private readonly FieldPlan[] _fields;

    private AllocationFreeSpecificRecordWriter(FieldPlan[] fields)
    {
        _fields = fields;
    }

    internal static AllocationFreeSpecificRecordWriter<T> Create(global::Avro.Schema schema)
    {
        Type recordType = typeof(T);
        if (recordType.IsValueType)
        {
            throw new NotSupportedException(
                $"SpecificRecord type {recordType} must be a reference type for allocation-free serialization.");
        }

        if (schema is not global::Avro.RecordSchema recordSchema)
        {
            throw new NotSupportedException(
                $"SpecificRecord type {recordType} must expose an Avro record schema.");
        }

        var fields = new FieldPlan[recordSchema.Fields.Count];
        PropertyInfo[] properties = recordType.GetProperties();
        var claimedProperties = new HashSet<PropertyInfo>();
        for (int i = 0; i < fields.Length; i++)
        {
            fields[i] = CreateFieldPlan(
                recordSchema.Fields[i],
                recordType,
                properties,
                claimedProperties);
        }

        return new AllocationFreeSpecificRecordWriter<T>(fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Write(T value, AllocationFreeBinaryEncoder encoder)
    {
        FieldPlan[] fields = _fields;
        for (int i = 0; i < fields.Length; i++)
        {
            ref readonly FieldPlan field = ref fields[i];
            switch (field.Kind)
            {
                case FieldKind.Null:
                    encoder.WriteNull();
                    break;
                case FieldKind.Boolean:
                    encoder.WriteBoolean(((delegate* managed<T, bool>)field.Getter)(value));
                    break;
                case FieldKind.Int:
                    encoder.WriteInt(((delegate* managed<T, int>)field.Getter)(value));
                    break;
                case FieldKind.Long:
                    encoder.WriteLong(((delegate* managed<T, long>)field.Getter)(value));
                    break;
                case FieldKind.Float:
                    encoder.WriteFloat(((delegate* managed<T, float>)field.Getter)(value));
                    break;
                case FieldKind.Double:
                    encoder.WriteDouble(((delegate* managed<T, double>)field.Getter)(value));
                    break;
                case FieldKind.String:
                    {
                        string fieldValue = ((delegate* managed<T, string>)field.Getter)(value);
                        if (fieldValue is null)
                        {
                            ThrowNullValue(field.Kind);
                        }

                        encoder.WriteString(fieldValue);
                        break;
                    }
                case FieldKind.Bytes:
                    {
                        byte[] fieldValue = ((delegate* managed<T, byte[]>)field.Getter)(value);
                        if (fieldValue is null)
                        {
                            ThrowNullValue(field.Kind);
                        }

                        encoder.WriteBytes(fieldValue);
                        break;
                    }
                default:
                    throw new InvalidOperationException($"Unknown SpecificRecord field kind {field.Kind}.");
            }
        }
    }

    private static FieldPlan CreateFieldPlan(
        global::Avro.Field field,
        Type recordType,
        PropertyInfo[] properties,
        HashSet<PropertyInfo> claimedProperties)
    {
        FieldKind kind = GetFieldKind(field, recordType);
        if (kind == FieldKind.Null)
        {
            return new FieldPlan(kind, 0);
        }

        PropertyInfo? property = FindProperty(recordType, field, properties);
        if (property?.GetMethod is not { IsStatic: false, IsAbstract: false } getter ||
            property.GetIndexParameters().Length != 0)
        {
            throw UnsupportedField(
                recordType,
                field,
                $"a readable public property named '{field.Name}' was not found");
        }

        if (getter is { IsVirtual: true, IsFinal: false })
        {
            throw UnsupportedField(
                recordType,
                field,
                $"property '{property.Name}' has an overridable getter");
        }

        Type expectedType = GetExpectedType(kind);
        if (property.PropertyType != expectedType)
        {
            throw UnsupportedField(
                recordType,
                field,
                $"property '{property.Name}' has type {property.PropertyType}, expected {expectedType}");
        }

        if (!claimedProperties.Add(property))
        {
            throw UnsupportedField(
                recordType,
                field,
                $"property '{property.Name}' also matches another schema field");
        }

        return new FieldPlan(kind, getter.MethodHandle.GetFunctionPointer());
    }

    private static PropertyInfo? FindProperty(
        Type recordType,
        global::Avro.Field field,
        PropertyInfo[] properties)
    {
        PropertyInfo? match = null;
        for (int i = 0; i < properties.Length; i++)
        {
            if (!string.Equals(properties[i].Name, field.Name, StringComparison.Ordinal))
            {
                continue;
            }

            if (match is not null)
            {
                throw UnsupportedField(
                    recordType,
                    field,
                    $"multiple public properties named '{field.Name}' were found");
            }

            match = properties[i];
        }

        if (match is not null)
        {
            return match;
        }

        for (int i = 0; i < properties.Length; i++)
        {
            if (!string.Equals(properties[i].Name, field.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match is not null)
            {
                throw UnsupportedField(
                    recordType,
                    field,
                    $"multiple public properties match '{field.Name}' ignoring case");
            }

            match = properties[i];
        }

        return match;
    }

    private static FieldKind GetFieldKind(global::Avro.Field field, Type recordType)
    {
        return field.Schema.Tag switch
        {
            global::Avro.Schema.Type.Null => FieldKind.Null,
            global::Avro.Schema.Type.Boolean => FieldKind.Boolean,
            global::Avro.Schema.Type.Int => FieldKind.Int,
            global::Avro.Schema.Type.Long => FieldKind.Long,
            global::Avro.Schema.Type.Float => FieldKind.Float,
            global::Avro.Schema.Type.Double => FieldKind.Double,
            global::Avro.Schema.Type.String => FieldKind.String,
            global::Avro.Schema.Type.Bytes => FieldKind.Bytes,
            _ => throw UnsupportedField(recordType, field, $"schema type {field.Schema.Tag} is not supported")
        };
    }

    private static Type GetExpectedType(FieldKind kind)
    {
        return kind switch
        {
            FieldKind.Boolean => typeof(bool),
            FieldKind.Int => typeof(int),
            FieldKind.Long => typeof(long),
            FieldKind.Float => typeof(float),
            FieldKind.Double => typeof(double),
            FieldKind.String => typeof(string),
            FieldKind.Bytes => typeof(byte[]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
    }

    private static NotSupportedException UnsupportedField(
        Type recordType,
        global::Avro.Field field,
        string reason)
    {
        return new(
            $"SpecificRecord field '{field.Name}' on {recordType} cannot use allocation-free serialization: " +
            $"{reason}. Use GenericRecord or a supported scalar SpecificRecord shape.");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNullValue(FieldKind kind)
    {
        throw new global::Avro.AvroTypeException(
            $"SpecificRecord {kind} fields cannot be null when the Avro schema is non-nullable.");
    }

    private readonly record struct FieldPlan(FieldKind Kind, nint Getter);

    private enum FieldKind : byte
    {
        Null,
        Boolean,
        Int,
        Long,
        Float,
        Double,
        String,
        Bytes
    }
}
