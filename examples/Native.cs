using AuroraScript;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;
using System;
using System.Globalization;

namespace Examples
{
    [ScriptDoc("Straight-alpha RGBA channels in [0, 255]. Packed values use 0xRRGGBBAA.")]
    [NativeType("Color")]
    public sealed partial class ColorSupport : INativeTypedDocument, ISpanFormattable
    {
        [Export("RED_RGBA")] public const uint RedRgba = 0xFF0000FF;
        [Export("GREEN_RGBA")] public const uint GreenRgba = 0x00FF00FF;
        [Export("BLUE_RGBA")] public const uint BlueRgba = 0x0000FFFF;
        [Export("BLACK_RGBA")] public const uint BlackRgba = 0x000000FF;
        [Export("WHITE_RGBA")] public const uint WhiteRgba = 0xFFFFFFFF;
        [Export("TRANSPARENT_RGBA")] public const uint TransparentRgba = 0x00000000;
        [Export("YELLOW_RGBA")] public const uint YellowRgba = 0xFFFF00FF;
        [Export("CYAN_RGBA")] public const uint CyanRgba = 0x00FFFFFF;
        [Export("MAGENTA_RGBA")] public const uint MagentaRgba = 0xFF00FFFF;

        [Export("RED")] public static readonly ColorSupport Red = Shared(RedRgba);
        [Export("GREEN")] public static readonly ColorSupport Green = Shared(GreenRgba);
        [Export("BLUE")] public static readonly ColorSupport Blue = Shared(BlueRgba);
        [Export("BLACK")] public static readonly ColorSupport Black = Shared(BlackRgba);
        [Export("WHITE")] public static readonly ColorSupport White = Shared(WhiteRgba);
        [Export("TRANSPARENT")] public static readonly ColorSupport Transparent = Shared(TransparentRgba);
        [Export("YELLOW")] public static readonly ColorSupport Yellow = Shared(YellowRgba);
        [Export("CYAN")] public static readonly ColorSupport Cyan = Shared(CyanRgba);
        [Export("MAGENTA")] public static readonly ColorSupport Magenta = Shared(MagentaRgba);
        [Export("FORMAT")] public const string Format = "RGBA";

        private static ColorSupport Shared(uint rgba)
        {
            var color = FromRgba(rgba);
            color._shared = true;
            return color;
        }

        // Constants share one instance. Both typed and dynamic writes use these setters.
        private bool _shared;
        public byte R { [Export("r", IsGetter = true, Enumerable = true)] get; private set; }
        public byte G { [Export("g", IsGetter = true, Enumerable = true)] get; private set; }
        public byte B { [Export("b", IsGetter = true, Enumerable = true)] get; private set; }
        public byte A { [Export("a", IsGetter = true, Enumerable = true)] get; private set; } = byte.MaxValue;

        [Export("r", IsSetter = true, Enumerable = true)] public void SetR(byte value) { EnsureMutable(); R = value; }
        [Export("g", IsSetter = true, Enumerable = true)] public void SetG(byte value) { EnsureMutable(); G = value; }
        [Export("b", IsSetter = true, Enumerable = true)] public void SetB(byte value) { EnsureMutable(); B = value; }
        [Export("a", IsSetter = true, Enumerable = true)] public void SetA(byte value) { EnsureMutable(); A = value; }

        private void EnsureMutable()
        {
            if (_shared) throw new AuroraRuntimeException("Shared colors are read-only. Clone the color before editing it.");
        }

        [ScriptDoc("Creates a color from red, green, blue and optional alpha channels.")]
        [Export]
        public ColorSupport(byte r, byte g, byte b, byte a = byte.MaxValue)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        [ScriptDoc("Packs the channels into an unsigned 0xRRGGBBAA value.")]
        [Export("toRgba")]
        public uint ToRgba() => ((uint)R << 24) | ((uint)G << 16) | ((uint)B << 8) | A;

        [ScriptDoc("Unpacks an unsigned 0xRRGGBBAA value.")]
        [Export("fromRgba", MatchFailure.Throw)]
        public static ColorSupport FromRgba(uint value)
        {
            Unpack(value, out var r, out var g, out var b, out var a);
            return new(r, g, b, a);
        }

        [ScriptDoc("Reads #RRGGBB or #RRGGBBAA.")]
        [Export("fromHex", MatchFailure.Throw)]
        public static ColorSupport FromHex([AuroraParam(MatchLevel.Exact)] string text)
        {
            if (text == null || text.Length is not (7 or 9) || text[0] != '#' ||
                !uint.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                throw new AuroraRuntimeException("Color.fromHex requires #RRGGBB or #RRGGBBAA.");
            return FromRgba(text.Length == 7 ? (value << 8) | 0xFFu : value);
        }

        [ScriptDoc("Returns uppercase #RRGGBBAA by default or #RRGGBB when includeAlpha is false.")]
        [Export("toHex")]
        public string ToHex(bool includeAlpha = true) =>
            string.Create(includeAlpha ? 9 : 7, ToRgba(), WriteHex);

        private static void WriteHex(Span<char> text, uint rgba)
        {
            text[0] = '#';
            var rgb = text.Length == 7;
            (rgb ? rgba >> 8 : rgba).TryFormat(text[1..], out _, rgb ? "X6" : "X8", CultureInfo.InvariantCulture);
        }

        public override string ToString() => ToHex();

#nullable enable annotations
        string IFormattable.ToString(string? format, IFormatProvider? provider) => ToHex();

        bool ISpanFormattable.TryFormat(Span<char> destination, out int charsWritten,
            ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            if (destination.Length < 9)
            {
                charsWritten = 0;
                return false;
            }
            WriteHex(destination[..9], ToRgba());
            charsWritten = 9;
            return true;
        }
#nullable restore annotations

        [Export("clone")]
        public ColorSupport CloneColor() => new(R, G, B, A);

        [Export("withAlpha", MatchFailure.Throw)]
        public ColorSupport WithAlpha(byte alpha) => new(R, G, B, alpha);

        [ScriptDoc("Interpolates all four channels with a finite weight in [0, 1]. Half steps round up.")]
        [Export("lerp", MatchFailure.Throw)]
        public ColorSupport Lerp(ColorSupport other, [AuroraParam(MatchLevel.Exact)] double weight)
        {
            if (other == null || !(weight >= 0 && weight <= 1))
                throw new AuroraRuntimeException("Color.lerp requires a color and a weight in [0, 1].");
            return new(Mix(R, other.R), Mix(G, other.G), Mix(B, other.B), Mix(A, other.A));

            byte Mix(byte x, byte y) => (byte)(x + (y - x) * weight + 0.5);
        }

        public void WriteTypedDocument(ref TypedDocumentOutput output) => output.WriteHexValue(ToRgba());

        public void ReadTypedDocument(ref TypedDocumentInput input)
        {
            var value = input.Value;
            if (!input.IsValue || value.Kind is not (ValueKind.Number or ValueKind.Int32) || !TypeCheckOps.IsUInt32(value.Number))
                throw input.Error("Color requires a uint32 scalar in 0xRRGGBBAA format.");
            EnsureMutable();
            Unpack((uint)value.Number, out var r, out var g, out var b, out var a);
            (R, G, B, A) = (r, g, b, a);
        }

        private static void Unpack(uint value, out byte r, out byte g, out byte b, out byte a)
        {
            unchecked
            {
                r = (byte)(value >> 24);
                g = (byte)(value >> 16);
                b = (byte)(value >> 8);
                a = (byte)value;
            }
        }
    }

    [ScriptDoc("Two-dimensional vector.")]
    [NativeType("Vec2")]
    public sealed partial class Vec2 : INativeTypedDocument, IDynamicExtensible
    {
        [ScriptDoc("Horizontal coordinate.")]
        [Export("x")] public double X;
        [ScriptDoc("Vertical coordinate.")]
        [Export("y")] public double Y;
        [Export("DIMENSIONS")]
        public static readonly double Dimensions = 2;

        [ScriptDoc("Creates a vector from two coordinates.")]
        [Export]
        public Vec2(double x, double y)
        {
            X = x;
            Y = y;
        }

        public void WriteTypedDocument(ref TypedDocumentOutput output)
        {
            output.WriteMember("x", X);
            output.WriteMember("y", Y);
            output.WriteDynamicMembers(this);
        }

        public void ReadTypedDocument(ref TypedDocumentInput input)
        {
            if (input.IsElement)
            {
                switch (input.ElementIndex)
                {
                    case 0: X = ReadFiniteNumber(ref input); return;
                    case 1: Y = ReadFiniteNumber(ref input); return;
                    default: throw input.Error("Vec2 accepts at most two coordinates.");
                }
            }

            if (input.IsReadOnly && input.MemberName is "x" or "y")
                throw input.Error("Coordinates must be writable.");

            switch (input.MemberName)
            {
                case "x":
                    X = ReadFiniteNumber(ref input);
                    return;
                case "y":
                    Y = ReadFiniteNumber(ref input);
                    return;
                default:
                    input.DefineDynamicMember(this);
                    return;
            }
        }

        private static double ReadFiniteNumber(ref TypedDocumentInput input)
        {
            var value = input.Value;
            if (value.Kind is not (ValueKind.Number or ValueKind.Int32) || !double.IsFinite(value.Number))
            {
                throw input.Error("Vec2 values require a finite number.");
            }

            return value.Number;
        }
        [ScriptDoc("Length of this vector.")]
        [Export("length")]
        public double LengthCore() => Math.Sqrt((X * X) + (Y * Y));

        [Export("length")]
        public static double StaticLengthCore(double x, double y) => Math.Sqrt((x * x) + (y * y));

        [Export("from")]
        public static Vec2 FromCore(double x, double y) => new Vec2(x, y);

    }



    /// <summary>
    /// Experimental script global used to validate <see cref="ExportAttribute"/> source generation.
    /// </summary>
    [NativeType("Stats")]
    public sealed partial class StatsSupport
    {

        /// <summary>Circle constant pi.</summary>
        [Export("PI")]
        public static readonly double PI = Math.PI;

        /// <summary>Returns the arithmetic mean of two numbers.</summary>
        [ScriptDoc("Returns the arithmetic mean of two numbers.")]
        [Export("mean", MatchFailure.ReturnNaN)]
        [return: ScriptDoc("The midpoint of the two values.")]
        public static double MeanCore([ScriptDoc("First value.")] double a, [ScriptDoc("Second value.")] double b) => (a + b) / 2D;

        /// <summary>Returns the sum of two exact numbers.</summary>
        [Export("sumExact", MatchFailure.Throw)]
        public static double SumExactCore(
            [AuroraParam(MatchLevel.Exact)] double a,
            [AuroraParam(MatchLevel.Exact)] double b)
            => a + b;

        /// <summary>Returns an exact object argument unchanged.</summary>
        [Export("identity", MatchFailure.Throw)]
        public static ScriptObject IdentityCore(
            [AuroraParam(MatchLevel.Exact)] ScriptObject value)
            => value;

        /// <summary>Concatenates a string and an exact Int32 value.</summary>
        [Export("chat", MatchFailure.Throw)]
        public static string Chat(
            string value,
            [AuroraParam(MatchLevel.Exact)] int piece)
            => value + piece;

        /// <summary>Returns a script value unchanged.</summary>
        [Export("echo", MatchFailure.Throw)]
        public static ScriptDatum EchoCore(ScriptDatum value) => value;

        /// <summary>Returns whether the call has an engine-bound context.</summary>
        [Export("hasEngine", MatchFailure.Throw)]
        public static bool HasEngineCore(ScriptContext ctx) => ctx?.Engine != null;

        /// <summary>Returns whether the argument is the same object as this.</summary>
        [Export("sameThis", MatchFailure.Throw)]
        public static bool SameThisCore(
            ScriptContext ctx,
            ScriptObject thisObject,
            ScriptObject other)
            => ReferenceEquals(thisObject, other);

        /// <summary>Counts arbitrary trailing script values.</summary>
        [Export("restCount", MatchFailure.Throw)]
        public static double RestCountCore(params ScriptDatum[] values)
            => values.Length;

        /// <summary>Combines a fixed prefix with an arbitrary script-value tail.</summary>
        [Export("restAfter", MatchFailure.Throw)]
        public static double RestAfterCore(
            double first,
            params ScriptDatum[] values)
            => first + values.Length;

        /// <summary>Returns a script array unchanged.</summary>
        [Export("array", MatchFailure.Throw)]
        public static ScriptArray ArrayCore(ScriptArray value) => value;

        /// <summary>Returns a packed array unchanged.</summary>
        [Export("packed", MatchFailure.Throw)]
        public static ScriptPackedArray PackedCore(ScriptPackedArray value) => value;

        /// <summary>Returns a concrete packed array unchanged.</summary>
        [Export("int8Array", MatchFailure.Throw)]
        public static ScriptInt8Array Int8ArrayCore(ScriptInt8Array value) => value;

        /// <summary>Returns a Path unchanged.</summary>
        [Export("path", MatchFailure.Throw)]
        public static ScriptPathValue PathCore(ScriptPathValue value) => value;

        /// <summary>Returns a StringBuffer unchanged.</summary>
        [Export("stringBuffer", MatchFailure.Throw)]
        public static StringBuffer StringBufferCore(StringBuffer value) => value;

        /// <summary>Returns a Proxy unchanged.</summary>
        [Export("proxy", MatchFailure.Throw)]
        public static ScriptProxy ProxyCore(ScriptProxy value) => value;

        /// <summary>Returns a Regex unchanged.</summary>
        [Export("regex", MatchFailure.Throw)]
        public static ScriptRegex RegexCore(ScriptRegex value) => value;

        /// <summary>Returns a Date unchanged.</summary>
        [Export("date", MatchFailure.Throw)]
        public static ScriptDate DateCore(ScriptDate value) => value;

        /// <summary>Returns a HashMap unchanged.</summary>
        [Export("hashMap", MatchFailure.Throw)]
        public static ScriptHashMap HashMapCore(ScriptHashMap value) => value;

        /// <summary>Returns an Error unchanged.</summary>
        [Export("error", MatchFailure.Throw)]
        public static ScriptError ErrorCore(ScriptError value) => value;

        /// <summary>Returns a script function unchanged.</summary>
        [Export("function", MatchFailure.Throw)]
        public static ClosureFunction FunctionCore(ClosureFunction value) => value;

        /// <summary>Returns a boxed immutable primitive unchanged.</summary>
        [Export("immutable", MatchFailure.Throw)]
        public static ScriptImmutable ImmutableCore(ScriptImmutable value) => value;

        /// <summary>Returns the null object wrapper unchanged.</summary>
        [Export("nullValue", MatchFailure.Throw)]
        public static NullValue NullValueCore(NullValue value) => value;
    }
}
