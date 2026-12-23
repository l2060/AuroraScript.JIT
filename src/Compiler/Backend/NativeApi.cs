using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Tokens;
using System;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace AuroraScript.Compiler.Backend;

// Shared declaration renderer for host exports and parsed global signatures.
internal sealed record NativeApi(NativeApiType[] Types)
{
    internal string Declarations()
    {
        var text = new StringBuilder("@global();\n");
        foreach (var type in Types)
        {
            text.Append('\n');
            Comment(text, type.Description);
            text.Append("declare type ").Append(type.Name).Append(" {\n");
            foreach (var member in type.Members)
            {
                Comment(text, member.Description, "    ");
                foreach (var parameter in member.Parameters)
                    if (parameter.Description != null)
                        Comment(text, parameter.Description, "    ", "@param " + parameter.Name);
                Comment(text, member.Returns, "    ", "@returns");
                member.AppendTo(text.Append("    "));
                text.Append('\n');
            }
            text.Append("}\n");
        }
        return text.ToString();
    }

    private static void Comment(StringBuilder text, string value, string indent = "", string tag = "")
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        foreach (var line in value.ReplaceLineEndings("\n").Split('\n'))
        {
            text.Append(indent).Append("///");
            if (tag.Length != 0) text.Append(' ').Append(tag);
            if (line.Length != 0) text.Append(' ');
            if (tag.Length == 0 && line.StartsWith('@')) text.Append('@');
            text.Append(line).Append('\n');
        }
    }
}

internal sealed record NativeApiType(string Name, NativeApiMember[] Members, string Description = null);

internal sealed record NativeApiParameter(string Name, string Type, bool Rest, string DefaultLiteral,
    string Description = null);

internal sealed record NativeApiMember(string Name, string Kind, bool IsStatic, string Type,
    NativeApiParameter[] Parameters, string Description = null, string Returns = null,
    string ConstantLiteral = null)
{
    internal void AppendTo(StringBuilder text)
    {
        if (IsStatic) text.Append("static ");
        if (Kind is "const" or "var")
        {
            text.Append(Kind).Append(' ');
            if (Type != null) text.Append(Type).Append(' ');
            text.Append(Name);
            if (ConstantLiteral != null) text.Append(" = ").Append(ConstantLiteral);
        }
        else
        {
            if (Kind == "func") text.Append("func ");
            text.Append(Name).Append('(');
            for (var i = 0; i < Parameters.Length; i++)
            {
                if (i != 0) text.Append(", ");
                var parameter = Parameters[i];
                if (parameter.Type != null) text.Append(parameter.Type).Append(' ');
                if (parameter.Rest) text.Append("...");
                text.Append(parameter.Name);
                if (parameter.DefaultLiteral != null)
                    text.Append(" = ").Append(parameter.DefaultLiteral);
            }
            text.Append(')');
            if (Type != null) text.Append(' ').Append(Type);
        }
        text.Append(';');
    }
}

internal static class NativeLiteral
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

    internal static string FormatDefault(object value) =>
        value is uint u ? u.ToString(CultureInfo.InvariantCulture) : Format(value);

    internal static string Format(object value) => value switch
    {
        Expression expression => Format(Read(expression)),
        null => "null",
        bool b => b ? "true" : "false",
        sbyte or byte or short or ushort => Convert.ToString(value, CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        uint u => "0x" + u.ToString("X8", CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture) + "L",
        ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
        float f => Format((double)f),
        double.NaN => "Number.NaN",
        double.PositiveInfinity => "Number.POSITIVE_INFINITY",
        double.NegativeInfinity => "Number.NEGATIVE_INFINITY",
        double n => n.ToString("R", CultureInfo.InvariantCulture),
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r")
            .Replace("\a", "\\a").Replace("\v", "\\v").Replace("\t", "\\t").Replace("\0", "\\0").Replace("\b", "\\b").Replace("\f", "\\f") + "\"",
        _ => throw new ArgumentException("Unsupported native literal.")
    };
}
