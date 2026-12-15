using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend;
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
        return new SignatureHelpResult(
            [Information(keyword, name, signature, documentation)], 0, BuiltinQuery.GetActiveParameter(call, position));
    }

    internal static SignatureInformation Information(string keyword, string name, CallableSignature signature,
        string? documentation = null)
    {
        var builder = new StringBuilder();
        var parameters = new SignatureParameter[signature.Parameters.Count];
        Append(builder, keyword, name, signature, parameters);
        var label = builder.ToString();
        documentation ??= "```" + BuiltinTypeFormatter.MarkdownLanguageId + "\n" + label + "\n```";
        return new SignatureInformation(label, documentation, parameters);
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
            AppendParameter(builder, parameter);
            if (parameters != null)
                parameters[i] = new SignatureParameter(builder.ToString(start, builder.Length - start),
                    (parameter.Parent as AmbientMemberDeclaration)?.Documentation?.Parameter(parameter.Name.Value)
                    ?? parameter.DeclaredType?.DisplayName ?? string.Empty);
        }
        builder.Append(')');
        if (signature.ReturnType != null) builder.Append(' ').Append(signature.ReturnType.DisplayName);
    }

    public static void AppendParameter(StringBuilder builder, ParameterDeclaration parameter)
    {
        if (parameter.DeclaredType != null) builder.Append(parameter.DeclaredType.DisplayName).Append(' ');
        if (parameter.IsSpreadOperator) builder.Append("...");
        builder.Append(parameter.Name?.Value);
        if (parameter.Parent is AmbientMemberDeclaration && parameter.Initializer != null)
            builder.Append(" = ").Append(NativeDefault.Format(parameter.Initializer));
    }
}
