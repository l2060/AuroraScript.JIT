using AuroraScript.Hosting;
using System;
using System.Globalization;

namespace AuroraScript.Runtime.Types
{
    public sealed partial class NumberValue
    {
        /// <summary>The Number NaN constant.</summary>
        [Export("NaN")]
        public static readonly double NotANumber = double.NaN;

        /// <summary>The positive infinity Number constant.</summary>
        [Export("POSITIVE_INFINITY")]
        public static readonly double PositiveInfinity = double.PositiveInfinity;

        /// <summary>The negative infinity Number constant.</summary>
        [Export("NEGATIVE_INFINITY")]
        public static readonly double NegativeInfinity = double.NegativeInfinity;

        /// <summary>Primitive constructor and Number.valueOf for proven numeric arguments.</summary>
        [Export("valueOf", DynamicAdapter = nameof(CREATE))]
        public static double CreateCore(double value = double.NaN) => value;

        /// <summary>Parses a Number using invariant floating-point syntax.</summary>
        [Export("parseFloat", DynamicAdapter = nameof(PARSE_FLOAT))]
        public static double ParseFloatCore(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number
                : double.NaN;

        /// <summary>Parses and truncates a Number using invariant floating-point syntax.</summary>
        public static double ParseIntegerCore(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? Math.Truncate(number)
                : double.NaN;

        /// <summary>Preserves a wide integer before falling back to floating-point truncation.</summary>
        [Export("parseInt", DynamicAdapter = nameof(PARSE_INTEGER))]
        public static ScriptDatum ParseIntegerDatum(string value) => TryParseWideInteger(value, out var result)
            ? result : ScriptDatum.FromNumber(ParseIntegerCore(value));

        /// <summary>Tests the numeric tag without performing any implicit conversion.</summary>
        [Export("isNumeric")]
        public static bool IsNumericCore(ScriptDatum value) => value.IsNumeric;

        /// <summary>Returns whether a Number is NaN.</summary>
        [Export("isNaN", DynamicAdapter = nameof(IS_NAN))]
        public static bool IsNaNCore(double value) => double.IsNaN(value);

        /// <summary>Returns whether a Number is integral.</summary>
        public static bool IsIntegerCore(double value) => double.IsInteger(value);

        /// <summary>Returns whether a Number is positive or negative infinity.</summary>
        [Export("isInfinity", DynamicAdapter = nameof(IS_INFINITY))]
        public static bool IsInfinityCore(double value) => double.IsInfinity(value);

        private static void CREATE(
            ScriptContext context,
            ScriptObject thisObject,
            Span<ScriptDatum> arguments,
            ref ScriptDatum result)
        {
            if (!arguments.IsEmpty && arguments[0].IsNumeric)
            {
                result = arguments[0];
                return;
            }
            if (!arguments.IsEmpty && arguments[0].Kind == ValueKind.String &&
                TryParseWideInteger(arguments[0].StringText, out result)) return;
            ScriptDatum.WriteAsNumber(
                ref result,
                arguments.TryGetNumber(0, out var number) ? number : double.NaN);
        }

        private static bool TryParseWideInteger(string text, out ScriptDatum result)
        {
            result = default;
            if (text == null || text.Length < 16) return false;
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed))
            {
                if (signed is >= -TypeCheckOps.MaxSafeInteger and <= TypeCheckOps.MaxSafeInteger) return false;
                result = ScriptDatum.FromInt64(signed);
                return true;
            }
            if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned)) return false;
            result = ScriptDatum.FromUInt64(unsigned);
            return true;
        }

        private static void PARSE_FLOAT(
            ScriptContext context,
            ScriptObject thisObject,
            Span<ScriptDatum> arguments,
            ref ScriptDatum result)
        {
            if (arguments.TryGetNumber(0, out var number))
            {
                ScriptDatum.WriteAsNumber(ref result, number);
            }
            else if (arguments.TryGetString(0, out var text))
            {
                ScriptDatum.WriteAsNumber(ref result, ParseFloatCore(text));
            }
            else
            {
                ScriptDatum.WriteAsNumber(ref result, double.NaN);
            }
        }

        private static void PARSE_INTEGER(
            ScriptContext context,
            ScriptObject thisObject,
            Span<ScriptDatum> arguments,
            ref ScriptDatum result)
        {
            if (!arguments.IsEmpty && arguments[0].Kind is ValueKind.Int32 or ValueKind.Int64 or ValueKind.UInt64)
                result = arguments[0];
            else if (!arguments.IsEmpty && arguments[0].Kind == ValueKind.String)
                result = ParseIntegerDatum(arguments[0].StringText);
            else if (arguments.TryGetInteger(0, out var number))
                ScriptDatum.WriteAsNumber(ref result, number);
            else
            {
                ScriptDatum.WriteAsNumber(ref result, double.NaN);
            }
        }

        private static void IS_NAN(
            ScriptContext context,
            ScriptObject thisObject,
            Span<ScriptDatum> arguments,
            ref ScriptDatum result)
        {
            ScriptDatum.WriteAsBoolean(
                ref result,
                arguments.TryGetStrictNumber(0, out var number) && IsNaNCore(number));
        }

        /// <summary>Tests integrality without converting 64-bit values to double.</summary>
        [Export("isInteger", DynamicAdapter = nameof(IS_INTEGER))]
        public static bool IsIntegerDatum(ScriptDatum value) =>
            value.IsNumberStorage ? double.IsInteger(value.Number) : value.Kind is ValueKind.Int64 or ValueKind.UInt64;

        private static void IS_INTEGER(
            ScriptContext context,
            ScriptObject thisObject,
            Span<ScriptDatum> arguments,
            ref ScriptDatum result)
        {
            ScriptDatum.WriteAsBoolean(
                ref result,
                arguments.Length != 0 && IsIntegerDatum(arguments[0]));
        }

        private static void IS_INFINITY(
            ScriptContext context,
            ScriptObject thisObject,
            Span<ScriptDatum> arguments,
            ref ScriptDatum result)
        {
            ScriptDatum.WriteAsBoolean(
                ref result,
                arguments.TryGetStrictNumber(0, out var number) && IsInfinityCore(number));
        }
    }
}
