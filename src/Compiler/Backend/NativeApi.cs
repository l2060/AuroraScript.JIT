using AuroraScript.Compiler.Ast.Expressions;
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
    NativeApiParameter[] Parameters, string Description = null, string Returns = null)
{
    internal void AppendTo(StringBuilder text)
    {
        if (IsStatic) text.Append("static ");
        if (Kind is "const" or "var")
        {
            text.Append(Kind).Append(' ');
            if (Type != null) text.Append(Type).Append(' ');
            text.Append(Name);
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

internal static class NativeDefault
{
    internal static object Read(Expression value) => value switch
    {
        LiteralExpression { Token: NullToken } => null,
        LiteralExpression { Token: BooleanToken b } => b.BoolValue,
        LiteralExpression { Token: StringToken s } => s.Value,
        LiteralExpression { Token: NumberToken n } when double.IsFinite(n.NumberValue) => n.NumberValue,
        UnaryExpression { Expression: LiteralExpression { Token: NumberToken n } } u when
            u.Operator == Operator.Negate && double.IsFinite(n.NumberValue) => -n.NumberValue,
        GetPropertyExpression { Object: NameExpression { Identifier.Value: "Number" },
            Property: NameExpression member } => member.Identifier.Value switch
            {
                "NaN" => double.NaN,
                "POSITIVE_INFINITY" => double.PositiveInfinity,
                "NEGATIVE_INFINITY" => double.NegativeInfinity,
                _ => Missing.Value
            },
        _ => Missing.Value
    };

    internal static bool IsValid(Expression expression, string type)
    {
        var value = Read(expression);
        if (value == Missing.Value) return false;
        return type switch
        {
            null => true,
            "Boolean" => value is bool,
            "String" => value is null or string,
            "Number" => value is double,
            "int32" => value is double n && n == (int)n,
            "uint32" => value is double u && u == (uint)u,
            "int64" or "uint64" => value is double i && Math.Truncate(i) == i && double.IsFinite(i),
            _ => value == null
        };
    }

    internal static string Format(object value) => value switch
    {
        Expression expression => Format(Read(expression)),
        null => "null",
        bool b => b ? "true" : "false",
        int i => i.ToString(CultureInfo.InvariantCulture),
        double.NaN => "Number.NaN",
        double.PositiveInfinity => "Number.POSITIVE_INFINITY",
        double.NegativeInfinity => "Number.NEGATIVE_INFINITY",
        double n => n.ToString("R", CultureInfo.InvariantCulture),
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r")
            .Replace("\t", "\\t").Replace("\0", "\\0").Replace("\b", "\\b").Replace("\f", "\\f") + "\"",
        _ => throw new ArgumentException("Unsupported native parameter default.")
    };
}
