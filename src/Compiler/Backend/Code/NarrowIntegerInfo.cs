using AuroraScript.Runtime;
using System;
using System.Numerics;
using System.Reflection;

namespace AuroraScript.Compiler.Backend.Code;

// The contract is independent of the evaluation stack type (always Int32).
internal sealed class NarrowIntegerInfo
{
    private static readonly NarrowIntegerInfo Signed8 = Create<sbyte>(), Unsigned8 = Create<byte>(),
        Signed16 = Create<short>(), Unsigned16 = Create<ushort>();

    internal readonly Type ClrType;
    internal readonly string Name;
    internal readonly int Min, Max;
    internal readonly MethodInfo Check, Read, FromNumber, FromInt32;

    private static NarrowIntegerInfo Create<T>() where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T> =>
        new(typeof(T), NarrowInteger<T>.Kind, int.CreateChecked(T.MinValue), int.CreateChecked(T.MaxValue),
            typeof(NarrowInteger<T>));

    private NarrowIntegerInfo(Type type, CheckedType kind, int min, int max, Type ops)
    {
        ClrType = type;
        Name = kind.ToString().ToLowerInvariant();
        Min = min;
        Max = max;
        Check = ops.GetMethod(nameof(NarrowInteger<byte>.Check));
        Read = ops.GetMethod(nameof(NarrowInteger<byte>.Read));
        FromNumber = ops.GetMethod(nameof(NarrowInteger<byte>.FromNumber));
        FromInt32 = ops.GetMethod(nameof(NarrowInteger<byte>.FromInt32));
    }

    internal bool Accepts(double value) => TypeCheckOps.IsInt32(value) && value >= Min && value <= Max;

    internal static NarrowIntegerInfo For(string name) =>
        FlowValueTypeFacts.TryGetCheckedType(name, out var kind) ? For(kind) : null;

    internal static NarrowIntegerInfo For(CheckedType kind) => kind switch
    {
        CheckedType.Int8 => Signed8,
        CheckedType.UInt8 => Unsigned8,
        CheckedType.Int16 => Signed16,
        CheckedType.UInt16 => Unsigned16,
        _ => null
    };

    internal static NarrowIntegerInfo For(Type type) =>
        type == typeof(byte) ? Unsigned8 : type == typeof(sbyte) ? Signed8 :
        type == typeof(short) ? Signed16 : type == typeof(ushort) ? Unsigned16 : null;
}
