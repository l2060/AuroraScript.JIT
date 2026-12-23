using AuroraScript.Runtime.Types;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// Represents the compact dynamic value crossing AuroraScript runtime boundaries.
    /// Scalars keep all 64 value bits and share a tag in the GC-tracked reference slot.
    /// Strings and objects use that slot for their reference and store the kind in payload.
    /// The zero-initialized pair is null.
    /// </summary>
    [DebuggerTypeProxy(typeof(Debugging.ScriptDatumDebugView))]
    [DebuggerDisplay("{DebuggerDisplayValue,nq}", Type = "{DebuggerDisplayType,nq}")]
    [StructLayout(LayoutKind.Sequential)]
    public partial struct ScriptDatum : IEquatable<ScriptDatum>
    {
        // Finish the scalar store before the GC write barrier so the array
        // element address need not stay live across the barrier.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Store(in ScriptDatum value)
        {
            payload = value.payload;
            reference = value.reference;
        }

        internal readonly bool SameBits(ScriptDatum other) =>
            payload == other.payload && ReferenceEquals(reference, other.reference);

        // Keep the singletons on their own type: the static NaN/True/False values
        // can be initialized before other fields of this partial struct.
        private sealed class ScalarTag(ValueKind kind)
        {
            internal readonly ValueKind Kind = kind;
            internal static readonly ScalarTag Number = new(ValueKind.Number);
            internal static readonly ScalarTag Int32 = new(ValueKind.Int32);
            internal static readonly ScalarTag Int64 = new(ValueKind.Int64);
            internal static readonly ScalarTag UInt64 = new(ValueKind.UInt64);
            internal static readonly ScalarTag Boolean = new(ValueKind.Boolean);
        }

        // A legacy Kind setter can precede the Object setter in an initializer.
        private static readonly object s_kindMarker = new();

        private object reference;
        private ulong payload;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ScriptDatum(object reference, ulong payload)
        {
            this.reference = reference;
            this.payload = payload;
        }

        /// <summary>Gets the kind of value stored in this datum.</summary>
        public ValueKind Kind
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get => reference is ScalarTag tag ? tag.Kind : (ValueKind)(short)payload;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                var currentKind = Kind;
                switch (value)
                {
                    case ValueKind.Null:
                        SetNull();
                        return;
                    case ValueKind.Boolean:
                        SetBoolean(currentKind == ValueKind.Boolean && Boolean);
                        return;
                    case ValueKind.Number:
                        SetNumber(currentKind == ValueKind.Number ? Number : 0d);
                        return;
                    case ValueKind.Int32:
                        this = FromInt32(currentKind == ValueKind.Int32 ? (int)Number : 0);
                        return;
                    case ValueKind.Int64:
                        SetInt64(currentKind == ValueKind.Int64 ? Int64 : 0L);
                        return;
                    case ValueKind.UInt64:
                        SetUInt64(currentKind == ValueKind.UInt64 ? UInt64 : 0UL);
                        return;
                    case ValueKind.NativeObject:
                        if (currentKind != ValueKind.NativeObject)
                            throw new InvalidOperationException("Use AuroraEngine.ToNativeDatum to create a NativeObject.");
                        return;
                    case ValueKind.String:
                        SetString(reference switch
                        {
                            string text => text,
                            StringValue text => text.Value,
                            _ => string.Empty
                        });
                        return;
                    default:
                        if ((value & ValueKind.Numeric) != 0) throw new ArgumentOutOfRangeException(nameof(value));
                        payload = (ulong)(short)value;
                        if (reference is not ScriptObject) reference = s_kindMarker;
                        return;
                }
            }
        }

        /// <summary>Tests the physical Double tag without loading its kind or converting integers.</summary>
        internal readonly bool IsDouble => ReferenceEquals(reference, ScalarTag.Number);

        /// <summary>True for numeric primitives only. Does not parse or convert the value.</summary>
        public readonly bool IsNumeric => (Kind & ValueKind.Numeric) != 0;

        /// <summary>True when the payload can be read directly through Number.</summary>
        internal readonly bool IsNumberStorage => IsDouble || ReferenceEquals(reference, ScalarTag.Int32);

        /// <summary>Creates a signed 32-bit script integer without allocating a wrapper.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum FromInt32(int value) =>
            new(ScalarTag.Int32, BitConverter.DoubleToUInt64Bits(value));

        // The tag can also be the raw numeric payload of a scalar. Check the
        // payload first so ordinary object and array dispatch avoid a type test.
        internal readonly bool IsNativeObject
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => payload == (ulong)ValueKind.NativeObject && reference is not ScalarTag;
        }

        /// <summary>Reads the raw Double for Number and Int32. Use TryToNumber for coercion.</summary>
        public double Number
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get => BitConverter.UInt64BitsToDouble(payload);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetNumber(value);
        }

        /// <summary>Gets the Boolean payload.</summary>
        public bool Boolean
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get => payload != 0;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetBoolean(value);
        }

        /// <summary>
        /// Gets the referenced script object. String primitives are materialized only
        /// when this compatibility view is explicitly requested.
        /// </summary>
        public ScriptObject Object
        {
            readonly get
            {
                if (reference is ScriptObject scriptObject)
                {
                    return scriptObject;
                }

                return reference is string text ? StringValue.Of(text) : null;
            }
            set => WriteObject(ref this, value);
        }

        /// <summary>
        /// Gets the legacy string object view. Runtime code should use the allocation-free
        /// <see cref="StringText"/> view instead.
        /// </summary>
        public StringValue String
        {
            readonly get => reference is string text ? StringValue.Of(text) : reference as StringValue;
            set => SetString(value?.Value);
        }

        /// <summary>Gets the raw CLR string without allocating a compatibility wrapper.</summary>
        internal readonly string StringText => reference as string;

        /// <summary>Gets the raw managed reference for internal kind-specialized code.</summary>
        internal readonly object Reference => reference;

        /// <summary>Extracts the original plain host instance, including assignable derived types.</summary>
        public readonly bool TryGetNative<T>(out T value) where T : class
        {
            value = IsNativeObject ? reference as T : null;
            return value != null;
        }

        // Callers have already validated the host reference at the engine boundary.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ScriptDatum FromHostReference(object value) =>
            value is ScriptObject script ? FromObject(script) : FromNativeReference(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ScriptDatum FromNativeReference(object value) =>
            value == null ? default : new ScriptDatum(value, (ulong)ValueKind.NativeObject);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ScriptDatum CreateBoolean(bool value)
        {
            return new ScriptDatum(ScalarTag.Boolean, value ? 1UL : 0UL);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ScriptDatum CreateNumber(double value) =>
            new(ScalarTag.Number, BitConverter.DoubleToUInt64Bits(value));

        /// <summary>Gets the exact signed 64-bit integer payload.</summary>
        public long Int64
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get => unchecked((long)payload);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetInt64(value);
        }

        /// <summary>Gets the exact unsigned 64-bit integer payload.</summary>
        public ulong UInt64
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            readonly get => payload;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetUInt64(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ScriptDatum CreateInt64(long value)
        {
            return new ScriptDatum(ScalarTag.Int64, unchecked((ulong)value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ScriptDatum CreateUInt64(ulong value)
        {
            return new ScriptDatum(ScalarTag.UInt64, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ScriptDatum CreateString(string value)
        {
            return new ScriptDatum(value ?? string.Empty, (ulong)(short)ValueKind.String);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ScriptDatum CreateReference(ValueKind kind, ScriptObject value)
        {
            return value == null
                ? default
                : new ScriptDatum(value, (ulong)(short)kind);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetNull() => this = default;

        private void SetBoolean(bool value) => this = CreateBoolean(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetNumber(double value)
        {
            // Reusing a Number slot only needs a payload store, without a GC write barrier.
            if (!IsDouble) reference = ScalarTag.Number;
            payload = BitConverter.DoubleToUInt64Bits(value);
        }

        private void SetInt64(long value) => this = CreateInt64(value);

        private void SetUInt64(ulong value) => this = CreateUInt64(value);

        private void SetString(string value) => this = CreateString(value);

        private void SetReference(ValueKind kind, ScriptObject value) => this = CreateReference(kind, value);

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal readonly string DebuggerDisplayValue => Debugging.ScriptDebugView.FormatValue(this);

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal readonly string DebuggerDisplayType => Debugging.ScriptDebugView.GetTypeName(this);

        /// <summary>Returns the script value's string representation.</summary>
        public override readonly string ToString()
        {
            return ScriptDatum.ToString(this);
        }

        /// <summary>Returns the script value's semantic hash code.</summary>
        public override readonly int GetHashCode()
        {
            return Kind switch
            {
                ValueKind.Null => ScriptObject.Null.GetHashCode(),
                ValueKind.Boolean => (Boolean ? 1d : 0d).GetHashCode(),
                ValueKind.Number or ValueKind.Int32 => Number.GetHashCode(),
                // Equal integers and doubles must hash alike. Distinct integers
                // may collide here; equality still compares their exact values.
                ValueKind.Int64 => ((double)Int64).GetHashCode(),
                ValueKind.UInt64 => ((double)UInt64).GetHashCode(),
                ValueKind.NativeObject => RuntimeHelpers.GetHashCode(reference),
                ValueKind.String => TryToNumber(this, out var number)
                    ? number.GetHashCode()
                    : StringText.GetHashCode(StringComparison.Ordinal),
                _ => reference.GetHashCode(),
            };
        }

        /// <summary>Compares boxed storage, using reference identity for plain native instances.</summary>
        public override readonly bool Equals(object obj) =>
            obj is ScriptDatum other && payload == other.payload &&
            (IsNativeObject ? ReferenceEquals(reference, other.reference) : object.Equals(reference, other.reference));

        /// <summary>Compares two values using AuroraScript equality semantics.</summary>
        public readonly bool Equals(ScriptDatum other)
        {
            var a = other;
            var b = this;
            var aKind = a.Kind;
            var bKind = b.Kind;
            if (aKind == bKind)
            {
                return aKind switch
                {
                    ValueKind.Null => true,
                    ValueKind.Boolean => a.Boolean == b.Boolean,
                    ValueKind.Number or ValueKind.Int32 => a.Number == b.Number,
                    ValueKind.Int64 => a.Int64 == b.Int64,
                    ValueKind.UInt64 => a.UInt64 == b.UInt64,
                    ValueKind.String => a.StringText == b.StringText,
                    _ => ReferenceEquals(a.reference, b.reference),
                };
            }

            if (ValueOps.TryCompareInteger64(a, b, out var comparison))
                return comparison == 0;
            return TryToNumber(a, out var na) && TryToNumber(b, out var nb) && na == nb;
        }
    }
}
