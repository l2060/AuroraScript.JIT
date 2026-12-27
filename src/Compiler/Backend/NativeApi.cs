using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Tokens;
using System;
using System.Globalization;
using System.Reflection;

namespace AuroraScript.Compiler.Backend;

internal static partial class NativeLiteral
{
    // Integer declarations must use the token's exact magnitude. NumberValue
    // cannot distinguish adjacent 64-bit values above 2^53.
    internal static bool TryReadConstant(Expression expression, string type, out object value)
    {
        value = null;
        var literal = expression is UnaryExpression unary && unary.Operator == Operator.Negate
            ? unary.Expression : expression;
        if (literal is LiteralExpression { Token: NumberToken number } &&
            number.Suffix is NumericLiteralSuffix.Int64 or NumericLiteralSuffix.UInt64)
        {
            var exactType = number.Suffix == NumericLiteralSuffix.Int64 ? "int64" : "uint64";
            if (type != null && type != exactType) return false;
            type = exactType;
        }
        if (NarrowIntegerInfo.For(type) is { } narrow)
        {
            if (!TypedDocumentLiteralConstants.TryGetNumber(expression, out var small) || !narrow.Accepts(small)) return false;
            value = (int)small;
            return true;
        }
        if (type is "int32" or "int64" or "uint32" or "uint64")
        {
            if (literal is not LiteralExpression { Token: NumberToken }) return false;
            value = type switch
            {
                "int32" when TypedDocumentLiteralConstants.TryGetInt64(expression, out var i) &&
                    i is >= int.MinValue and <= int.MaxValue => (int)i,
                "uint32" when TypedDocumentLiteralConstants.TryGetUInt64(expression, out var u) &&
                    u <= uint.MaxValue => (uint)u,
                "int64" when TypedDocumentLiteralConstants.TryGetInt64(expression, out var l) => l,
                "uint64" when TypedDocumentLiteralConstants.TryGetUInt64(expression, out var ul) => ul,
                _ => null
            };
            return value != null;
        }

        value = Read(expression);
        return (value != null || type == "String") && IsValid(value, type);
    }

    internal static object FieldValue(FieldInfo field)
    {
        var value = field.IsLiteral ? field.GetRawConstantValue() : field.GetValue(null);
        return value switch
        {
            byte or sbyte or short or ushort => Convert.ToInt32(value, CultureInfo.InvariantCulture),
            float f => (double)f,
            _ => value
        };
    }

    internal static bool MatchesConstant(object declared, object actual)
    {
        if (declared is double x && actual is double y)
            return BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y) ||
                (double.IsNaN(x) && double.IsNaN(y));
        return Equals(declared, actual);
    }

    internal static object Read(Expression value) => value switch
    {
        LiteralExpression { Token: NullToken } => null,
        LiteralExpression { Token: BooleanToken b } => b.BoolValue,
        LiteralExpression { Token: StringToken s } => s.Value,
        LiteralExpression { Token: NumberToken n } when double.IsFinite(n.NumberValue) => n.NumberValue,
        UnaryExpression { Expression: LiteralExpression { Token: NumberToken n } } u when
            u.Operator == Operator.Negate && double.IsFinite(n.NumberValue) => -n.NumberValue,
        GetPropertyExpression { Object: NameExpression { Identifier.Value: "Number" or "float32" or "float64" },
            Property: NameExpression member } => member.Identifier.Value switch
            {
                "NaN" => double.NaN,
                "POSITIVE_INFINITY" => double.PositiveInfinity,
                "NEGATIVE_INFINITY" => double.NegativeInfinity,
                _ => Missing.Value
            },
        _ => Missing.Value
    };

    internal static bool IsValid(object value, string type)
    {
        if (value == Missing.Value) return false;
        if (NarrowIntegerInfo.For(type) is { } narrow) return value is double x && narrow.Accepts(x);
        return type switch
        {
            null => true,
            "Boolean" => value is bool,
            "String" => value is null or string,
            "Number" or "float64" => value is double,
            "float32" => value is double f && (!double.IsFinite(f) || float.IsFinite((float)f)),
            "int32" => value is double n && n == (int)n,
            "uint32" => value is double u && u == (uint)u,
            "int64" or "uint64" => value is double i && Math.Truncate(i) == i && double.IsFinite(i),
            _ => value == null
        };
    }

    internal static string Format(object value) =>
        FormatScalar(value is Expression expression ? Read(expression) : value);
}
