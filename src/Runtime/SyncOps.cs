using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    internal static class SyncOps
    {
        internal const int Infinite = System.Threading.Timeout.Infinite;

        // Primitive conversions can allocate wrappers or return shared singletons.
        // Only an existing object reference can identify the same monitor on every call.
        internal static object Target(ScriptDatum value)
        {
            if ((value.Kind & ValueKind.Object) != 0 && value.Reference != null)
                return value.Reference;
            throw new AuroraRuntimeException("A sync target must be a non-null object.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Timeout32(int value) => value >= Infinite ? value : InvalidTimeout();

        // The all-ones bit pattern is an out-of-range positive value for unsigned inputs.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Timeout64(long value, bool unsigned) =>
            value >= (unsigned ? 0 : Infinite) && value <= int.MaxValue ? (int)value : InvalidTimeout();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int TimeoutNumber(double value) =>
            TypeCheckOps.IsInt32(value) && value >= Infinite ? (int)value : InvalidTimeout();

        internal static int Timeout(ScriptDatum value) =>
            TypeCheckOps.TryGetInt32(value, out var milliseconds) ? Timeout32(milliseconds) : InvalidTimeout();

        private static int InvalidTimeout() =>
            throw new AuroraRuntimeException("A sync timeout must be -1 for an infinite wait or an integer from 0 to 2147483647 milliseconds.");
    }
}
