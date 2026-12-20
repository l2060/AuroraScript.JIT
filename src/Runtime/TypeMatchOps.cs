using AuroraScript.Runtime.Types;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime;

// Only the 64-bit contracts change the representation of a successful match.
internal static class TypeMatchOps
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Int64(ref ScriptDatum value)
    {
        if (!TypeCheckOps.TryGetInt64(value, out var number)) return false;
        value = ScriptDatum.FromInt64(number);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool UInt64(ref ScriptDatum value)
    {
        if (!TypeCheckOps.TryGetUInt64(value, out var number)) return false;
        value = ScriptDatum.FromUInt64(number);
        return true;
    }

    public static bool Int32(ScriptDatum value) => value.IsDouble && TypeCheckOps.IsInt32(value.Number);
    public static bool UInt32(ScriptDatum value) => value.IsDouble && TypeCheckOps.IsUInt32(value.Number);
    public static bool Narrow(ScriptDatum value, int min, int max) =>
        Int32(value) && value.Number >= min && value.Number <= max;

    public static bool Object(ScriptDatum value) => value.Kind == ValueKind.NativeObject ||
        value.Kind == ValueKind.Object && value.Reference is ScriptObject;

    public static bool Array(ScriptDatum value) => value.Kind == ValueKind.Array && value.Reference is ScriptArray;

    public static bool Native<T>(ScriptDatum value, ScriptContext context) where T : class
    {
        if (!value.TryGetNative<T>(out var instance)) return false;
        context.Engine.GetNativeMembers(instance);
        return true;
    }
}
