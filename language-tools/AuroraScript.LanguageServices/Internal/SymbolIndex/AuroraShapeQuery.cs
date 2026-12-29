using AuroraScript.Compiler;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.LanguageServices.Features.Completion;
using AuroraScript.LanguageServices.Features.Definition;
using AuroraScript.LanguageServices.Features.Hover;
using AuroraScript.LanguageServices.Internal;
using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;
using System.Text;

namespace AuroraScript.LanguageServices.Internal.SymbolIndex;

internal static class AuroraShapeQuery
{
    public static CompletionResult GetFieldCompletions(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        Expression owner)
    {
        if (!TryGetShape(
                owner,
                module.Module,
                index,
                module.Path,
                out var shape))
        {
            return new CompletionResult(Array.Empty<CompletionItem>());
        }

        return GetFieldCompletions(shape, DocumentationLines(index, shape, module.Path));
    }

    public static CompletionResult GetFieldCompletionsForName(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        string ownerName,
        TextPosition position)
    {
        if (!TryGetShapeForName(
                ownerName,
                position,
                module.Module,
                index,
                module.Path,
                out var shape))
        {
            return new CompletionResult(Array.Empty<CompletionItem>());
        }

        return GetFieldCompletions(shape, DocumentationLines(index, shape, module.Path));
    }

    private static CompletionResult GetFieldCompletions(TypeDeclaration shape, string[] lines)
    {
        var items = new List<CompletionItem>(shape.Fields.Count);
        foreach (var field in shape.Fields)
        {
            var method = field.Method;
            items.Add(new CompletionItem(field.Name.Value,
                method == null ? CompletionItemKind.Property : CompletionItemKind.Method,
                method == null ? field.Type.DisplayName : FormatMethod(method),
                documentation: AmbientDocumentation.Read(lines, field.Range)?.Summary, readOnly: field.IsReadOnly));
        }
        return new CompletionResult(items);
    }

    private static string FormatMethod(FunctionTypeDeclaration method) =>
        CallableDisplay.Format("func", method.Name.Value, method.Signature);

    internal static void AppendFieldSignature(StringBuilder builder, TypeFieldDeclaration field)
    {
        if (field.Method is { } method)
            CallableDisplay.Append(builder, "func", method.Name.Value, method.Signature);
        else
            builder.Append(field.Type.DisplayName).Append(' ').Append(field.Name.Value);
    }

    public static bool TryGetFieldHover(
        ModuleDeclaration module,
        AstQueryContext context,
        AuroraWorkspaceIndex? index,
        string? sourcePath,
        out HoverResult hover)
    {
        hover = null!;
        if (!TryGetField(
                context,
                module,
                index,
                sourcePath,
                out var field,
                out var name))
        {
            return false;
        }

        hover = CreateFieldHover(field, name, DocumentationLines(index, field, sourcePath));
        return true;
    }

    internal static string[] DocumentationLines(AuroraWorkspaceIndex? index, AstNode node, string? path) =>
        index?.TryGetModule(GetDeclaringPath(node, path))?.DocumentationLines ?? Array.Empty<string>();

    internal static HoverResult CreateTypeHover(TypeDeclaration declaration, TextRange range, string[] lines)
    {
        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n');
        if (declaration.Access == MemberAccess.Export)
        {
            builder.Append("export ");
        }
        builder.Append("type ").Append(declaration.Name.Value).Append(" {\n");
        for (var i = 0; i < declaration.Fields.Count; i++)
        {
            builder.Append("    ");
            AuroraShapeQuery.AppendFieldSignature(builder, declaration.Fields[i]);
            builder.Append(';');
            if (AmbientDocumentation.Read(lines, declaration.Fields[i].Range)?.Summary is { } note)
                builder.Append(" // ").Append(note.Replace("\n", "\n    // "));
            builder.Append('\n');
        }
        builder.Append("}\n```");
        if (AmbientDocumentation.Read(lines, declaration.Range)?.Summary is { } summary)
            builder.Append("\n\n").Append(summary);
        return new HoverResult(builder.ToString(), range);
    }

    internal static HoverResult CreateFieldHover(TypeFieldDeclaration field, Token name, string[] lines)
    {
        var builder = new StringBuilder();
        builder.Append("```").Append(BuiltinTypeFormatter.MarkdownLanguageId).Append('\n');
        AppendFieldSignature(builder, field);
        builder.Append("\n```");
        if (AmbientDocumentation.Read(lines, field.Range)?.Summary is { } summary)
            builder.Append("\n\n").Append(summary);
        return new HoverResult(builder.ToString(), TextRange.FromSourceSpan(name.Range));
    }

    public static bool TryGetFieldDefinition(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        AstQueryContext context,
        out DefinitionLocation definition)
    {
        definition = null!;
        if (!TryGetField(
                context,
                module.Module,
                index,
                module.Path,
                out var field,
                out _))
        {
            return false;
        }

        var path = GetDeclaringPath(field, module.Path);
        definition = new DefinitionLocation(
            path,
            TextRange.FromSourceSpan(field.Name.Range));
        return true;
    }

    public static bool TryGetShape(
        Expression? expression,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeDeclaration shape)
    {
        shape = null!;
        if (!TryGetTypeReference(
                expression,
                useModule,
                index,
                usePath,
                out var reference,
                out var resolveModule,
                out var resolvePath))
        {
            return false;
        }

        return TryResolveType(
            resolveModule,
            reference,
            index,
            resolvePath,
            out shape);
    }

    public static bool TryResolveType(
        ModuleDeclaration module,
        TypeReference reference,
        AuroraWorkspaceIndex? index,
        string? modulePath,
        out TypeDeclaration declaration)
    {
        if (reference?.Declaration is TypeDeclaration { IsAnonymous: true } anonymous)
        {
            declaration = anonymous;
            return true;
        }
        declaration = null!;
        return reference != null && TryResolveScope(reference, index, ref module, ref modulePath) &&
            module.TryGetType(reference.Name, out declaration) &&
            (reference.Qualifier == null || declaration.Access == MemberAccess.Export);
    }

    internal static bool TryResolveScope(TypeReference reference, AuroraWorkspaceIndex? index,
        ref ModuleDeclaration module, ref string? path)
    {
        if (reference.Qualifier == null) return true;
        if (index == null || string.IsNullOrEmpty(path)) return false;
        var source = index.TryGetModule(path);
        if (source == null || !source.ImportsByAlias.TryGetValue(reference.QualifierName, out var import) ||
            index.TryGetModule(import.TargetPath) is not { } target) return false;
        module = target.Module;
        path = target.Path;
        return true;
    }

    private static bool TryGetShapeForName(
        string ownerName,
        TextPosition position,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeDeclaration shape)
    {
        shape = null!;
        if (!TryGetNameTypeAtPosition(
                ownerName,
                position,
                useModule,
                index,
                usePath,
                out var reference,
                out var resolveModule,
                out var resolvePath))
        {
            return false;
        }

        return TryResolveType(resolveModule, reference, index, resolvePath, out shape);
    }

    internal static bool TryGetField(
        AstQueryContext context,
        ModuleDeclaration module,
        AuroraWorkspaceIndex? index,
        string? sourcePath,
        out TypeFieldDeclaration field,
        out Token name)
    {
        field = null!;
        if (context.DestructuredKey is { } key)
        {
            name = key;
            return TryGetShape(context.DestructuredSource, module, index, sourcePath, out var owner) &&
                owner.TryGetField(key.Value, out field);
        }
        if (context.Expression is MapKeyValueExpression { Parent: MapExpression { ConstructedType: { } type } } entry)
        {
            name = entry.Key;
            return TryResolveType(module, type, index, sourcePath, out var owner) &&
                owner.TryGetField(name.Value, out field);
        }

        if (context.Expression is MapKeyValueExpression { Parent: MapExpression { Parent: TypedDocumentExpression document } } member)
        {
            name = member.Key;
            return TryGetShape(document, module, index, sourcePath, out var owner) &&
                owner.TryGetField(name.Value, out field);
        }

        name = null!;
        if (!context.IsOnPropertyName ||
            context.PropertyAccess?.Property is not NameExpression property ||
            !TryGetShape(context.PropertyAccess.Object, module, index, sourcePath, out var shape))
        {
            return false;
        }

        name = property.Identifier;
        return shape.TryGetField(name.Value, out field);
    }

    private static bool TryGetTypeReference(
        Expression? expression,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeReference reference,
        out ModuleDeclaration resolveModule,
        out string resolvePath)
    {
        reference = null!;
        resolveModule = useModule;
        resolvePath = usePath ?? string.Empty;
        if (expression != null)
        {
            var resolver = new ExpressionTypeResolver(
                useModule,
                workspace: index,
                modulePath: usePath);
            if (resolver.TryResolve(
                    expression,
                    out reference,
                    out resolveModule,
                    out resolvePath))
            {
                return true;
            }
        }

        switch (expression)
        {
            case MapExpression { ConstructedType: { } constructed }:
                reference = constructed;
                return true;
            case CheckExpression check:
                if (check.AssertedType == null)
                {
                    return false;
                }

                reference = check.AssertedType;
                return true;
            case NameExpression name:
                return TryGetNameType(name, useModule, index, usePath, out reference, out resolveModule, out resolvePath);
            case GetPropertyExpression getProperty when getProperty.Property is NameExpression property:
                if (!TryGetShape(
                        getProperty.Object,
                        useModule,
                        index,
                        usePath,
                        out var owner) ||
                    !owner.TryGetField(property.Identifier.Value, out var field))
                {
                    return false;
                }

                reference = field.Type;
                resolveModule = owner.Parent as ModuleDeclaration ?? useModule;
                resolvePath = GetDeclaringPath(owner, usePath);
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetNameTypeAtPosition(
        string identifier,
        TextPosition position,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeReference reference,
        out ModuleDeclaration resolveModule,
        out string resolvePath)
    {
        reference = null!;
        resolveModule = useModule;
        resolvePath = usePath ?? string.Empty;
        var function = FindEnclosingFunction(useModule, position);
        if (function != null &&
            TryGetNameTypeInFunction(identifier, function, useModule, index, usePath, out reference, out resolveModule, out resolvePath))
        {
            return true;
        }

        return false;
    }

    private static bool TryGetNameType(
        NameExpression name,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeReference reference,
        out ModuleDeclaration resolveModule,
        out string resolvePath)
    {
        reference = null!;
        resolveModule = useModule;
        resolvePath = usePath ?? string.Empty;
        var identifier = name.Identifier.Value;
        for (var node = name.Parent; node != null; node = node.Parent)
        {
            if (node is FunctionDeclaration function &&
                TryGetNameTypeInFunction(identifier, function, useModule, index, usePath, out reference, out resolveModule, out resolvePath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetNameTypeInFunction(
        string identifier,
        FunctionDeclaration function,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeReference reference,
        out ModuleDeclaration resolveModule,
        out string resolvePath)
    {
        reference = null!;
        resolveModule = useModule;
        resolvePath = usePath ?? string.Empty;
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            var parameter = function.Parameters[i];
            if (parameter.DeclaredType != null &&
                parameter.Name != null &&
                StringComparer.Ordinal.Equals(parameter.Name.Value, identifier))
            {
                reference = parameter.DeclaredType;
                return true;
            }
        }

        return TryFindVariableType(function.Body, identifier, function, useModule, index, usePath, out reference, out resolveModule, out resolvePath);
    }

    private static FunctionDeclaration? FindEnclosingFunction(ModuleDeclaration module, TextPosition position)
    {
        FunctionDeclaration? found = null;
        FindEnclosingFunction(module, position, ref found);
        return found;
    }

    private static void FindEnclosingFunction(AstNode? node, TextPosition position, ref FunctionDeclaration? found)
    {
        if (node == null)
        {
            return;
        }

        switch (node)
        {
            case FunctionDeclaration function when Contains(function.Range, position):
                found = function;
                FindEnclosingFunction(function.Body, position, ref found);
                return;
            case ModuleDeclaration module:
                for (var i = 0; i < module.Functions.Count; i++)
                {
                    FindEnclosingFunction(module.Functions[i], position, ref found);
                }

                for (var i = 0; i < module.Statements.Count; i++)
                {
                    FindEnclosingFunction(module.Statements[i], position, ref found);
                }

                return;
            case BlockStatement block:
                for (var i = 0; i < block.Functions.Count; i++)
                {
                    FindEnclosingFunction(block.Functions[i], position, ref found);
                }

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    FindEnclosingFunction(block.Statements[i], position, ref found);
                }

                return;
        }
    }

    private static bool Contains(SourceSpan range, TextPosition position)
    {
        var line = position.Line + 1;
        var column = position.Character + 1;
        if (line < range.StartLine || line > range.EndLine)
        {
            return false;
        }

        if (line == range.StartLine && column < range.StartColumn)
        {
            return false;
        }

        return line != range.EndLine || column <= range.EndColumn;
    }

    private static bool TryFindVariableType(
        AstNode? body,
        string identifier,
        FunctionDeclaration function,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeReference reference,
        out ModuleDeclaration resolveModule,
        out string resolvePath)
    {
        reference = null!;
        resolveModule = useModule;
        resolvePath = usePath ?? string.Empty;
        TypeReference? found = null;
        CollectVariableType(body, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
        if (found == null)
        {
            return false;
        }

        reference = found;
        return true;
    }

    private static void CollectVariableType(
        AstNode? node,
        string identifier,
        FunctionDeclaration function,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        ref TypeReference? found,
        ref ModuleDeclaration resolveModule,
        ref string resolvePath)
    {
        if (node == null)
        {
            return;
        }

        switch (node)
        {
            case VariableDeclaration { DeclaredType: { } type } typed when typed.Name?.Value == identifier:
                found = type;
                resolveModule = useModule;
                resolvePath = usePath ?? string.Empty;
                return;
            case VariableDeclaration variable
                when variable.Name != null &&
                    StringComparer.Ordinal.Equals(variable.Name.Value, identifier) &&
                    variable.Initializer != null &&
                    TryGetInitializerType(
                        variable.Initializer,
                        useModule,
                        index,
                        usePath,
                        out var initializerType,
                        out var initializerModule,
                        out var initializerPath):
                found = initializerType;
                resolveModule = initializerModule;
                resolvePath = initializerPath;
                CollectVariableType(variable.Initializer, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                return;
            case BlockStatement block:
                for (var i = 0; i < block.Statements.Count; i++)
                {
                    CollectVariableType(block.Statements[i], identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                }
                return;
            case SyncStatement sync:
                CollectVariableType(sync.Body, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                CollectVariableType(sync.Failed, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                return;
            case IfStatement ifStatement:
                CollectVariableType(ifStatement.Body, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                CollectVariableType(ifStatement.Else, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                return;
            case WhileStatement whileStatement:
                CollectVariableType(whileStatement.Body, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                return;
            case ForStatement forStatement:
                CollectVariableType(forStatement.Initializer, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                CollectVariableType(forStatement.Body, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                return;
            case TryStatement tryStatement:
                CollectVariableType(tryStatement.Body, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                CollectVariableType(tryStatement.CatchBody, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                CollectVariableType(tryStatement.FinallyBody, identifier, function, useModule, index, usePath, ref found, ref resolveModule, ref resolvePath);
                return;
        }
    }

    private static bool TryGetInitializerType(
        Expression initializer,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeReference reference,
        out ModuleDeclaration resolveModule,
        out string resolvePath)
    {
        reference = null!;
        resolveModule = useModule;
        resolvePath = usePath ?? string.Empty;
        switch (initializer)
        {
            case TypedDocumentExpression document:
                return new ExpressionTypeResolver(useModule, workspace: index, modulePath: usePath)
                    .TryResolve(document, out reference, out resolveModule, out resolvePath);
            case MapExpression { ConstructedType: { } constructed }:
                reference = constructed;
                return true;
            case CheckExpression check when check.AssertedType != null:
                reference = check.AssertedType;
                return true;
            case NewExpression newExpression when
                UnwrapCall(newExpression.Expression) is FunctionCallExpression { Target: NameExpression typeName }:
                reference = typeName.Identifier != null
                    ? new TypeReference(typeName.Identifier)
                    : null!;
                return reference != null;
            case FunctionCallExpression call:
                return TryGetCallReturnType(call, useModule, index, usePath, out reference, out resolveModule, out resolvePath);
            default:
                var unwrapped = UnwrapCall(initializer);
                return unwrapped != null &&
                    TryGetCallReturnType(unwrapped, useModule, index, usePath, out reference, out resolveModule, out resolvePath);
        }
    }

    private static FunctionCallExpression? UnwrapCall(Expression expression)
    {
        return expression switch
        {
            FunctionCallExpression call => call,
            NewExpression newExpression => newExpression.Expression as FunctionCallExpression ?? UnwrapCall(newExpression.Expression),
            _ => null
        };
    }

    private static bool TryGetCallReturnType(
        FunctionCallExpression call,
        ModuleDeclaration useModule,
        AuroraWorkspaceIndex? index,
        string? usePath,
        out TypeReference reference,
        out ModuleDeclaration resolveModule,
        out string resolvePath)
    {
        reference = null!;
        resolveModule = useModule;
        resolvePath = usePath ?? string.Empty;
        if (call.Target is NameExpression localName &&
            TryFindFunction(useModule, localName.Identifier.Value, out var function) &&
            function.ReturnType != null)
        {
            reference = function.ReturnType;
            return true;
        }

        if (call.Target is GetPropertyExpression
            {
                Object: NameExpression alias,
                Property: NameExpression member
            } &&
            index != null &&
            !string.IsNullOrEmpty(usePath))
        {
            var indexedModule = index.TryGetModule(usePath);
            if (indexedModule != null &&
                indexedModule.ImportsByAlias.TryGetValue(alias.Identifier.Value, out var import))
            {
                var target = index.TryGetModule(import.TargetPath);
                if (target != null &&
                    TryFindFunction(target.Module, member.Identifier.Value, out var imported) &&
                    imported.Access == MemberAccess.Export &&
                    imported.ReturnType != null)
                {
                    reference = imported.ReturnType;
                    resolveModule = target.Module;
                    resolvePath = target.Path;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryFindFunction(ModuleDeclaration module, string name, out FunctionDeclaration function)
    {
        function = null!;
        for (var i = 0; i < module.Functions.Count; i++)
        {
            if (module.Functions[i].Name != null &&
                StringComparer.Ordinal.Equals(module.Functions[i].Name.Value, name))
            {
                function = module.Functions[i];
                return true;
            }
        }

        return TryFindFunction(module.Statements, name, out function);
    }

    private static bool TryFindFunction(IReadOnlyList<AstNode> nodes, string name, out FunctionDeclaration function)
    {
        function = null!;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (TryFindFunction(nodes[i], name, out function))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindFunction(AstNode? node, string name, out FunctionDeclaration function)
    {
        function = null!;
        switch (node)
        {
            case FunctionDeclaration candidate when candidate.Name != null &&
                StringComparer.Ordinal.Equals(candidate.Name.Value, name):
                function = candidate;
                return true;
            case FunctionDeclaration candidate:
                return TryFindFunction(candidate.Body, name, out function);
            case BlockStatement block:
                return TryFindFunction(block.Functions, name, out function) ||
                    TryFindFunction(block.Statements, name, out function);
            default:
                return false;
        }
    }

    private static string GetDeclaringPath(AstNode node, string? fallback)
    {
        if (node is TypeFieldDeclaration field &&
            field.Parent is TypeDeclaration parentType)
        {
            node = parentType;
        }

        if (node is TypeDeclaration type &&
            type.Parent is ModuleDeclaration module &&
            !string.IsNullOrEmpty(module.Source.FullPath))
        {
            return AuroraWorkspaceIndex.NormalizePath(module.Source.FullPath);
        }

        if (!string.IsNullOrEmpty(node.FileName))
        {
            return AuroraWorkspaceIndex.NormalizePath(node.FileName);
        }

        return fallback ?? string.Empty;
    }
}
