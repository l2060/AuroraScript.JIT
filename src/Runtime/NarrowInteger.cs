using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime;

/// <summary>Exact Number boundaries for sbyte, byte, short and ushort. Arithmetic stays widened.</summary>
public static class NarrowInteger<T> where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
{
    internal static CheckedType Kind =>
        typeof(T) == typeof(byte) ? CheckedType.UInt8 :
        typeof(T) == typeof(sbyte) ? CheckedType.Int8 :
        typeof(T) == typeof(short) ? CheckedType.Int16 :
        typeof(T) == typeof(ushort) ? CheckedType.UInt16 :
        throw new NotSupportedException(typeof(T).Name);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fits(int value) =>
        value >= int.CreateChecked(T.MinValue) && value <= int.CreateChecked(T.MaxValue);

    /// <summary>Checks a widened integer before a constrained store.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T FromInt32(int value) => Fits(value)
        ? T.CreateTruncating(value) : RejectNumber(value);

    /// <summary>Checks a native Number without allocating a datum on success.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T FromNumber(double value) =>
        TypeCheckOps.IsInt32(value) && Fits((int)value) ? T.CreateTruncating((int)value) : RejectNumber(value);

    /// <summary>Reads an exact narrow integer from a dynamic argument.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Read(ScriptDatum value) => TypeCheckOps.TryGetInt32(value, out var n) && Fits(n) ? T.CreateTruncating(n) : Reject(value);

    /// <summary>Validates a dynamic store, using the widened integer representation.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ScriptDatum Check(ScriptDatum value)
        => ScriptDatum.FromInt32(int.CreateChecked(Read(value)));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T RejectNumber(double value) => Reject(ScriptDatum.FromNumber(value));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T Reject(ScriptDatum value)
    {
        TypeCheckOps.Mismatch(Kind, value);
        return default;
    }
}
