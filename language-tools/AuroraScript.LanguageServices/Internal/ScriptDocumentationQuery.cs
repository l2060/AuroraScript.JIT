using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.LanguageServices.Features.Hover;
using AuroraScript.LanguageServices.Internal.SymbolIndex;
using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;
using System.Text;

namespace AuroraScript.LanguageServices.Internal;

internal readonly struct ScriptDocumentationQuery(ExpressionTypeResolver? types, string? locale)
{
    public bool TryGetHover(ModuleDeclaration module, string sourceName, string sourceText, TextPosition position, out HoverResult hover)
    {
        hover = null!;
        if (TryGetModuleHover(sourceText, position, out hover))
        {
            return true;
        }

        for (var i = 0; i < module.Contexts.Count; i++)
        {
            var context = module.Contexts[i];
            if (Contains(TextRange.FromSourceSpan(context.Name.Range), position))
            {
                return TryBuildContextHover(
                    context,
                    TextRange.FromSourceSpan(context.Name.Range),
                    out hover);
            }
        }

        for (var i = 0; i < module.Functions.Count; i++)
        {
            var function = module.Functions[i];
            if (TryGetFunctionHover(sourceName, sourceText, function, position, out hover))
            {
                return true;
            }
        }

        for (var i = 0; i < module.Types.Count; i++)
        {
            var type = module.Types[i];
            if (!type.Range.Contains(position)) continue;
            if (type.Name.Range.Contains(position))
            {
                hover = AuroraShapeQuery.CreateTypeHover(type, TextRange.FromSourceSpan(type.Name.Range), AmbientDocumentation.Lines(sourceText));
                return true;
            }

            for (var j = 0; j < type.Fields.Count; j++)
            {
                var field = type.Fields[j];
                if (!field.Name.Range.Contains(position)) continue;

                hover = AuroraShapeQuery.CreateFieldHover(field, field.Name, AmbientDocumentation.Lines(sourceText));
                return true;
            }
        }

        for (var i = 0; i < module.FunctionTypes.Count; i++)
        {
            var functionType = module.FunctionTypes[i];
            if (Contains(TextRange.FromSourceSpan(functionType.Name.Range), position))
            {
                return TryBuildFunctionTypeHover(
                    sourceText,
                    functionType,
                    TextRange.FromSourceSpan(functionType.Name.Range),
                    out hover);
            }
        }

        for (var i = 0; i < module.Statements.Count; i++)
        {
            if (TryGetStatementHover(sourceName, sourceText, module.Statements[i], position, out hover))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryGetHoverAtDefinition(
        ModuleDeclaration module,
        string sourceName,
        string sourceText,
        TextRange definitionRange,
        TextRange hoverRange,
        out HoverResult hover)
    {
        hover = null!;
        if (TryFindFunction(module, definitionRange, out var function))
        {
            return TryBuildFunctionHover(sourceName, sourceText, function, hoverRange, out hover);
        }

        for (var i = 0; i < module.FunctionTypes.Count; i++)
        {
            var functionType = module.FunctionTypes[i];
            if (SameRange(TextRange.FromSourceSpan(functionType.Name.Range), definitionRange))
            {
                return TryBuildFunctionTypeHover(sourceText, functionType, hoverRange, out hover);
            }
        }

        if (TryFindMemberDeclaration(module, sourceName, sourceText, definitionRange, hoverRange, out hover))
        {
            return true;
        }

        if (TryFindDeclaration(module, sourceText, definitionRange, hoverRange, out hover))
        {
            return true;
        }

        return false;
    }

    private bool TryGetStatementHover(
        string sourceName,
        string sourceText,
        Compiler.Ast.Statements.Statement? statement,
        TextPosition position,
        out HoverResult hover)
    {
        hover = null!;
        if (statement == null || (statement.Range.StartLine > 0 && !Contains(TextRange.FromSourceSpan(statement.Range), position)))
        {
            return false;
        }

        switch (statement)
        {
            case FunctionDeclaration function:
                return TryGetFunctionHover(sourceName, sourceText, function, position, out hover);
            case VariableDeclaration variable:
                if (variable.Name is { } name && name.Range.Contains(position))
                    return VariableHover(sourceText, variable, name, TextRange.FromSourceSpan(name.Range), out hover);
                if (variable.Pattern is DestructuringPattern pattern)
                    for (var i = 0; i < pattern.Count; i++)
                        if (pattern.TargetAt(i)?.Identifier is { } target && target.Range.Contains(position))
                            return VariableHover(sourceText, variable, target, TextRange.FromSourceSpan(target.Range), out hover);
                return false;
            case EnumDeclaration enumDeclaration when enumDeclaration.Identifier != null:
                if (!Contains(TextRange.FromSourceSpan(enumDeclaration.Identifier.Range), position))
                {
                    return false;
                }

                return TryBuildDeclarationHover(
                    sourceName,
                    sourceText,
                    enumDeclaration.Identifier.Value,
                    "enum",
                    enumDeclaration.Identifier.Range.StartLine,
                    TextRange.FromSourceSpan(enumDeclaration.Identifier.Range),
                    out hover);
            case ForInStatement loop:
                return TryGetStatementHover(sourceName, sourceText, loop.Initializer, position, out hover) ||
                    TryGetStatementHover(sourceName, sourceText, loop.Body, position, out hover);
            case ForStatement loop:
                return TryGetStatementHover(sourceName, sourceText, loop.Initializer as Statement, position, out hover) ||
                    TryGetStatementHover(sourceName, sourceText, loop.Body, position, out hover);
            case SyncStatement sync:
                return TryGetStatementHover(sourceName, sourceText, sync.Body, position, out hover) ||
                    TryGetStatementHover(sourceName, sourceText, sync.Failed, position, out hover);
            case IfStatement branch:
                return TryGetStatementHover(sourceName, sourceText, branch.Body, position, out hover) ||
                    TryGetStatementHover(sourceName, sourceText, branch.Else, position, out hover);
            case SwitchStatement selection:
                foreach (var arm in selection.Arms)
                    if (TryGetStatementHover(sourceName, sourceText, arm.Body, position, out hover)) return true;
                return false;
            case WhileStatement loop:
                return TryGetStatementHover(sourceName, sourceText, loop.Body, position, out hover);
            case TryStatement guarded:
                if (guarded.CatchIdentifier is { } caught && caught.Range.Contains(position))
                    return CatchHover(sourceText, caught, TextRange.FromSourceSpan(caught.Range), out hover);
                return TryGetStatementHover(sourceName, sourceText, guarded.Body, position, out hover) ||
                    TryGetStatementHover(sourceName, sourceText, guarded.CatchBody, position, out hover) ||
                    TryGetStatementHover(sourceName, sourceText, guarded.FinallyBody, position, out hover);
            case Compiler.Ast.Statements.BlockStatement block:
                for (var i = 0; i < block.Functions.Count; i++)
                {
                    if (TryGetFunctionHover(sourceName, sourceText, block.Functions[i], position, out hover))
                    {
                        return true;
                    }
                }

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    if (TryGetStatementHover(sourceName, sourceText, block.Statements[i], position, out hover))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private bool TryGetFunctionHover(
        string sourceName,
        string sourceText,
        FunctionDeclaration function,
        TextPosition position,
        out HoverResult hover)
    {
        hover = null!;
        if (function.Name == null ||
            !Contains(TextRange.FromSourceSpan(function.Name.Range), position))
        {
            if (TryGetParameterHover(function, position, null, out hover)) return true;
            return TryGetStatementHover(sourceName, sourceText, function.Body, position, out hover);
        }

        return TryBuildFunctionHover(sourceName, sourceText, function, TextRange.FromSourceSpan(function.Name.Range), out hover);
    }

    private static bool TryGetParameterHover(
        FunctionDeclaration function,
        TextPosition position,
        TextRange? referenceRange,
        out HoverResult hover)
    {
        hover = null!;
        if (function.Range.IsValid() && !function.Range.Contains(position)) return false;

        for (var i = 0; i < function.Parameters.Count; i++)
        {
            var parameter = function.Parameters[i];
            if (parameter.Name == null || !parameter.Name.Range.Contains(position)) continue;

            hover = CreateParameterHover(parameter, referenceRange ?? TextRange.FromSourceSpan(parameter.Name.Range));
            return true;
        }
        return false;
    }

    internal static HoverResult CreateParameterHover(ParameterDeclaration parameter, TextRange range,
        TypeReference? contextualType = null)
    {
        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n');
        if (parameter.DeclaredType == null && contextualType != null)
            builder.Append(contextualType.DisplayName).Append(' ');
        CallableDisplay.AppendParameter(builder, parameter);
        builder.Append("\n```");
        return new HoverResult(builder.ToString(), range);
    }

    private static bool TryBuildFunctionHover(
        string sourceName,
        string sourceText,
        FunctionDeclaration function,
        TextRange hoverRange,
        out HoverResult hover)
    {
        hover = null!;
        var documentationLine = GetDocumentationAnchorLine(function);
        var comments = ReadLeadingComments(sourceText, documentationLine);
        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n');
        if (function.Access == MemberAccess.Export)
        {
            builder.Append("export ");
        }

        if (function.IsNative)
        {
            builder.Append("native ");
        }

        CallableDisplay.Append(
            builder,
            "func",
            function.Name.Value,
            function.Signature);
        builder.Append("\n```");
        AppendComments(builder, comments);
        hover = new HoverResult(builder.ToString(), hoverRange);
        return true;
    }

    private static bool TryBuildFunctionTypeHover(
        string sourceText,
        FunctionTypeDeclaration functionType,
        TextRange hoverRange,
        out HoverResult hover)
    {
        var comments = ReadLeadingComments(sourceText, functionType.Range.StartLine);
        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n');
        if (functionType.Access == MemberAccess.Export)
        {
            builder.Append("export ");
        }
        else if (functionType.IsDeclare)
        {
            builder.Append("declare ");
        }

        CallableDisplay.Append(
            builder,
            "type",
            functionType.Name.Value,
            functionType.Signature);
        builder.Append(";\n```");
        AppendComments(builder, comments);
        hover = new HoverResult(builder.ToString(), hoverRange);
        return true;
    }

    internal static bool TryFindFunction(ModuleDeclaration module, TextRange definitionRange, out FunctionDeclaration function)
    {
        function = null!;
        for (var i = 0; i < module.Functions.Count; i++)
        {
            if (TryFindFunction(module.Functions[i], definitionRange, out function))
            {
                return true;
            }
        }

        for (var i = 0; i < module.Statements.Count; i++)
        {
            if (TryFindFunction(module.Statements[i], definitionRange, out function))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryFindMemberDeclaration(
        ModuleDeclaration module,
        string sourceName,
        string sourceText,
        TextRange definitionRange,
        TextRange hoverRange,
        out HoverResult hover)
    {
        hover = null!;
        for (var i = 0; i < module.Functions.Count; i++)
        {
            if (TryFindMemberDeclaration(module.Functions[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
            {
                return true;
            }
        }

        for (var i = 0; i < module.Statements.Count; i++)
        {
            if (TryFindMemberDeclaration(module.Statements[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryFindMemberDeclaration(
        Compiler.Ast.AstNode? node,
        string sourceName,
        string sourceText,
        TextRange definitionRange,
        TextRange hoverRange,
        out HoverResult hover)
    {
        hover = null!;
        switch (node)
        {
            case MapKeyValueExpression entry when entry.Key != null &&
                SameRange(TextRange.FromSourceSpan(entry.Key.Range), definitionRange):
                return TryBuildObjectMemberHover(
                    sourceName,
                    sourceText,
                    entry.Key.Value,
                    entry.Value,
                    entry.Key.Range.StartLine,
                    hoverRange,
                    out hover);
            case MapKeyValueExpression entry:
                return TryFindMemberDeclaration(entry.Value, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case SetPropertyExpression setProperty when setProperty.Property is NameExpression property &&
                SameRange(TextRange.FromSourceSpan(property.Identifier.Range), definitionRange):
                return TryBuildObjectMemberHover(
                    sourceName,
                    sourceText,
                    property.Identifier.Value,
                    setProperty.Value,
                    property.Identifier.Range.StartLine,
                    hoverRange,
                    out hover);
            case SetPropertyExpression setProperty:
                return TryFindMemberDeclaration(setProperty.Object, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(setProperty.Value, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case VariableDeclaration variable when variable.Name != null &&
                SameRange(TextRange.FromSourceSpan(variable.Name.Range), definitionRange):
                return VariableHover(sourceText, variable, variable.Name, hoverRange, out hover);
            case VariableDeclaration { Pattern: DestructuringPattern pattern } binding:
                for (var i = 0; i < pattern.Count; i++)
                {
                    if (pattern.TargetAt(i)?.Identifier is { } token &&
                        SameRange(TextRange.FromSourceSpan(token.Range), definitionRange))
                        return VariableHover(sourceText, binding, token, hoverRange, out hover);
                }
                return TryFindMemberDeclaration(binding.Initializer, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case VariableDeclaration variable:
                return TryFindMemberDeclaration(variable.Initializer, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case FunctionDeclaration function:
                return TryGetParameterHover(function, definitionRange.Start, hoverRange, out hover) ||
                    TryFindMemberDeclaration(function.Body, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case Compiler.Ast.Statements.BlockStatement block:
                for (var i = 0; i < block.Functions.Count; i++)
                {
                    if (TryFindMemberDeclaration(block.Functions[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
                    {
                        return true;
                    }
                }

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    if (TryFindMemberDeclaration(block.Statements[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
                    {
                        return true;
                    }
                }
                return false;
            case Compiler.Ast.Statements.ExpressionStatement expressionStatement:
                return TryFindMemberDeclaration(expressionStatement.Expression, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case ReturnStatement returnStatement:
                return TryFindMemberDeclaration(returnStatement.Expression, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case ThrowStatement throwStatement:
                return TryFindMemberDeclaration(throwStatement.Expression, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case DeleteStatement deleteStatement:
                return TryFindMemberDeclaration(deleteStatement.Expression, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case SyncStatement sync:
                return TryFindMemberDeclaration(sync.Target, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(sync.Timeout, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(sync.Body, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(sync.Failed, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case IfStatement ifStatement:
                return TryFindMemberDeclaration(ifStatement.Condition, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(ifStatement.Body, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(ifStatement.Else, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case SwitchStatement selection:
                if (TryFindMemberDeclaration(selection.Selector, sourceName, sourceText, definitionRange, hoverRange, out hover))
                    return true;
                foreach (var arm in selection.Arms)
                    if (TryFindMemberDeclaration(arm.Body, sourceName, sourceText, definitionRange, hoverRange, out hover))
                        return true;
                return false;
            case WhileStatement whileStatement:
                return TryFindMemberDeclaration(whileStatement.Condition, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(whileStatement.Body, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case ForStatement forStatement:
                return TryFindMemberDeclaration(forStatement.Initializer, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(forStatement.Condition, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(forStatement.Incrementor, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(forStatement.Body, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case ForInStatement forInStatement:
                return TryFindMemberDeclaration(forInStatement.Initializer, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(forInStatement.Iterator, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(forInStatement.Body, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case TryStatement { CatchIdentifier: { } token } when
                SameRange(TextRange.FromSourceSpan(token.Range), definitionRange):
                return CatchHover(sourceText, token, hoverRange, out hover);
            case TryStatement tryStatement:
                return TryFindMemberDeclaration(tryStatement.Body, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(tryStatement.CatchBody, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(tryStatement.FinallyBody, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case ConditionalExpression choice:
                return TryFindMemberDeclaration(choice.Condition, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(choice.WhenTrue, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(choice.WhenFalse, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case AssignmentExpression assignment:
                return TryFindMemberDeclaration(assignment.Left, sourceName, sourceText, definitionRange, hoverRange, out hover) ||
                    TryFindMemberDeclaration(assignment.Right, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case FunctionCallExpression call:
                if (TryFindMemberDeclaration(call.Target, sourceName, sourceText, definitionRange, hoverRange, out hover))
                {
                    return true;
                }

                for (var i = 0; i < call.Arguments.Count; i++)
                {
                    if (TryFindMemberDeclaration(call.Arguments[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
                    {
                        return true;
                    }
                }
                return false;
            case TypedDocumentExpression document:
                return TryFindMemberDeclaration(document.Value, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case MapExpression map:
                for (var i = 0; i < map.Entries.Count; i++)
                {
                    if (TryFindMemberDeclaration(map.Entries[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
                    {
                        return true;
                    }
                }
                return false;
            case LambdaExpression lambda:
                return TryFindMemberDeclaration(lambda.Function, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case NewExpression newExpression:
                return TryFindMemberDeclaration(newExpression.Expression, sourceName, sourceText, definitionRange, hoverRange, out hover);
            case GroupExpression group:
                for (var i = 0; i < group.Expressions.Count; i++)
                {
                    if (TryFindMemberDeclaration(group.Expressions[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
                    {
                        return true;
                    }
                }
                return false;
            case ArrayLiteralExpression array:
                for (var i = 0; i < array.Elements.Count; i++)
                {
                    if (TryFindMemberDeclaration(array.Elements[i], sourceName, sourceText, definitionRange, hoverRange, out hover))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private static bool TryBuildObjectMemberHover(
        string sourceName,
        string sourceText,
        string name,
        Expression? value,
        int declarationStartLine,
        TextRange range,
        out HoverResult hover)
    {
        hover = null!;
        var comments = ReadLeadingComments(sourceText, declarationStartLine);
        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n');
        if (value is LambdaExpression lambda)
        {
            CallableDisplay.Append(
                builder,
                "func",
                name,
                lambda.Function.Signature);
        }
        else
        {
            builder.Append("property ").Append(name);
        }

        builder.Append("\n```");
        AppendComments(builder, comments);
        hover = new HoverResult(builder.ToString(), range);
        return true;
    }

    private static bool TryFindFunction(Compiler.Ast.AstNode? node, TextRange definitionRange, out FunctionDeclaration function)
    {
        function = null!;
        switch (node)
        {
            case FunctionDeclaration candidate when candidate.Name != null &&
                SameRange(TextRange.FromSourceSpan(candidate.Name.Range), definitionRange):
                function = candidate;
                return true;
            case FunctionDeclaration candidate:
                return TryFindFunction(candidate.Body, definitionRange, out function);
            case Compiler.Ast.Statements.BlockStatement block:
                for (var i = 0; i < block.Functions.Count; i++)
                {
                    if (TryFindFunction(block.Functions[i], definitionRange, out function))
                    {
                        return true;
                    }
                }

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    if (TryFindFunction(block.Statements[i], definitionRange, out function))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private static bool TryFindDeclaration(
        ModuleDeclaration module,
        string sourceText,
        TextRange definitionRange,
        TextRange hoverRange,
        out HoverResult hover)
    {
        hover = null!;
        for (var i = 0; i < module.Contexts.Count; i++)
        {
            var context = module.Contexts[i];
            if (SameRange(TextRange.FromSourceSpan(context.Name.Range), definitionRange))
            {
                return TryBuildContextHover(context, hoverRange, out hover);
            }
        }

        for (var i = 0; i < module.Statements.Count; i++)
        {
            if (TryFindDeclaration(module.Statements[i], sourceText, definitionRange, hoverRange, out hover))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryBuildContextHover(
        ContextDeclaration context,
        TextRange hoverRange,
        out HoverResult hover)
    {
        var builder = new StringBuilder();
        builder
            .Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n')
            .Append("context ")
            .Append(context.Name.Value);
        if (context.DeclaredType != null)
        {
            builder.Append(" as ").Append(context.DeclaredType.DisplayName);
        }
        builder.Append(";\n```");
        hover = new HoverResult(builder.ToString(), hoverRange);
        return true;
    }

    private static bool TryFindDeclaration(
        Compiler.Ast.AstNode? node,
        string sourceText,
        TextRange definitionRange,
        TextRange hoverRange,
        out HoverResult hover)
    {
        hover = null!;
        switch (node)
        {
            case EnumDeclaration enumDeclaration when enumDeclaration.Identifier != null &&
                SameRange(TextRange.FromSourceSpan(enumDeclaration.Identifier.Range), definitionRange):
                return TryBuildDeclarationHover(
                    definitionRange.FileName,
                    sourceText,
                    enumDeclaration.Identifier.Value,
                    "enum",
                    enumDeclaration.Identifier.Range.StartLine,
                    hoverRange,
                    out hover);
            case Compiler.Ast.Statements.BlockStatement block:
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    if (TryFindDeclaration(block.Statements[i], sourceText, definitionRange, hoverRange, out hover))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private bool VariableHover(string text, VariableDeclaration variable, Compiler.Token name,
        TextRange range, out HoverResult hover)
    {
        var keyword = variable.IsConst ? "const" : "var";
        var prefix = variable.DeclaredType == null ? keyword : $"{keyword} {variable.DeclaredType.DisplayName}";
        var inferred = variable.DeclaredType == null ? types?.InitialType(variable, name.Value) : null;
        return TryBuildDeclarationHover(name.Range.FileName, text, name.Value, prefix, name.Range.StartLine,
            range, out hover, inferred, locale, !variable.IsConst && variable.Initializer != null);
    }

    private bool CatchHover(string text, Compiler.Token token, TextRange range, out HoverResult hover) =>
        TryBuildDeclarationHover(token.Range.FileName, text, token.Value, "catch", token.Range.StartLine,
            range, out hover, "Error", locale);

    private static bool TryBuildDeclarationHover(
        string sourceName,
        string sourceText,
        string name,
        string kind,
        int declarationStartLine,
        TextRange range,
        out HoverResult hover,
        string? inferredType = null,
        string? locale = null,
        bool initial = false)
    {
        hover = null!;
        var comments = ReadLeadingComments(sourceText, declarationStartLine);
        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n').Append(kind).Append(' ').Append(name).Append("\n```");
        if (inferredType != null)
        {
            var label = locale == "zh-CN"
                ? (initial ? "初始类型" : "类型")
                : (initial ? "Initial type" : "Type");
            builder.Append("\n\n**").Append(label).Append("** `").Append(inferredType).Append('`');
        }
        AppendComments(builder, comments);
        hover = new HoverResult(builder.ToString(), range);
        return true;
    }

    private static bool TryGetModuleHover(string sourceText, TextPosition position, out HoverResult hover)
    {
        hover = null!;
        var module = FindModuleAnnotation(sourceText);
        if (!module.HasValue || !Contains(module.Value.Range, position))
        {
            return false;
        }

        var comments = ReadLeadingComments(sourceText, module.Value.StartLine + 1);
        if (comments.Count == 0)
        {
            return false;
        }

        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append("\n@module");
        if (!string.IsNullOrEmpty(module.Value.Argument))
        {
            builder.Append('(').Append(module.Value.Argument).Append(')');
        }
        builder.Append("\n```");
        AppendComments(builder, comments);
        hover = new HoverResult(builder.ToString(), module.Value.Range);
        return true;
    }

    private static int GetDocumentationAnchorLine(FunctionDeclaration function)
    {
        return function.Range.StartLine;
    }

    private static IReadOnlyList<string> ReadLeadingComments(string sourceText, int declarationStartLine)
    {
        if (declarationStartLine < 2 || !sourceText.Contains('/')) return Array.Empty<string>();
        var lines = SplitLines(sourceText);
        var lineIndex = declarationStartLine - 2;
        while (lineIndex >= 0 && string.IsNullOrWhiteSpace(lines[lineIndex]))
        {
            lineIndex--;
        }

        if (lineIndex < 0)
        {
            return Array.Empty<string>();
        }

        var singleLine = new List<string>();
        while (lineIndex >= 0)
        {
            var trimmed = lines[lineIndex].TrimStart();
            if (!trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                break;
            }

            singleLine.Add(CleanSingleLineComment(trimmed));
            lineIndex--;
        }

        if (singleLine.Count != 0)
        {
            singleLine.Reverse();
            return singleLine;
        }

        return ReadBlockCommentEndingAt(lines, lineIndex);
    }

    private static IReadOnlyList<string> ReadBlockCommentEndingAt(IReadOnlyList<string> lines, int lineIndex)
    {
        var line = lines[lineIndex];
        if (!line.TrimEnd().EndsWith("*/", StringComparison.Ordinal))
        {
            return Array.Empty<string>();
        }

        var blockLines = new List<string>();
        while (lineIndex >= 0)
        {
            blockLines.Add(lines[lineIndex]);
            if (lines[lineIndex].Contains("/*", StringComparison.Ordinal))
            {
                break;
            }

            lineIndex--;
        }

        if (lineIndex < 0)
        {
            return Array.Empty<string>();
        }

        blockLines.Reverse();
        var comments = new List<string>(blockLines.Count);
        for (var i = 0; i < blockLines.Count; i++)
        {
            var text = blockLines[i].Trim();
            if (i == 0)
            {
                var start = text.IndexOf("/*", StringComparison.Ordinal);
                text = start >= 0 ? text.Substring(start + 2) : text;
                if (text.StartsWith("*", StringComparison.Ordinal))
                {
                    text = text.Substring(1);
                }
            }

            if (i == blockLines.Count - 1)
            {
                var end = text.LastIndexOf("*/", StringComparison.Ordinal);
                text = end >= 0 ? text.Substring(0, end) : text;
            }

            text = text.Trim();
            if (text.StartsWith("*", StringComparison.Ordinal))
            {
                text = text.Substring(1).TrimStart();
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                comments.Add(text);
            }
        }

        return comments;
    }

    private static string CleanSingleLineComment(string trimmedLine)
    {
        var text = trimmedLine.Substring(2).TrimStart();
        if (text.StartsWith("/", StringComparison.Ordinal))
        {
            text = text.Substring(1).TrimStart();
        }

        return text;
    }

    private static void AppendComments(StringBuilder builder, IReadOnlyList<string> comments)
    {
        for (var i = 0; i < comments.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(comments[i]))
            {
                continue;
            }

            builder.Append("\n\n").Append(comments[i]);
        }
    }

    private static ModuleAnnotation? FindModuleAnnotation(string sourceText)
    {
        if (!sourceText.Contains("@module", StringComparison.Ordinal)) return null;
        var offset = 0;
        var line = 0;
        foreach (var textLine in SplitLines(sourceText))
        {
            var trimmed = textLine.TrimStart();
            var leading = textLine.Length - trimmed.Length;
            if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(trimmed))
            {
                offset += textLine.Length + 1;
                line++;
                continue;
            }

            if (!trimmed.StartsWith("@module", StringComparison.Ordinal))
            {
                return null;
            }

            var start = offset + leading;
            var end = start + "@module".Length;
            var argument = string.Empty;
            var open = trimmed.IndexOf('(');
            var close = trimmed.IndexOf(')', open + 1);
            if (open >= 0 && close > open)
            {
                argument = trimmed.Substring(open + 1, close - open - 1).Trim();
                end = start + close + 1;
            }

            return new ModuleAnnotation(
                new TextRange(string.Empty, new TextPosition(line, leading), new TextPosition(line, end - offset)),
                line,
                argument);
        }

        return null;
    }

    private static IReadOnlyList<string> SplitLines(string sourceText)
    {
        return sourceText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    private static bool Contains(TextRange range, TextPosition position)
    {
        if (position.Line < range.Start.Line || position.Line > range.End.Line)
        {
            return false;
        }

        if (position.Line == range.Start.Line && position.Character < range.Start.Character)
        {
            return false;
        }

        if (position.Line == range.End.Line && position.Character > range.End.Character)
        {
            return false;
        }

        return true;
    }

    private static bool SameRange(TextRange left, TextRange right)
    {
        return left.Start.Equals(right.Start) && left.End.Equals(right.End);
    }

    private readonly record struct ModuleAnnotation(TextRange Range, int StartLine, string Argument);
}
