using AuroraScript.Runtime.Types;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    internal static class IterationOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptEnumerator GetEnumerator(ScriptObject value) =>
            (value ?? ScriptObject.Null).GetEnumerator();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MoveNext(ref ScriptEnumerator iterator, out ScriptDatum value) =>
            iterator.NextValue(out value);
    }
}
