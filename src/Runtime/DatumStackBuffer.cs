using System;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    // Managed references require GC-tracked inline storage. Bound the stack
    // footprint regardless of how many arguments the host supplies.
    [InlineArray(Capacity)]
    internal struct HostArgumentBuffer
    {
        internal const int Capacity = 32;
        private ScriptDatum _element;

        internal static Span<ScriptDatum> Create(ref HostArgumentBuffer buffer, int count) => count <= Capacity ? buffer[..count] : new ScriptDatum[count];
    }

    /// <summary>
    /// A fixed-size stack-allocated buffer for passing arguments to bonded native functions.
    /// Each call frame gets its own buffer, ensuring reentrant safety with zero heap allocation.
    /// </summary>

    [InlineArray(1)]
    internal struct DatumBuffer1
    {
        private ScriptDatum _element;
    }

    [InlineArray(2)]
    internal struct DatumBuffer2
    {
        private ScriptDatum _element;
    }

    [InlineArray(3)]
    internal struct DatumBuffer3
    {
        private ScriptDatum _element;
    }

    [InlineArray(4)]
    internal struct DatumBuffer4
    {
        private ScriptDatum _element;
    }

    [InlineArray(5)]
    internal struct DatumBuffer5
    {
        private ScriptDatum _element;
    }

    [InlineArray(6)]
    internal struct DatumBuffer6
    {
        private ScriptDatum _element;
    }

    [InlineArray(7)]
    internal struct DatumBuffer7
    {
        private ScriptDatum _element;
    }

    [InlineArray(DatumBuffer8.Capacity)]
    internal struct DatumBuffer8
    {
        internal const int Capacity = 8;
        private ScriptDatum _element;

        public static void Set(ScriptDatum value, ref DatumBuffer8 buffer, int index) => buffer[index] = value;

        public static ReadOnlySpan<ScriptDatum> AsReadOnlySpan(ref DatumBuffer8 buffer, int count) => buffer[..count];
    }
}
