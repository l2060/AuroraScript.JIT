using AuroraScript.Runtime.Types;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    internal static class IterationOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptEnumerator GetEnumerator(ScriptObject value) =>
            (value ?? ScriptObject.Null).GetEnumerator();

        internal static ScriptEnumerator GetEnumerator(ScriptDatum value, ScriptContext context) =>
            value.Kind == ValueKind.NativeObject
                ? NativeMembers.Resolve(value, context).GetEnumerator(value.Reference)
                : GetEnumerator(ScriptDatum.ToObject(value));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MoveNext(ref ScriptEnumerator iterator, out ScriptDatum value) =>
            iterator.NextValue(out value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool MoveNext(ref ScriptEnumerator iterator, out ScriptDatum value, ScriptContext context)
        {
            if (!iterator.NextValue(out value)) return false;
            TypeCheckOps.CheckVisible(value, context);
            return true;
        }
    }
}
