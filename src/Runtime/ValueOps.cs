using AuroraScript.Runtime.Types;
using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// Defines the dynamic value semantics used at typed-CIL boundaries.
    /// Statically proven numeric and Boolean operations are emitted directly and
    /// do not call this class.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class ValueOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryToArithmeticNumber(ScriptDatum value, out double number)
        {
            if (value.Kind == ValueKind.Null)
            {
                number = 0d;
                return true;
            }

            return ScriptDatum.TryToNumber(value, out number);
        }

        /// <summary>Converts an arithmetic operand to a native number, returning NaN on failure.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ToArithmeticNumber(ScriptDatum value)
        {
            return TryToArithmeticNumber(value, out var number) ? number : double.NaN;
        }

        /// <summary>Tries the comparison/equality numeric coercion used by the language.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryToNumber(ScriptDatum value, out double number)
        {
            return ScriptDatum.TryToNumber(value, out number);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsTruthyNumber(double value)
        {
            return value != 0d && !double.IsNaN(value);
        }

        /// <summary>Converts a native script number to its truthiness.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ToBoolean(double value)
        {
            return IsTruthyNumber(value);
        }

        /// <summary>Converts a dynamic value to its script truthiness.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ToBoolean(ScriptDatum value)
        {
            return ScriptDatum.IsTrue(value);
        }

        /// <summary>Converts an object value to its script truthiness.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ToBoolean(ScriptObject value)
        {
            return value != null && value.IsTrue();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static string ToStringForConcat(ScriptDatum value)
        {
            return value.Kind switch
            {
                ValueKind.Null => "null",
                ValueKind.Boolean => value.Boolean.ToString(),
                ValueKind.Number or ValueKind.Int32 => value.Number.ToString(),
                ValueKind.Int64 => value.Int64.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ValueKind.UInt64 => value.UInt64.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ValueKind.String => value.StringText,
                ValueKind.NativeObject => ScriptDatum.GetTypeName(value),
                _ => value.Reference?.ToString() ?? "null",
            };
        }

        /// <summary>Implements dynamic addition and string concatenation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Add(ScriptDatum left, ScriptDatum right)
        {
            if (left.IsNumberStorage && right.IsNumberStorage)
            {
                return ScriptDatum.FromNumber(left.Number + right.Number);
            }

            return AddSlow(left, right);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptDatum AddSlow(ScriptDatum left, ScriptDatum right)
        {
            if (right.IsDouble && left.IsNumeric)
                return ScriptDatum.FromNumber(AddToNumberRight(left, right.Number));
            if (left.IsDouble && right.IsNumeric)
                return ScriptDatum.FromNumber(AddToNumberLeft(left.Number, right));
            PromoteInteger(ref left, ref right);
            if (left.Kind == ValueKind.String || right.Kind == ValueKind.String)
            {
                return ScriptDatum.FromString(string.Concat(ToStringForConcat(left), ToStringForConcat(right)));
            }

            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(unchecked(left.Int64 + right.Int64));
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(unchecked(left.UInt64 + right.UInt64));
            }

            if (TryToArithmeticNumber(left, out var leftNumber) &&
                TryToArithmeticNumber(right, out var rightNumber))
            {
                return ScriptDatum.FromNumber(leftNumber + rightNumber);
            }

            return ScriptDatum.FromString(string.Concat(ToStringForConcat(left), ToStringForConcat(right)));
        }

        /// <summary>Computes the truthiness of a dynamic addition result.</summary>
        /// <remarks>Arithmetic/bitwise Boolean entry points remain for previously generated assemblies.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool AddBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(Add(left, right));
        }

        /// <summary>
        /// Adds a native number to a dynamic right operand and coerces the sum,
        /// equivalent to <c>ToArithmeticNumber(Add(left, right))</c>. Only a
        /// string right operand can turn the addition into a concatenation, so
        /// the number kind is checked before taking the native path.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double AddToNumberLeft(double left, ScriptDatum right)
        {
            if (right.IsNumberStorage) return left + right.Number;
            if (right.Kind == ValueKind.Int64) return left + right.Int64;
            if (right.Kind == ValueKind.UInt64) return left + right.UInt64;
            return ToArithmeticNumber(Add(ScriptDatum.FromNumber(left), right));
        }

        /// <summary>
        /// Adds a dynamic left operand to a native number and coerces the sum,
        /// equivalent to <c>ToArithmeticNumber(Add(left, right))</c>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double AddToNumberRight(ScriptDatum left, double right)
        {
            if (left.IsNumberStorage) return left.Number + right;
            if (left.Kind == ValueKind.Int64) return left.Int64 + right;
            if (left.Kind == ValueKind.UInt64) return left.UInt64 + right;
            return ToArithmeticNumber(Add(left, ScriptDatum.FromNumber(right)));
        }

        /// <summary>Concatenates a dynamic value with a literal suffix.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum AddStringRight(ScriptDatum left, string right)
        {
            return ScriptDatum.FromString(ConcatStringRight(left, right));
        }

        /// <summary>Concatenates a literal prefix with a dynamic value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum AddStringLeft(string left, ScriptDatum right)
        {
            return ScriptDatum.FromString(ConcatStringLeft(left, right));
        }

        /// <summary>Concatenates without packing the resulting string into a datum.</summary>
        public static string ConcatStringRight(ScriptDatum left, string right)
            => string.Concat(ToStringForConcat(left), right);

        /// <summary>Concatenates without packing the resulting string into a datum.</summary>
        public static string ConcatStringLeft(string left, ScriptDatum right)
            => string.Concat(left, ToStringForConcat(right));

        /// <summary>Concatenates two dynamic values separated by a literal.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum AddStringMiddle(ScriptDatum left, string middle, ScriptDatum right)
        {
            return ScriptDatum.FromString(ConcatStringMiddle(left, middle, right));
        }

        /// <summary>Concatenates a literal separator without packing the result into a datum.</summary>
        public static string ConcatStringMiddle(ScriptDatum left, string middle, ScriptDatum right)
            => string.Concat(ToStringForConcat(left), middle, ToStringForConcat(right));

        /// <summary>Returns a string length without requiring a null check in generated CIL.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetStringLength(string value)
        {
            return value?.Length ?? 0;
        }

        /// <summary>
        /// Converts the upper bound of an ascending counted loop into the
        /// integer limit that answers <c>counter &lt; bound</c> identically.
        /// Rounding up keeps a fractional bound inclusive of its floor, and
        /// NaN keeps the loop from running at all just like the double
        /// comparison it replaces.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ToAscendingLoopBound(double value)
        {
            if (double.IsNaN(value)) return long.MinValue;
            if (value >= 9223372036854775808d) return long.MaxValue;
            if (value <= -9223372036854775808d) return long.MinValue;
            return (long)Math.Ceiling(value);
        }

        // Int32 has a double payload but retains integer arithmetic next to an exact 64-bit operand.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PromoteInteger(ref ScriptDatum left, ref ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int32)
            {
                if (right.Kind == ValueKind.Int64) left = ScriptDatum.FromInt64((int)left.Number);
                else if (right.Kind == ValueKind.UInt64) left = ScriptDatum.FromUInt64(unchecked((ulong)(int)left.Number));
            }
            else if (right.Kind == ValueKind.Int32)
            {
                if (left.Kind == ValueKind.Int64) right = ScriptDatum.FromInt64((int)right.Number);
                else if (left.Kind == ValueKind.UInt64) right = ScriptDatum.FromUInt64(unchecked((ulong)(int)right.Number));
            }
        }

        /// <summary>Implements dynamic subtraction.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Subtract(ScriptDatum left, ScriptDatum right)
        {
            PromoteInteger(ref left, ref right);
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(unchecked(left.Int64 - right.Int64));
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(unchecked(left.UInt64 - right.UInt64));
            }
            return ScriptDatum.FromNumber(
                TryToArithmeticNumber(left, out var leftNumber) &&
                TryToArithmeticNumber(right, out var rightNumber)
                    ? leftNumber - rightNumber
                    : double.NaN);
        }

        /// <summary>Computes the truthiness of a dynamic subtraction result.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SubtractBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(Subtract(left, right));
        }

        /// <summary>Implements dynamic multiplication.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Multiply(ScriptDatum left, ScriptDatum right)
        {
            PromoteInteger(ref left, ref right);
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(unchecked(left.Int64 * right.Int64));
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(unchecked(left.UInt64 * right.UInt64));
            }
            return ScriptDatum.FromNumber(
                TryToArithmeticNumber(left, out var leftNumber) &&
                TryToArithmeticNumber(right, out var rightNumber)
                    ? leftNumber * rightNumber
                    : double.NaN);
        }

        /// <summary>Computes the truthiness of a dynamic multiplication result.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MultiplyBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(Multiply(left, right));
        }

        /// <summary>Implements dynamic division.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Divide(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(DivideInt64(left.Int64, right.Int64));
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(DivideUInt64(left.UInt64, right.UInt64));
            }
            return ScriptDatum.FromNumber(
                TryToArithmeticNumber(left, out var leftNumber) &&
                TryToArithmeticNumber(right, out var rightNumber)
                    ? leftNumber / rightNumber
                    : double.NaN);
        }

        /// <summary>Computes the truthiness of a dynamic division result.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool DivideBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(Divide(left, right));
        }

        /// <summary>Implements dynamic remainder.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Modulo(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(ModuloInt64(left.Int64, right.Int64));
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(ModuloUInt64(left.UInt64, right.UInt64));
            }
            return ScriptDatum.FromNumber(
                TryToArithmeticNumber(left, out var leftNumber) &&
                TryToArithmeticNumber(right, out var rightNumber)
                    ? leftNumber % rightNumber
                    : double.NaN);
        }

        /// <summary>
        /// Implements remainder for values already proven to be exact signed
        /// 32-bit integers. An integer slot cannot hold the negative zero or
        /// NaN that the Number path would produce, so a zero divisor is an
        /// error and <c>MinValue % -1</c> answers zero instead of overflowing.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ModuloInt32(int left, int right)
        {
            if (right == 0) return ZeroDivisor();
            return right == -1 ? 0 : left % right;
        }

        /// <summary>
        /// Implements remainder for values already proven to be exact unsigned
        /// 32-bit integers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ModuloUInt32(uint left, uint right)
        {
            if (right == 0) return unchecked((uint)ZeroDivisor());
            return left % right;
        }

        /// <summary>Implements fixed-width signed 64-bit division.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long DivideInt64(long left, long right)
        {
            if (right == 0) return ZeroInt64Divisor("division");
            return left == long.MinValue && right == -1 ? long.MinValue : left / right;
        }

        /// <summary>Implements fixed-width unsigned 64-bit division.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong DivideUInt64(ulong left, ulong right)
        {
            if (right == 0) return unchecked((ulong)ZeroInt64Divisor("division"));
            return left / right;
        }

        /// <summary>Implements fixed-width signed 64-bit remainder.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ModuloInt64(long left, long right)
        {
            if (right == 0) return ZeroInt64Divisor("remainder");
            return right == -1 ? 0 : left % right;
        }

        /// <summary>Implements fixed-width unsigned 64-bit remainder.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ModuloUInt64(ulong left, ulong right)
        {
            if (right == 0) return unchecked((ulong)ZeroInt64Divisor("remainder"));
            return left % right;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ZeroInt64Divisor(string operation)
        {
            throw new AuroraRuntimeException("Integer " + operation + " by zero.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ZeroDivisor()
        {
            throw new AuroraRuntimeException(
                "Integer remainder by zero. Use a Number operand to get NaN.");
        }

        /// <summary>Computes the truthiness of a dynamic remainder result.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ModuloBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(Modulo(left, right));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsNull(ScriptDatum value) => value.Kind == ValueKind.Null;

        /// <summary>Implements script equality.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool EqualBoolean(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == right.Kind)
            {
                switch (left.Kind)
                {
                    case ValueKind.Null:
                        return true;
                    case ValueKind.Boolean:
                        return left.Boolean == right.Boolean;
                    case ValueKind.Number or ValueKind.Int32:
                        return left.Number == right.Number;
                    case ValueKind.Int64:
                        return left.Int64 == right.Int64;
                    case ValueKind.UInt64:
                        return left.UInt64 == right.UInt64;
                    case ValueKind.String:
                        return string.Equals(left.StringText, right.StringText, StringComparison.Ordinal);
                    case ValueKind.NativeObject:
                        return ReferenceEquals(left.Reference, right.Reference);
                    default:
                        var leftObject = left.Reference as ScriptObject;
                        var rightObject = right.Reference as ScriptObject;
                        return ReferenceEquals(leftObject, rightObject) ||
                            (leftObject != null && leftObject.HasValueEquality && leftObject.ValueEquals(rightObject));
                }
            }

            if (TryCompareInteger64(left, right, out var comparison))
            {
                return comparison == 0;
            }

            return ScriptDatum.TryToNumber(left, out var leftNumber) &&
                ScriptDatum.TryToNumber(right, out var rightNumber) &&
                leftNumber == rightNumber;
        }

        /// <summary>Compares values without conversions between script types.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool StrictEqualBoolean(ScriptDatum left, ScriptDatum right)
        {
            if ((left.Kind & ValueKind.Object) != 0)
                return left.Kind == right.Kind && ReferenceEquals(left.Reference, right.Reference);
            return (left.Kind == right.Kind || left.IsNumeric && right.IsNumeric) && EqualBoolean(left, right);
        }

        /// <summary>Implements script equality and returns a dynamic Boolean.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Equal(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.FromBoolean(EqualBoolean(left, right));
        }

        /// <summary>Implements script inequality.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool NotEqualBoolean(ScriptDatum left, ScriptDatum right)
        {
            return !EqualBoolean(left, right);
        }

        /// <summary>Implements script inequality and returns a dynamic Boolean.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum NotEqual(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.FromBoolean(!EqualBoolean(left, right));
        }

        /// <summary>Implements dynamic less-than comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool LessBoolean(ScriptDatum left, ScriptDatum right)
        {
            if (TryCompareInteger64(left, right, out var comparison))
            {
                return comparison < 0;
            }
            return ScriptDatum.TryToNumber(left, out var leftNumber) &&
                ScriptDatum.TryToNumber(right, out var rightNumber) &&
                leftNumber < rightNumber;
        }

        /// <summary>Implements dynamic less-than comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Less(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.FromBoolean(LessBoolean(left, right));
        }

        /// <summary>Implements dynamic less-than-or-equal comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool LessEqualBoolean(ScriptDatum left, ScriptDatum right)
        {
            if (TryCompareInteger64(left, right, out var comparison))
            {
                return comparison <= 0;
            }
            return ScriptDatum.TryToNumber(left, out var leftNumber) &&
                ScriptDatum.TryToNumber(right, out var rightNumber) &&
                leftNumber <= rightNumber;
        }

        /// <summary>Implements dynamic less-than-or-equal comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum LessEqual(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.FromBoolean(LessEqualBoolean(left, right));
        }

        /// <summary>Implements dynamic greater-than comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool GreaterBoolean(ScriptDatum left, ScriptDatum right)
        {
            if (TryCompareInteger64(left, right, out var comparison))
            {
                return comparison > 0;
            }
            return ScriptDatum.TryToNumber(left, out var leftNumber) &&
                ScriptDatum.TryToNumber(right, out var rightNumber) &&
                leftNumber > rightNumber;
        }

        /// <summary>Implements dynamic greater-than comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Greater(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.FromBoolean(GreaterBoolean(left, right));
        }

        /// <summary>Implements dynamic greater-than-or-equal comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool GreaterEqualBoolean(ScriptDatum left, ScriptDatum right)
        {
            if (TryCompareInteger64(left, right, out var comparison))
            {
                return comparison >= 0;
            }
            return ScriptDatum.TryToNumber(left, out var leftNumber) &&
                ScriptDatum.TryToNumber(right, out var rightNumber) &&
                leftNumber >= rightNumber;
        }

        /// <summary>Implements dynamic greater-than-or-equal comparison.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GreaterEqual(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.FromBoolean(GreaterEqualBoolean(left, right));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryCompareInteger64(ScriptDatum left, ScriptDatum right, out double comparison)
        {
            // The result is an ordering sign, or NaN for unordered comparisons.
            // Only the sign is represented as a double, never the integer operand.
            switch (left.Kind, right.Kind)
            {
                case (ValueKind.Int64, ValueKind.Int64):
                    comparison = left.Int64.CompareTo(right.Int64);
                    return true;
                case (ValueKind.UInt64, ValueKind.UInt64):
                    comparison = left.UInt64.CompareTo(right.UInt64);
                    return true;
                case (ValueKind.Int64, ValueKind.UInt64):
                    comparison = left.Int64 < 0 ? -1 : ((ulong)left.Int64).CompareTo(right.UInt64);
                    return true;
                case (ValueKind.UInt64, ValueKind.Int64):
                    comparison = right.Int64 < 0 ? 1 : left.UInt64.CompareTo((ulong)right.Int64);
                    return true;
                case (ValueKind.Int64, ValueKind.Number or ValueKind.Int32):
                    comparison = CompareInt64Number(left.Int64, right.Number);
                    return true;
                case (ValueKind.UInt64, ValueKind.Number or ValueKind.Int32):
                    comparison = CompareUInt64Number(left.UInt64, right.Number);
                    return true;
                case (ValueKind.Number or ValueKind.Int32, ValueKind.Int64):
                    comparison = -CompareInt64Number(right.Int64, left.Number);
                    return true;
                case (ValueKind.Number or ValueKind.Int32, ValueKind.UInt64):
                    comparison = -CompareUInt64Number(right.UInt64, left.Number);
                    return true;
                default:
                    comparison = 0;
                    return false;
            }
        }

        /// <summary>Projects a stable comparison operand onto the Number lattice in the required direction.</summary>
        public static double GetComparisonBound(ScriptDatum value, bool roundUp)
        {
            if (value.IsNumberStorage) return value.Number;
            if (!TryToNumber(value, out var bound)) return double.NaN;
            // For x < n and x >= n use the least double >= n. For x <= n
            // and x > n use the greatest double <= n. Never round equality.
            if (value.Kind is ValueKind.Int64 or ValueKind.UInt64)
            {
                var delta = CompareDatumNumber(value, bound);
                if (roundUp && delta > 0) return Math.BitIncrement(bound);
                if (!roundUp && delta < 0) return Math.BitDecrement(bound);
            }
            return bound;
        }

        /// <summary>Compares a dynamic operand with a native Number, preserving exact integers.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double CompareDatumNumber(ScriptDatum value, double number)
        {
            if (value.Kind == ValueKind.Int64) return CompareInt64Number(value.Int64, number);
            if (value.Kind == ValueKind.UInt64) return CompareUInt64Number(value.UInt64, number);
            if (!TryToNumber(value, out var left)) return double.NaN;
            // Only the sign is observed. Equal infinities must not produce NaN.
            return left == number ? 0d : left - number;
        }

        /// <summary>Compares an exact signed integer to a Number, including Int64.MinValue.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double CompareInt64Number(long integer, double number) => integer < 0
            ? -CompareUInt64Number(unchecked((ulong)-integer), -number)
            : CompareUInt64Number((ulong)integer, number);

        /// <summary>Compares without rounding the integer or casting an out-of-range Number.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double CompareUInt64Number(ulong integer, double number)
        {
            if (double.IsNaN(number)) return double.NaN;
            if (number < 0) return 1;
            if (number >= 18446744073709551616d) return -1; // 2^64
            var whole = (ulong)number;
            if (integer != whole) return integer < whole ? -1 : 1;
            return double.IsInteger(number) ? 0 : -1;
        }

        /// <summary>Truncates a Number and keeps its low 32 bits for bitwise operations and integer arrays.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ToInt32Bits(double value)
        {
            // Direct double-to-int conversions saturate on some runtimes.
            if (Math.Abs(value) < 9223372036854775808d) return unchecked((int)(long)value);
            return double.IsFinite(value) ? unchecked((int)(long)(value % 4294967296d)) : 0;
        }

        /// <summary>Implements 32-bit dynamic bitwise AND.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum BitwiseAnd(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(left.Int64 & right.Int64);
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(left.UInt64 & right.UInt64);
            }
            if (TryToBitwiseNumber(left, out var leftNumber) &&
                TryToBitwiseNumber(right, out var rightNumber))
            {
                return ScriptDatum.FromNumber(
                    ToInt32Bits(leftNumber) &
                    ToInt32Bits(rightNumber));
            }

            return left.Kind == ValueKind.Null || right.Kind == ValueKind.Null
                ? ScriptDatum.FromNumber(0d)
                : ScriptDatum.NaN;
        }

        /// <summary>Computes the truthiness of 32-bit dynamic bitwise AND.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool BitwiseAndBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(BitwiseAnd(left, right));
        }

        /// <summary>Implements 32-bit dynamic bitwise OR.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum BitwiseOr(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(left.Int64 | right.Int64);
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(left.UInt64 | right.UInt64);
            }
            if (TryToBitwiseNumber(left, out var leftNumber) &&
                TryToBitwiseNumber(right, out var rightNumber))
            {
                return ScriptDatum.FromNumber(
                    ToInt32Bits(leftNumber) |
                    ToInt32Bits(rightNumber));
            }

            return left.Kind == ValueKind.Null ? right : ScriptDatum.NaN;
        }

        /// <summary>Computes the truthiness of 32-bit dynamic bitwise OR.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool BitwiseOrBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(BitwiseOr(left, right));
        }

        /// <summary>Implements 32-bit dynamic bitwise XOR.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum BitwiseXor(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(left.Int64 ^ right.Int64);
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(left.UInt64 ^ right.UInt64);
            }
            return TryToBitwiseNumber(left, out var leftNumber) &&
                TryToBitwiseNumber(right, out var rightNumber)
                ? ScriptDatum.FromNumber(
                    ToInt32Bits(leftNumber) ^
                    ToInt32Bits(rightNumber))
                : ScriptDatum.NaN;
        }

        /// <summary>Computes the truthiness of 32-bit dynamic bitwise XOR.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool BitwiseXorBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(BitwiseXor(left, right));
        }

        /// <summary>Implements 32-bit left shift.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum LeftShift(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(left.Int64 << (int)right.Int64);
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(left.UInt64 << (int)right.UInt64);
            }
            return TryToBitwiseNumber(left, out var leftNumber) &&
                TryToBitwiseNumber(right, out var rightNumber)
                ? ScriptDatum.FromNumber(ToInt32Bits(leftNumber) << ToInt32Bits(rightNumber))
                : ScriptDatum.NaN;
        }

        /// <summary>Computes the truthiness of a 32-bit left shift.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool LeftShiftBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(LeftShift(left, right));
        }

        /// <summary>Implements signed 32-bit right shift.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum RightShift(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(left.Int64 >> (int)right.Int64);
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(left.UInt64 >> (int)right.UInt64);
            }
            return TryToBitwiseNumber(left, out var leftNumber) &&
                TryToBitwiseNumber(right, out var rightNumber)
                ? ScriptDatum.FromNumber(ToInt32Bits(leftNumber) >> ToInt32Bits(rightNumber))
                : ScriptDatum.NaN;
        }

        /// <summary>Computes the truthiness of a signed 32-bit right shift.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RightShiftBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(RightShift(left, right));
        }

        /// <summary>Implements unsigned 32-bit right shift.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum UnsignedRightShift(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind == ValueKind.Int64 && right.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromUInt64(
                    unchecked((ulong)left.Int64) >> (int)right.Int64);
            }
            if (left.Kind == ValueKind.UInt64 && right.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(left.UInt64 >> (int)right.UInt64);
            }
            return TryToBitwiseNumber(left, out var leftNumber) &&
                TryToBitwiseNumber(right, out var rightNumber)
                ? ScriptDatum.FromNumber(
                    unchecked((uint)ToInt32Bits(leftNumber)) >> ToInt32Bits(rightNumber))
                : ScriptDatum.NaN;
        }

        /// <summary>Computes the truthiness of an unsigned 32-bit right shift.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool UnsignedRightShiftBoolean(ScriptDatum left, ScriptDatum right)
        {
            return ScriptDatum.IsTrue(UnsignedRightShift(left, right));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryToBitwiseNumber(ScriptDatum value, out double number)
        {
            switch (value.Kind)
            {
                case ValueKind.Number or ValueKind.Int32:
                    number = value.Number;
                    return true;
                case ValueKind.Int64:
                    number = value.Int64;
                    return true;
                case ValueKind.UInt64:
                    number = value.UInt64;
                    return true;
                default:
                    number = 0d;
                    return false;
            }
        }

        /// <summary>Implements logical negation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Not(ScriptDatum value)
        {
            return ScriptDatum.FromBoolean(!ToBoolean(value));
        }

        /// <summary>Implements numeric negation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Negate(ScriptDatum value)
        {
            if (value.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(unchecked(-value.Int64));
            }
            if (value.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(unchecked(0UL - value.UInt64));
            }
            return ScriptDatum.FromNumber(TryToArithmeticNumber(value, out var number) ? -number : double.NaN);
        }

        /// <summary>Implements 32-bit bitwise negation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum BitwiseNot(ScriptDatum value)
        {
            if (value.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(~value.Int64);
            }
            if (value.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(~value.UInt64);
            }
            if (value.IsNumberStorage) return ScriptDatum.FromNumber(~ToInt32Bits(value.Number));
            return ScriptDatum.TryToInteger(value, out var number)
                ? ScriptDatum.FromNumber(~(int)number)
                : ScriptDatum.NaN;
        }

        /// <summary>Applies script increment/decrement numeric coercion.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum ChangeByOne(ScriptDatum value, double delta)
        {
            if (value.Kind == ValueKind.Int64)
            {
                return ScriptDatum.FromInt64(unchecked(value.Int64 + (long)delta));
            }
            if (value.Kind == ValueKind.UInt64)
            {
                return ScriptDatum.FromUInt64(unchecked(value.UInt64 + (ulong)(long)delta));
            }
            return ScriptDatum.FromNumber(
                ScriptDatum.TryToNumber(value, out var number)
                    ? number + delta
                    : double.NaN);
        }

        /// <summary>Returns the script type name for a dynamic value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum TypeOf(ScriptDatum value)
        {
            return ScriptDatum.TypeOf(value);
        }
    }
}
