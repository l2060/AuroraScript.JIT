#nullable enable annotations
using System;
using System.Globalization;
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

    private static void Comment(StringBuilder text, string? value, string indent = "", string tag = "")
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

internal sealed record NativeApiType(string Name, NativeApiMember[] Members, string? Description = null);

internal sealed record NativeApiParameter(string Name, string? Type, bool Rest, string? DefaultLiteral,
    string? Description = null);

internal sealed record NativeApiMember(string Name, string Kind, bool IsStatic, string? Type,
    NativeApiParameter[] Parameters, string? Description = null, string? Returns = null,
    string? ConstantLiteral = null)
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

internal static partial class NativeLiteral
{
    internal static string FormatDefault(object? value) =>
        value is uint u ? u.ToString(CultureInfo.InvariantCulture) : FormatScalar(value);

    internal static string FormatScalar(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        sbyte or byte or short or ushort => Convert.ToString(value, CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        uint u => "0x" + u.ToString("X8", CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture) + "L",
        ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
        float f => FormatScalar((double)f),
        double.NaN => "Number.NaN",
        double.PositiveInfinity => "Number.POSITIVE_INFINITY",
        double.NegativeInfinity => "Number.NEGATIVE_INFINITY",
        double n => n.ToString("R", CultureInfo.InvariantCulture),
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r")
            .Replace("\a", "\\a").Replace("\v", "\\v").Replace("\t", "\\t").Replace("\0", "\\0").Replace("\b", "\\b").Replace("\f", "\\f") + "\"",
        _ => throw new ArgumentException("Unsupported native literal.")
    };
}
