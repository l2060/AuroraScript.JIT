using System;

namespace AuroraScript.Runtime.Serialization;

// TDoc tags are local to the document grammar. The script type system continues
// to use its own lowercase names, including for subsequent writes to a field.
internal static class TypedDocumentNumbers
{
    internal static CheckedType? Resolve(ReadOnlySpan<char> name) => name switch
    {
        "Int8" or "int8" => CheckedType.Int8,
        "UInt8" or "uint8" => CheckedType.UInt8,
        "Int16" or "int16" => CheckedType.Int16,
        "UInt16" or "uint16" => CheckedType.UInt16,
        "Int32" or "int32" => CheckedType.Int32,
        "UInt32" or "uint32" => CheckedType.UInt32,
        "Int64" or "int64" => CheckedType.Int64,
        "UInt64" or "uint64" => CheckedType.UInt64,
        "Float32" or "float32" => CheckedType.Float32,
        "Float64" or "float64" => CheckedType.Float64,
        _ => null
    };

    internal static (string Tag, string Script) Names(CheckedType type) => type switch
    {
        CheckedType.Int8 => ("Int8", "int8"),
        CheckedType.UInt8 => ("UInt8", "uint8"),
        CheckedType.Int16 => ("Int16", "int16"),
        CheckedType.UInt16 => ("UInt16", "uint16"),
        CheckedType.Int32 => ("Int32", "int32"),
        CheckedType.UInt32 => ("UInt32", "uint32"),
        CheckedType.Int64 => ("Int64", "int64"),
        CheckedType.UInt64 => ("UInt64", "uint64"),
        CheckedType.Float32 => ("Float32", "float32"),
        CheckedType.Float64 => ("Float64", "float64"),
        _ => default
    };

    // Check the exact token before narrowing. A fractional literal can round
    // to an integer when parsed through double.
    internal static bool FitsInteger(CheckedType type, long value) => type switch
    {
        CheckedType.Int8 => value is >= sbyte.MinValue and <= sbyte.MaxValue,
        CheckedType.UInt8 => value is >= byte.MinValue and <= byte.MaxValue,
        CheckedType.Int16 => value is >= short.MinValue and <= short.MaxValue,
        CheckedType.UInt16 => value is >= ushort.MinValue and <= ushort.MaxValue,
        CheckedType.Int32 => value is >= int.MinValue and <= int.MaxValue,
        CheckedType.UInt32 => value is >= uint.MinValue and <= uint.MaxValue,
        _ => false
    };
}
