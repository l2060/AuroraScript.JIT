using AuroraScript.Runtime.Types;
using System;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    /// <summary>Exact value types supported by script type assertions.</summary>
    public enum CheckedType : byte
    {
        /// <summary>Null value.</summary>
        Null,
        /// <summary>Boolean primitive.</summary>
        Boolean,
        /// <summary>Number primitive.</summary>
        Number,
        /// <summary>String primitive.</summary>
        String,
        /// <summary>Plain script object.</summary>
        Object,
        /// <summary>Script array.</summary>
        Array,
        /// <summary>Signed 32-bit packed array.</summary>
        Int32Array,
        /// <summary>Signed 8-bit packed array.</summary>
        Int8Array,
        /// <summary>Single-precision packed array.</summary>
        Float32Array,
        /// <summary>Double-precision packed array.</summary>
        Float64Array,
        /// <summary>Boolean packed array.</summary>
        BooleanArray,
        /// <summary>Unsigned 8-bit packed array.</summary>
        UInt8Array,
        /// <summary>Signed 16-bit packed array.</summary>
        Int16Array,
        /// <summary>Unsigned 16-bit packed array.</summary>
        UInt16Array,
        /// <summary>Unsigned 32-bit packed array.</summary>
        UInt32Array,
        /// <summary>Signed 64-bit packed array.</summary>
        Int64Array,
        /// <summary>Unsigned 64-bit packed array.</summary>
        UInt64Array,
        /// <summary>
        /// Number constrained to an exact signed 32-bit integer.
        /// This remains a script number at runtime.
        /// </summary>
        Int32,
        /// <summary>
        /// Number constrained to an exact unsigned 32-bit integer.
        /// This remains a script number at runtime.
        /// </summary>
        UInt32,
        /// <summary>Exact signed 64-bit integer primitive.</summary>
        Int64,
        /// <summary>Exact unsigned 64-bit integer primitive.</summary>
        UInt64,
        /// <summary>Number constrained to int8.</summary>
        Int8,
        /// <summary>Number constrained to uint8.</summary>
        UInt8,
        /// <summary>Number constrained to int16.</summary>
        Int16,
        /// <summary>Number constrained to uint16.</summary>
        UInt16,
        /// <summary>IEEE double, allowing exact conversion of integer inputs.</summary>
        Float64,
        /// <summary>IEEE single precision, widened to double after rounding.</summary>
        Float32,
    }

    /// <summary>
    /// Exact runtime assertions for native builtin types on typed parameters
    /// and <c>value as Number</c>-style checks, including structural boundaries.
    /// </summary>
    public static class TypeCheckOps
    {
        // float64 represents every integer up to 2^53. At the boundary a
        // unit increment can round back to the same value.
        internal const long UnitStepLimit = 1L << 53;
        internal const long MaxSafeInteger = UnitStepLimit - 1;

        internal static bool TryGetSignedInteger(ulong magnitude, bool negative, out long value)
        {
            if (magnitude > (negative ? 1UL << 63 : (ulong)long.MaxValue))
            {
                value = 0;
                return false;
            }
            // The one extra negative magnitude represents long.MinValue.
            value = negative ? unchecked(-(long)magnitude) : (long)magnitude;
            return true;
        }

        internal static bool IsSafeIntegerRange(long min, long max) =>
            min >= -MaxSafeInteger && max <= MaxSafeInteger;

        internal static bool IsSafeInteger(double value) =>
            value >= -MaxSafeInteger && value <= MaxSafeInteger &&
            (long)value == value && (value != 0d || IsPositiveZero(value));

        /// <summary>Checks a nullable native reference only at dereference.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CheckNativeReceiver(ScriptObject receiver, string member)
        {
            if (receiver == null) ScriptObject.Null.GetPropertyDatum(null, member);
        }

        /// <summary>Checks the receiver after evaluating the assignment value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CheckNativeWrite(ScriptObject receiver, string member)
        {
            CheckNativeReceiver(receiver, member);
            receiver.EnsureWritable();
        }

        /// <summary>Checks a native indexer without materializing a script object or key.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CheckNativeIndex(ScriptObject receiver, int index, bool write)
        {
            if (receiver == null) ScriptObject.Null.GetPropertyDatum(null, index.ToString());
            if (write) receiver.EnsureWritable();
        }

        /// <summary>
        /// Validates <paramref name="value"/> against an exact script type and
        /// returns the unchanged value.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ScriptDatum Check(ScriptDatum value, CheckedType expected)
        {
            return expected switch
            {
                CheckedType.Null => CheckNull(value),
                CheckedType.Boolean => CheckBoolean(value),
                CheckedType.Number => CheckNumber(value),
                CheckedType.Float64 => CheckFloat64(value),
                CheckedType.Float32 => CheckFloat32(value),
                CheckedType.Int8 => NarrowInteger<sbyte>.Check(value),
                CheckedType.UInt8 => NarrowInteger<byte>.Check(value),
                CheckedType.Int16 => NarrowInteger<short>.Check(value),
                CheckedType.UInt16 => NarrowInteger<ushort>.Check(value),
                CheckedType.Int32 => CheckInt32(value),
                CheckedType.UInt32 => CheckUInt32(value),
                CheckedType.Int64 => CheckInt64(value),
                CheckedType.UInt64 => CheckUInt64(value),
                CheckedType.String => CheckString(value),
                CheckedType.Object => CheckObject(value),
                CheckedType.Array => CheckArray(value),
                CheckedType.Int32Array => CheckInt32Array(value),
                CheckedType.Int8Array => CheckInt8Array(value),
                CheckedType.Float32Array => CheckFloat32Array(value),
                CheckedType.Float64Array => CheckFloat64Array(value),
                CheckedType.BooleanArray => CheckBooleanArray(value),
                CheckedType.UInt8Array => CheckUInt8Array(value),
                CheckedType.Int16Array => CheckInt16Array(value),
                CheckedType.UInt16Array => CheckUInt16Array(value),
                CheckedType.UInt32Array => CheckUInt32Array(value),
                CheckedType.Int64Array => CheckInt64Array(value),
                CheckedType.UInt64Array => CheckUInt64Array(value),
                _ => Mismatch(expected, value)
            };
        }

        /// <summary>Validates an exact null value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckNull(ScriptDatum value) =>
            value.Kind == ValueKind.Null
                ? value
                : Mismatch(CheckedType.Null, value);

        /// <summary>Validates an exact Boolean value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckBoolean(ScriptDatum value) =>
            value.Kind == ValueKind.Boolean
                ? value
                : Mismatch(CheckedType.Boolean, value);

        /// <summary>Validates an exact Number value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckNumber(ScriptDatum value) =>
            value.IsNumeric
                ? value
                : Mismatch(CheckedType.Number, value);

        /// <summary>Checks the Number contract and returns its native value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double CheckNumberValue(ScriptDatum value)
        {
            if (value.IsNumberStorage) return value.Number;
            if (value.Kind == ValueKind.Int64) return value.Int64;
            if (value.Kind == ValueKind.UInt64) return value.UInt64;
            Mismatch(CheckedType.Number, value);
            return 0;
        }

        /// <summary>Rounds a number to single precision, rejecting finite overflow.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double RoundFloat32(double number)
        {
            float rounded = (float)number;
            if (float.IsInfinity(rounded) && double.IsFinite(number))
                throw new AuroraRuntimeException("Value is outside the float32 range.");
            return rounded;
        }

        /// <summary>Converts a numeric datum to single precision without an intermediate double for wide integers.</summary>
        public static double CheckFloat32Value(ScriptDatum value)
        {
            if (value.IsNumberStorage) return RoundFloat32(value.Number);
            if (value.Kind == ValueKind.Int64) return (float)value.Int64;
            if (value.Kind == ValueKind.UInt64) return (float)value.UInt64;
            Mismatch(CheckedType.Float32, value);
            return 0;
        }

        /// <summary>Reads a single-precision argument for a native host method.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float CheckSingle(ScriptDatum value) => (float)CheckFloat32Value(value);

        /// <summary>Stores the rounded value using the ordinary floating-point representation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckFloat32(ScriptDatum value) => ScriptDatum.FromNumber(CheckFloat32Value(value));

        /// <summary>Checks a lossless floating-point boundary.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckFloat64(ScriptDatum value) => ScriptDatum.FromNumber(CheckFloat64Value(value));

        /// <summary>Accepts only numeric inputs which round-trip through double.</summary>
        public static double CheckFloat64Value(ScriptDatum value)
        {
            if (TryGetFloat64(value, out var number)) return number;
            Mismatch(CheckedType.Float64, value);
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetFloat64(ScriptDatum value, out double number)
        {
            if (value.IsNumberStorage)
            {
                number = value.Number;
                return true;
            }
            if (value.Kind == ValueKind.Int64)
            {
                number = value.Int64;
                return number < 9223372036854775808d && (long)number == value.Int64;
            }
            if (value.Kind == ValueKind.UInt64)
            {
                number = value.UInt64;
                return number < 18446744073709551616d && (ulong)number == value.UInt64;
            }
            number = 0;
            return false;
        }

        /// <summary>Checks the Boolean contract and returns its native value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CheckBooleanValue(ScriptDatum value) => CheckBoolean(value).Boolean;

        /// <summary>Checks the String contract and returns its native value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string CheckStringValue(ScriptDatum value) => GetStringValue(CheckString(value));

        /// <summary>
        /// Validates a Number whose value is an exact signed 32-bit integer.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckInt32(ScriptDatum value) =>
            ScriptDatum.FromInt32(CheckInt32Value(value));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetInt32(ScriptDatum value, out int result)
        {
            switch (value.Kind)
            {
                case ValueKind.Number or ValueKind.Int32 when IsInt32(value.Number):
                    result = (int)value.Number;
                    return true;
                case ValueKind.Int64 when value.Int64 is >= int.MinValue and <= int.MaxValue:
                    result = (int)value.Int64;
                    return true;
                case ValueKind.UInt64 when value.UInt64 <= int.MaxValue:
                    result = (int)value.UInt64;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        /// <summary>
        /// Validates a dynamic value as an exact signed 32-bit integer and
        /// returns it as System.Int32. Callers that need the integer skip the
        /// general numeric coercion, whose string and object cases cannot
        /// apply once the check has passed.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CheckInt32Value(ScriptDatum value)
        {
            if (TryGetInt32(value, out var result)) return result;
            Mismatch(CheckedType.Int32, value);
            return 0;
        }

        /// <summary>
        /// Validates a Number that is already native double storage and returns
        /// it as System.Int32, without a ScriptDatum round trip.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CheckInt32Number(double value)
        {
            var truncated = (int)value;
            if (truncated == value && (truncated != 0 || IsPositiveZero(value)))
            {
                return truncated;
            }
            return MismatchNumber(value);
        }

        /// <summary>Explicit numeric cast: truncate toward zero, rejecting non-finite or out-of-range results.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CastInt32Number(double value)
        {
            var integer = System.Math.Truncate(value);
            if (integer >= int.MinValue && integer <= int.MaxValue)
                return (int)integer;
            throw new AuroraRuntimeException("Cannot convert number to int32: value is not finite or is out of range.");
        }

        /// <summary>Explicitly casts a numeric datum to int32, truncating toward zero.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CastInt32Value(ScriptDatum value)
        {
            return value.Kind switch
            {
                ValueKind.Number or ValueKind.Int32 => CastInt32Number(value.Number),
                ValueKind.Int64 => CastInt32Number(value.Int64),
                ValueKind.UInt64 => CastInt32Number(value.UInt64),
                _ => throw new AuroraRuntimeException("An int32 cast requires a numeric value.")
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int MismatchNumber(double value)
        {
            Mismatch(CheckedType.Int32, ScriptDatum.FromNumber(value));
            return 0;
        }

        /// <summary>
        /// Returns whether a Number is represented exactly by System.Int32.
        /// Negative zero is excluded because native integer storage cannot
        /// preserve its observable sign.
        /// </summary>
        /// <remarks>
        /// The round trip covers range and integrality in one conversion:
        /// .NET saturates out-of-range double to int and maps NaN to zero, so
        /// no saturated or fractional value can compare equal to its source.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsInt32(double number)
        {
            var truncated = (int)number;
            return truncated == number &&
                (truncated != 0 || IsPositiveZero(number));
        }

        /// <summary>
        /// Validates a Number whose value is an exact unsigned 32-bit integer.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckUInt32(ScriptDatum value) =>
            ScriptDatum.FromNumber(CheckUInt32Value(value));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetUInt32(ScriptDatum value, out uint result)
        {
            switch (value.Kind)
            {
                case ValueKind.Number or ValueKind.Int32 when IsUInt32(value.Number):
                    result = (uint)value.Number;
                    return true;
                case ValueKind.Int64 when value.Int64 is >= uint.MinValue and <= uint.MaxValue:
                    result = (uint)value.Int64;
                    return true;
                case ValueKind.UInt64 when value.UInt64 <= uint.MaxValue:
                    result = (uint)value.UInt64;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        /// <summary>
        /// Validates a dynamic value as an exact unsigned 32-bit integer and
        /// returns it as System.UInt32.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint CheckUInt32Value(ScriptDatum value)
        {
            if (TryGetUInt32(value, out var result)) return result;
            Mismatch(CheckedType.UInt32, value);
            return 0;
        }

        /// <summary>
        /// Validates a Number that is already native double storage and returns
        /// it as System.UInt32, without a ScriptDatum round trip.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint CheckUInt32Number(double value)
        {
            if (IsUInt32(value))
            {
                return (uint)value;
            }
            return MismatchUInt32Number(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint MismatchUInt32Number(double value)
        {
            Mismatch(CheckedType.UInt32, ScriptDatum.FromNumber(value));
            return 0;
        }

        /// <summary>
        /// Returns whether a Number is represented exactly by System.UInt32.
        /// Negative zero is excluded because native integer storage cannot
        /// preserve its observable sign.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsUInt32(double number)
        {
            return number >= uint.MinValue &&
                number <= uint.MaxValue &&
                number == System.Math.Truncate(number) &&
                (number != 0d || IsPositiveZero(number));
        }

        /// <summary>Validates and normalizes an exact signed 64-bit integer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckInt64(ScriptDatum value) =>
            ScriptDatum.FromInt64(CheckInt64Value(value));

        /// <summary>Returns an exact signed 64-bit integer from a dynamic value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long CheckInt64Value(ScriptDatum value)
        {
            if (!TryGetInt64(value, out var result)) Mismatch(CheckedType.Int64, value);
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetInt64(ScriptDatum value, out long result)
        {
            switch (value.Kind)
            {
                case ValueKind.Int64:
                    result = value.Int64;
                    return true;
                case ValueKind.UInt64 when value.UInt64 <= long.MaxValue:
                    result = (long)value.UInt64;
                    return true;
                case ValueKind.Number or ValueKind.Int32 when IsInt64(value.Number):
                    result = (long)value.Number;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        /// <summary>Validates a native Number and returns it as System.Int64.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long CheckInt64Number(double value)
        {
            if (IsInt64(value)) return (long)value;
            return MismatchInt64Number(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long MismatchInt64Number(double value)
        {
            Mismatch(CheckedType.Int64, ScriptDatum.FromNumber(value));
            return 0;
        }

        /// <summary>Returns whether a Number can be represented exactly as System.Int64.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsInt64(double number)
        {
            return number >= -9223372036854775808d &&
                number < 9223372036854775808d &&
                number == System.Math.Truncate(number) &&
                (number != 0d || IsPositiveZero(number));
        }

        /// <summary>Validates and normalizes an exact unsigned 64-bit integer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckUInt64(ScriptDatum value) =>
            ScriptDatum.FromUInt64(CheckUInt64Value(value));

        /// <summary>Returns an exact unsigned 64-bit integer from a dynamic value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong CheckUInt64Value(ScriptDatum value)
        {
            if (!TryGetUInt64(value, out var result)) Mismatch(CheckedType.UInt64, value);
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetUInt64(ScriptDatum value, out ulong result)
        {
            switch (value.Kind)
            {
                case ValueKind.UInt64:
                    result = value.UInt64;
                    return true;
                case ValueKind.Int64 when value.Int64 >= 0:
                    result = (ulong)value.Int64;
                    return true;
                case ValueKind.Number or ValueKind.Int32 when IsUInt64(value.Number):
                    result = (ulong)value.Number;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        /// <summary>Validates a native Number and returns it as System.UInt64.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong CheckUInt64Number(double value)
        {
            if (IsUInt64(value)) return (ulong)value;
            return MismatchUInt64Number(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ulong MismatchUInt64Number(double value)
        {
            Mismatch(CheckedType.UInt64, ScriptDatum.FromNumber(value));
            return 0;
        }

        /// <summary>Returns whether a Number can be represented exactly as System.UInt64.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsUInt64(double number)
        {
            return number >= 0d &&
                number < 18446744073709551616d &&
                number == System.Math.Truncate(number) &&
                (number != 0d || IsPositiveZero(number));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsPositiveZero(double number) =>
            System.BitConverter.DoubleToInt64Bits(number) >= 0;

        /// <summary>Validates an exact String value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckString(ScriptDatum value) =>
            value.Kind is ValueKind.String or ValueKind.Null
                ? value
                : Mismatch(CheckedType.String, value);

        /// <summary>Validates an exact Object value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckObject(ScriptDatum value) =>
            value.Kind is ValueKind.Null or ValueKind.NativeObject ||
            value.Kind == ValueKind.Object && value.Reference is ScriptObject
                ? value
                : Mismatch(CheckedType.Object, value);

        /// <summary>Reads a nullable ordinary NativeType argument in a generated adapter.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetNativeReference<T>(ScriptDatum value, ScriptContext context) where T : class
        {
            if (value.Kind == ValueKind.Null) return null;
            if (value.TryGetNative<T>(out var result))
            {
                context.Engine.GetNativeMembers(result);
                return result;
            }
            throw new AuroraRuntimeException($"Type check failed: expected {typeof(T).Name}, actual {ScriptDatum.GetTypeName(value)}.");
        }

        /// <summary>Stores a generated static native reference. Its actual type is checked by the receiving engine.</summary>
        public static ScriptDatum FromNativeExport(IAuroraNativeInstance value, ScriptContext context = null)
        {
            // Static registration and JSON getters have no execution context. Their
            // consumers validate against the selected catalog before exposing members.
            if (context != null) return context.Engine.ToNativeDatum(value);
            return ScriptDatum.FromHostReference(value);
        }

        internal static ScriptDatum CheckNativeReference<T>(ScriptDatum value, ScriptContext context) where T : class
        {
            _ = GetNativeReference<T>(value, context);
            return value;
        }

        internal static void CheckPlainReceiver(object receiver, string name)
        {
            if (receiver == null) ScriptObject.Null.GetPropertyDatum(null, name);
        }

        internal static void CheckPlainIndex(object receiver, int index)
        {
            if (receiver == null) ScriptObject.Null.GetPropertyDatum(null, index.ToString());
        }

        // Avoid inlining the engine cache and catalog lookup into every property and array read.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CheckPlainResult(object instance, ScriptContext context)
        {
            if (instance != null) context.Engine.GetNativeMembers(instance);
        }

        // Check at host and container boundaries. Never walk an entire object graph on entry.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ScriptDatum CheckVisible(ScriptDatum value, ScriptContext context)
        {
            if (value.IsNativeObject && context != null) CheckPlainResult(value.Reference, context);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CheckArguments(ReadOnlySpan<ScriptDatum> arguments, ScriptContext context)
        {
            foreach (ref readonly var argument in arguments)
                if (argument.IsNativeObject)
                {
                    // Argument validation runs before frame entry. An expired context has no engine.
                    context.EnsureActive();
                    context.Engine.GetNativeMembers(argument.Reference);
                }
        }

        /// <summary>
        /// Converts a nullable object-backed callable argument to its native
        /// representation while preserving script null as a CLR null reference.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T GetNullableNativeObject<T>(ScriptDatum value)
            where T : ScriptObject
        {
            if (value.Kind == ValueKind.Null)
            {
                return null;
            }
            if (value.Reference is T result)
            {
                return result;
            }
            throw new AuroraRuntimeException(
                $"Type check failed: expected {typeof(T).Name}, actual {value.Kind.ToString().ToLowerInvariant()}.");
        }

        /// <summary>Validates an exact Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckArray(ScriptDatum value)
        {
            _ = CheckArrayValue(value);
            return value;
        }

        /// <summary>Checks the Array contract and returns the nullable script array.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptArray CheckArrayValue(ScriptDatum value)
        {
            if (value.Kind == ValueKind.Null) return null;
            if (value.Kind == ValueKind.Array && value.Reference is ScriptArray array) return array;
            Mismatch(CheckedType.Array, value);
            return null;
        }

        /// <summary>Validates an exact Int32Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckInt32Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptInt32Array
                ? value
                : Mismatch(CheckedType.Int32Array, value);

        /// <summary>Validates an exact Int8Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckInt8Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptInt8Array
                ? value
                : Mismatch(CheckedType.Int8Array, value);

        /// <summary>Validates an exact Float32Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckFloat32Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptFloat32Array
                ? value
                : Mismatch(CheckedType.Float32Array, value);

        /// <summary>Validates an exact Float64Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckFloat64Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptFloat64Array
                ? value
                : Mismatch(CheckedType.Float64Array, value);

        /// <summary>Validates an exact BooleanArray value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckBooleanArray(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptBooleanArray
                ? value
                : Mismatch(CheckedType.BooleanArray, value);

        /// <summary>Validates an exact UInt8Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckUInt8Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptUInt8Array
                ? value
                : Mismatch(CheckedType.UInt8Array, value);

        /// <summary>Validates an exact Int16Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckInt16Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptInt16Array
                ? value
                : Mismatch(CheckedType.Int16Array, value);

        /// <summary>Validates an exact UInt16Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckUInt16Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptUInt16Array
                ? value
                : Mismatch(CheckedType.UInt16Array, value);

        /// <summary>Validates an exact UInt32Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckUInt32Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptUInt32Array
                ? value
                : Mismatch(CheckedType.UInt32Array, value);

        /// <summary>Validates an exact Int64Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckInt64Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptInt64Array
                ? value
                : Mismatch(CheckedType.Int64Array, value);

        /// <summary>Validates an exact UInt64Array value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckUInt64Array(ScriptDatum value) =>
            value.Kind == ValueKind.Null ||
            value.Reference is ScriptUInt64Array
                ? value
                : Mismatch(CheckedType.UInt64Array, value);

        /// <summary>Validates a nullable native object contract.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckNativeObject<T>(ScriptDatum value) where T : ScriptObject
        {
            _ = GetNullableNativeObject<T>(value);
            return value;
        }

        /// <summary>Validates a nullable callable reference.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckCallable(ScriptDatum value)
        {
            ValidateCallable(value);
            return value;
        }

        // Accessors share ClrBonding with native functions. A tag alone cannot
        // establish callability for a datum supplied by a host.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ClosureFunction ValidateCallable(ScriptDatum value) => value.Kind switch
        {
            ValueKind.Function when value.Reference is ClosureFunction target => target,
            ValueKind.ClrFunction when value.Reference is Interop.ClrMethodBinding => null,
            ValueKind.ClrBonding when value.Reference is BondingFunction => null,
            ValueKind.Null => null,
            _ => throw new AuroraRuntimeException("Type check failed: expected callable.")
        };

        /// <summary>Rejects incompatible script targets before a strong binding is published.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CheckCallableSignature(ScriptDatum value, int count, string types)
        {
            var target = ValidateCallable(value);
            if (target == null) return value;
            var arity = target.DeclaredArity;
            if (!ClosureFunction.AcceptsCount(arity, count, out var fixedCount))
                ThrowArityMismatch(count, arity);
            var actual = target.DeclaredTypes;
            if (actual != null && !ReferenceEquals(types, actual))
                CheckCallableTypes(types.AsSpan(), actual.AsSpan(), fixedCount);
            return value;
        }

        private static void ThrowArityMismatch(int count, int arity) =>
            throw new AuroraRuntimeException($"Callable requires {count} parameters, target accepts " +
                (arity < 0 ? $"at least {~arity}." : $"{arity}."));

        // The return slot comes first. Empty slots are dynamic. Comparing spans
        // avoids allocating split strings or parameter arrays on a binding.
        private static void CheckCallableTypes(ReadOnlySpan<char> expected, ReadOnlySpan<char> actual, int fixedCount)
        {
            for (var i = 0; i <= fixedCount; i++)
            {
                var left = ReadSlot(ref expected);
                var right = ReadSlot(ref actual);
                if (left.IsEmpty || right.IsEmpty || left.SequenceEqual(right)) continue;
                var slot = i == 0 ? "return type" : $"parameter {i}";
                throw new AuroraRuntimeException($"Callable {slot} mismatch: expected '{left}', actual '{right}'.");
            }

            static ReadOnlySpan<char> ReadSlot(ref ReadOnlySpan<char> list)
            {
                var end = list.IndexOf('\0');
                if (end < 0) end = list.Length;
                var slot = list[..end];
                list = end == list.Length ? default : list[(end + 1)..];
                return slot;
            }
        }

        /// <summary>Validates the exact arity of a strong callable invocation.</summary>
        public static void CheckArgumentCount(int actual, int expected)
        {
            if (actual != expected)
                throw new AuroraRuntimeException($"Callable requires {expected} arguments, actual {actual}.");
        }

        /// <summary>Extracts a checked String value while preserving null.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string GetStringValue(ScriptDatum value) => value.Kind == ValueKind.Null ? null : value.StringText;

        /// <summary>Wraps a native string while preserving null.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum FromNullableString(string value) => value == null ? ScriptDatum.Null : ScriptDatum.FromString(value);

        /// <summary>Formats a nullable native string for script concatenation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string FormatString(string value) => value ?? "null";

        /// <summary>Rejects null before calling a native string member.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string RequireStringReceiver(string value) => value ??
            throw new AuroraRuntimeException("Cannot access a member of null.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ScriptDatum Mismatch(
            CheckedType expected,
            ScriptDatum actual)
        {
            throw new AuroraRuntimeException(
                "Type check failed: expected " +
                (expected is CheckedType.Float32 or CheckedType.Float64 or CheckedType.Int8 or CheckedType.UInt8 or CheckedType.Int16 or CheckedType.UInt16 or
                    CheckedType.Int32 or CheckedType.UInt32 or CheckedType.Int64 or CheckedType.UInt64
                    ? expected.ToString().ToLowerInvariant() : expected.ToString()) +
                ", actual " + ScriptDatum.GetTypeName(actual) + ".");
        }
    }
}
