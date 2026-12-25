using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.LanguageServices.Features.SignatureHelp;
using AuroraScript.LanguageServices.Internal.SymbolIndex;
using AuroraScript.LanguageServices.Text;
using AuroraScript.Tokens;

namespace AuroraScript.LanguageServices.Internal;

internal static class ScriptSignatureQuery
{
    public static SignatureHelpResult? TryGetSignatureHelp(
        AuroraWorkspaceIndex index,
        string path,
        ExpressionTypeResolver resolver,
        AstQueryContext context,
        TextPosition position)
    {
        var call = context.Call;
        if (call == null)
        {
            return null;
        }

        var target = call.Target;
        while (target is GroupExpression { Expressions.Count: 1 } group) target = group.Expression;
        var token = target switch
        {
            NameExpression variable => variable.Identifier,
            GetPropertyExpression { Property: NameExpression member } => member.Identifier,
            GetElementExpression { Index: LiteralExpression { Token: StringToken key } } => key,
            _ => null
        };
        if (token == null) return null;
        if (resolver.TryResolveCallable(target, out var contract))
            return CallableDisplay.Help("func", token.Value, contract.Signature, call, position);

        var targetPosition = TextRange.FromSourceSpan(token.Range).Start;
        var definition = AuroraDefinitionResolver.Resolve(index, path, targetPosition);
        if (definition == null || BuiltinDefinitionDocuments.IsBuiltinUri(definition.Path))
        {
            return null;
        }

        var targetModule = index.TryGetModule(definition.Path);
        if (targetModule == null)
        {
            return null;
        }

        if (!TryGetCallable(targetModule.Module, definition.Range, out var name, out var signature))
        {
            return null;
        }

        new ScriptDocumentationQuery().TryGetHoverAtDefinition(
            targetModule.Module,
            targetModule.Path,
            targetModule.Text,
            definition.Range,
            definition.Range,
            out var hover);

        return CallableDisplay.Help("func", name, signature, call, position, hover?.Contents);
    }

    private static bool TryGetCallable(
        ModuleDeclaration module,
        TextRange definitionRange,
        out string name,
        out CallableSignature signature)
    {
        name = string.Empty;
        signature = default;
        if (ScriptDocumentationQuery.TryFindFunction(module, definitionRange, out var function) && function.Name != null)
        {
            name = function.Name.Value;
            signature = function.Signature;
            return true;
        }

        return TryFindLambdaFunctions(module, definitionRange, out name, out signature);
    }

    private static bool TryFindLambda(
        AstNode? node,
        TextRange definitionRange,
        out string name,
        out CallableSignature signature)
    {
        name = string.Empty;
        signature = default;
        switch (node)
        {
            case MapKeyValueExpression entry when entry.Key != null &&
                SameRange(TextRange.FromSourceSpan(entry.Key.Range), definitionRange) &&
                (entry.Value is TypedDocumentExpression document ? document.Value : entry.Value) is LambdaExpression lambda:
                name = entry.Key.Value;
                signature = lambda.Function.Signature;
                return true;
            case MapKeyValueExpression entry:
                return TryFindLambda(entry.Value, definitionRange, out name, out signature);
            case SetPropertyExpression setProperty when setProperty.Property is NameExpression property &&
                SameRange(TextRange.FromSourceSpan(property.Identifier.Range), definitionRange) &&
                setProperty.Value is LambdaExpression assigned:
                name = property.Identifier.Value;
                signature = assigned.Function.Signature;
                return true;
            case FunctionDeclaration function:
                return TryFindLambda(function.Body, definitionRange, out name, out signature);
            case Compiler.Ast.Statements.BlockStatement block:
                for (var i = 0; i < block.Functions.Count; i++)
                {
                    if (TryFindLambda(block.Functions[i], definitionRange, out name, out signature))
                    {
                        return true;
                    }
                }

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    if (TryFindLambda(block.Statements[i], definitionRange, out name, out signature))
                    {
                        return true;
                    }
                }

                return false;
            case VariableDeclaration variable:
                return TryFindLambda(variable.Initializer, definitionRange, out name, out signature);
            case Compiler.Ast.Statements.ExpressionStatement expression:
                return TryFindLambda(expression.Expression, definitionRange, out name, out signature);
            case Compiler.Ast.Statements.ReturnStatement returnStatement:
                return TryFindLambda(returnStatement.Expression, definitionRange, out name, out signature);
            case TypedDocumentExpression typed:
                return TryFindLambda(typed.Value, definitionRange, out name, out signature);
            case MapExpression map:
                for (var i = 0; i < map.Entries.Count; i++)
                {
                    if (TryFindLambda(map.Entries[i], definitionRange, out name, out signature))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool TryFindLambdaFunctions(
        ModuleDeclaration module,
        TextRange definitionRange,
        out string name,
        out CallableSignature signature)
    {
        for (var i = 0; i < module.Functions.Count; i++)
        {
            if (TryFindLambda(module.Functions[i], definitionRange, out name, out signature))
            {
                return true;
            }
        }

        for (var i = 0; i < module.Statements.Count; i++)
        {
            if (TryFindLambda(module.Statements[i], definitionRange, out name, out signature))
            {
                return true;
            }
        }

        name = string.Empty;
        signature = default;
        return false;
    }

    private static bool SameRange(TextRange left, TextRange right)
    {
        return left.Start.Equals(right.Start) && left.End.Equals(right.End);
    }
}
