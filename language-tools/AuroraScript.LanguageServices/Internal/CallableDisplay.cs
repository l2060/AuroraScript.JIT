using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.LanguageServices.Features.SignatureHelp;
using AuroraScript.LanguageServices.Text;
using System.Text;

namespace AuroraScript.LanguageServices.Internal;

internal static class CallableDisplay
{
    public static string Format(string keyword, string name, CallableSignature signature)
    {
        var builder = new StringBuilder();
        Append(builder, keyword, name, signature);
        return builder.ToString();
    }

    public static SignatureHelpResult Help(string keyword, string name, CallableSignature signature,
        FunctionCallExpression call, TextPosition position, string? documentation = null)
    {
        var builder = new StringBuilder();
        var parameters = new SignatureParameter[signature.Parameters.Count];
        Append(builder, keyword, name, signature, parameters);
        var label = builder.ToString();
        documentation ??= "```" + BuiltinTypeFormatter.MarkdownLanguageId + "\n" + label + "\n```";
        return new SignatureHelpResult(
            [new SignatureInformation(label, documentation, parameters)], 0,
            BuiltinQuery.GetActiveParameter(call, position));
    }

    public static void Append(StringBuilder builder, string keyword, string name, CallableSignature signature,
        SignatureParameter[]? parameters = null)
    {
        builder.Append(keyword);
        if (name.Length != 0) builder.Append(' ').Append(name);
        builder.Append('(');
        for (var i = 0; i < signature.Parameters.Count; i++)
        {
            if (i != 0) builder.Append(", ");
            var start = builder.Length;
            var parameter = signature.Parameters[i];
            var type = parameter.DeclaredType?.DisplayName;
            if (type != null) builder.Append(type).Append(' ');
            if (parameter.IsSpreadOperator) builder.Append("...");
            builder.Append(parameter.Name?.Value);
            if (parameters != null)
                parameters[i] = new SignatureParameter(builder.ToString(start, builder.Length - start), type ?? string.Empty);
        }
        builder.Append(')');
        if (signature.ReturnType != null) builder.Append(' ').Append(signature.ReturnType.DisplayName);
    }
}
