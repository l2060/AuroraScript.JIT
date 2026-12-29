using AuroraScript.Compiler;
using AuroraScript.Compiler.Backend;
using AuroraScript.Core;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.GlobalDeclarations;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Features.Completion;
using AuroraScript.LanguageServices.Features.Definition;
using AuroraScript.LanguageServices.Features.Hover;
using AuroraScript.LanguageServices.Features.SignatureHelp;
using AuroraScript.LanguageServices.Internal.SymbolIndex;
using AuroraScript.LanguageServices.Parsing;
using AuroraScript.LanguageServices.Text;
using AuroraScript.LanguageServices.Workspace;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Text;

namespace AuroraScript.LanguageServices.Internal;

internal sealed class AmbientContractCatalog
{
    public static readonly AmbientContractCatalog Empty = new(GlobalDeclarationIndex.Empty);

    public AmbientContractCatalog(GlobalDeclarationIndex index) => Index = index;

    public GlobalDeclarationIndex Index { get; }

    public bool TryGetRoot(string name, out GlobalDeclarationInfo declaration)
    {
        return Index.TryGet(name, out declaration);
    }

    public bool TryGetContainer(string name, out AmbientDeclaration declaration)
    {
        declaration = null!;
        if (!Index.TryGet(name, out var info) || info.Symbol is not AmbientDeclaration type) return false;
        declaration = type;
        return true;
    }

    public bool TryGetFunctionType(
        string name,
        out FunctionTypeDeclaration declaration)
    {
        return Index.CallableTypes.TryGetValue(name, out declaration!);
    }

    public bool TryGetMember(
        string ownerName,
        string memberName,
        bool instanceMembers,
        out AmbientMemberDeclaration member)
    {
        member = null!;
        if (!TryGetContainer(ownerName, out var container))
        {
            return false;
        }

        for (var i = 0; i < container.Members.Count; i++)
        {
            var candidate = container.Members[i];
            if (candidate.Kind == AmbientMemberKind.Constructor)
            {
                continue;
            }

            if (!MatchesRequestedSpace(candidate.IsStatic, instanceMembers))
            {
                continue;
            }

            if (StringComparer.Ordinal.Equals(candidate.Name.Value, memberName))
            {
                member = candidate;
                return true;
            }
        }

        return false;
    }

    public bool TryGetConstructor(string className, out AmbientMemberDeclaration constructor)
    {
        constructor = null!;
        if (!TryGetContainer(className, out var container) ||
            container.Kind != AmbientDeclarationKind.Type)
        {
            return false;
        }

        for (var i = 0; i < container.Members.Count; i++)
        {
            if (container.Members[i].Kind == AmbientMemberKind.Constructor)
            {
                constructor = container.Members[i];
                return true;
            }
        }

        return false;
    }

    public IEnumerable<AmbientMemberDeclaration> GetMembers(string ownerName, bool instanceMembers)
    {
        if (TryGetContainer(ownerName, out var container))
        {
            for (var i = 0; i < container.Members.Count; i++)
            {
                var member = container.Members[i];
                if (member.Kind == AmbientMemberKind.Constructor)
                {
                    continue;
                }

                if (MatchesRequestedSpace(member.IsStatic, instanceMembers))
                {
                    yield return member;
                }
            }

        }
    }

    private static bool MatchesRequestedSpace(bool isStatic, bool instanceMembers)
    {
        return isStatic == !instanceMembers;
    }
}

internal static class AmbientDeclarationQuery
{
    public static CompletionResult GetRootCompletions(AmbientContractCatalog catalog)
    {
        var items = new List<CompletionItem>();
        foreach (var declaration in catalog.Index.Declarations.Values)
        {
            items.Add(ToRootCompletion(declaration));
        }

        return new CompletionResult(items);
    }

    public static CompletionResult GetMemberCompletions(
        AmbientContractCatalog catalog,
        string ownerName,
        bool instanceMembers)
    {
        var items = new List<CompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in catalog.GetMembers(ownerName, instanceMembers))
        {
            if (!seen.Add(member.Name.Value))
            {
                continue;
            }

            items.Add(ToMemberCompletion(member, instanceMembers));
        }

        return new CompletionResult(items);
    }

    internal static HoverResult? DeclarationHover(AmbientContractCatalog catalog, string path, TextPosition position)
    {
        foreach (var root in catalog.Index.Declarations.Values)
        {
            if (!ScriptPath.Comparer.Equals(root.FilePath, path) || !root.DeclarationRange.Contains(position)) continue;
            if (root.NameRange.Contains(position))
                return new HoverResult(FormatRoot(root, catalog), TextRange.FromSourceSpan(root.NameRange));
            foreach (var member in root.Members)
                if (member.Name.Range.Contains(position))
                    return new HoverResult(FormatMember(root.Name, member, single: true), TextRange.FromSourceSpan(member.Name.Range));
        }
        return null;
    }

    public static bool TryGetHover(
        AmbientContractCatalog catalog,
        AuroraModuleIndex module,
        AstQueryContext context,
        TextPosition position,
        out HoverResult hover,
        AuroraWorkspaceIndex? index = null,
        BuiltinApiCatalog? builtins = null)
    {
        hover = null!;
        if (!TryMatchSymbol(
                catalog,
                module,
                context,
                position,
                out var ownerName,
                out var name,
                out var instanceMembers,
                out var range,
                index,
                builtins))
        {
            return false;
        }

        return TryGetHover(catalog, ownerName, name, instanceMembers, range, out hover);
    }

    public static bool TryGetHover(
        AmbientContractCatalog catalog,
        string? ownerName,
        string name,
        bool instanceMembers,
        TextRange range,
        out HoverResult hover)
    {
        hover = null!;
        if (string.IsNullOrEmpty(ownerName))
        {
            if (!catalog.TryGetRoot(name, out var root))
            {
                return false;
            }

            hover = new HoverResult(FormatRoot(root, catalog), range);
            return true;
        }

        if (catalog.TryGetMember(ownerName, name, instanceMembers, out var member))
        {
            hover = new HoverResult(FormatMember(ownerName, member), range);
            return true;
        }

        return false;
    }

    public static bool TryGetDefinition(
        AmbientContractCatalog catalog,
        AuroraModuleIndex module,
        AstQueryContext context,
        TextPosition position,
        out DefinitionLocation definition,
        AuroraWorkspaceIndex? index = null,
        BuiltinApiCatalog? builtins = null)
    {
        definition = null!;
        if (!TryMatchSymbol(
                catalog,
                module,
                context,
                position,
                out var ownerName,
                out var name,
                out var instanceMembers,
                out _,
                index,
                builtins))
        {
            return false;
        }

        if (string.IsNullOrEmpty(ownerName))
        {
            if (catalog.TryGetRoot(name, out var root))
            {
                definition = new DefinitionLocation(root.FilePath, TextRange.FromSourceSpan(root.NameRange));
                return true;
            }

            if (catalog.TryGetContainer(name, out var container))
            {
                definition = new DefinitionLocation(
                    container.Name.Range.FileName,
                    TextRange.FromSourceSpan(container.Name.Range));
                return true;
            }

            return false;
        }

        if (catalog.TryGetMember(ownerName, name, instanceMembers, out var member))
        {
            if (!catalog.TryGetRoot(ownerName, out var owner))
            {
                return false;
            }

            if (member.NextOverload != null && context.Call is { } call && call.Target == context.PropertyAccess)
            {
                var resolver = new ExpressionTypeResolver(module.Module, builtins, catalog, index, module.Path);
                if (resolver.SelectOverload(member, call) is not { } selected) return false;
                member = selected;
            }
            definition = new DefinitionLocation(owner.FilePath, TextRange.FromSourceSpan(member.Name.Range));
            return true;
        }

        return false;
    }

    public static SignatureHelpResult? TryGetSignatureHelp(
        AmbientContractCatalog catalog,
        AuroraModuleIndex module,
        AstQueryContext context,
        TextPosition position,
        ExpressionTypeResolver typeResolver)
    {
        var call = context.Call;
        if (call == null)
        {
            return null;
        }

        AmbientMemberDeclaration? callable = null;
        string callableName;
        if (context.NewExpression != null &&
            call.Target is NameExpression constructorName &&
            catalog.TryGetConstructor(constructorName.Identifier.Value, out var constructor))
        {
            callable = constructor;
            callableName = constructorName.Identifier.Value;
        }
        else if (call.Target is GetPropertyExpression
        {
            Object: var receiver,
            Property: NameExpression member
        })
        {
            var owner = receiver as NameExpression;
            if (owner != null &&
                !typeResolver.IsSourceDefinedReference(owner) &&
                catalog.TryGetMember(owner.Identifier.Value, member.Identifier.Value, instanceMembers: false, out var staticMember) &&
                staticMember.Kind == AmbientMemberKind.Function)
            {
                callable = staticMember;
                callableName = member.Identifier.Value;
            }
            else if (typeResolver.TryResolve(
                        receiver,
                        out var resolvedType,
                        out _,
                        out _) &&
                catalog.TryGetRoot(resolvedType.Name, out _) &&
                catalog.TryGetMember(resolvedType.Name, member.Identifier.Value, instanceMembers: true, out var resolvedMember) &&
                resolvedMember.Kind == AmbientMemberKind.Function)
            {
                callable = resolvedMember;
                callableName = member.Identifier.Value;
            }
            else if (owner != null &&
                TryGetConstructedClassName(module, owner.Identifier.Value, position, out var className) &&
                catalog.TryGetMember(className, member.Identifier.Value, instanceMembers: true, out var instanceMember) &&
                instanceMember.Kind == AmbientMemberKind.Function)
            {
                callable = instanceMember;
                callableName = member.Identifier.Value;
            }
            else
            {
                return null;
            }
        }
        else if (call.Target is NameExpression functionName &&
            catalog.TryGetRoot(functionName.Identifier.Value, out var root) &&
            root.FunctionSignature is { } signature &&
            !typeResolver.IsSourceDefinedReference(functionName))
        {
            return CallableDisplay.Help("declare func", root.Name, signature, call, position, root.Documentation?.Summary);
        }
        else
        {
            return null;
        }

        if (callable.Kind == AmbientMemberKind.Constructor)
            return CallableDisplay.Help("constructor", string.Empty, callable.Signature, call, position, SignatureDocs(callable));
        if (callable.NextOverload == null)
            return CallableDisplay.Help("func", callableName, callable.Signature, call, position, SignatureDocs(callable));

        var selected = typeResolver.SelectOverload(callable, call);
        var signatures = new List<SignatureInformation>();
        var active = 0;
        for (var candidate = callable; candidate != null; candidate = candidate.NextOverload)
        {
            if (candidate == selected) active = signatures.Count;
            signatures.Add(CallableDisplay.Information("func", callableName, candidate.Signature, SignatureDocs(candidate)));
        }
        var parameter = BuiltinQuery.GetActiveParameter(call, position);
        if (selected?.Parameters is { Count: > 0 } parameters && parameters[^1].IsSpreadOperator)
            parameter = Math.Min(parameter, parameters.Count - 1);
        return new SignatureHelpResult(signatures, active, parameter);
    }

    public static bool TryGetConstructedClassName(
        AuroraModuleIndex module,
        string ownerName,
        TextPosition position,
        out string className)
    {
        className = string.Empty;
        var localIndex = module.Locals;
        foreach (var symbol in localIndex.GetVisibleSymbols(position))
        {
            if (!StringComparer.Ordinal.Equals(symbol.Name, ownerName) ||
                !symbol.HasDeclarationRange)
            {
                continue;
            }

            if (TryGetNewClassName(module.Module, ownerName, symbol.DeclarationRange, out className))
            {
                return true;
            }
        }

        if (module.Symbols.TryGetValue(ownerName, out var moduleSymbol) &&
            TryGetNewClassName(module.Module, ownerName, moduleSymbol.NameRange, out className))
        {
            return true;
        }

        return false;
    }

    private static bool TryMatchSymbol(
        AmbientContractCatalog catalog,
        AuroraModuleIndex module,
        AstQueryContext context,
        TextPosition position,
        out string? ownerName,
        out string name,
        out bool instanceMembers,
        out TextRange range,
        AuroraWorkspaceIndex? index,
        BuiltinApiCatalog? builtins)
    {
        ownerName = null;
        name = string.Empty;
        instanceMembers = false;
        range = default;
        var localIndex = module.Locals;
        if (context.TypeReference != null)
        {
            name = context.TypeReference.Value;
            range = TextRange.FromSourceSpan(context.TypeReference.Range);
            return catalog.TryGetRoot(name, out _) ||
                catalog.TryGetContainer(name, out _);
        }

        if (context.PropertyAccess != null &&
            context.IsOnPropertyName &&
            context.PropertyAccess.Property is NameExpression property)
        {
            range = TextRange.FromSourceSpan(property.Identifier.Range);
            name = property.Identifier.Value;
            var receiver = context.PropertyAccess.Object;
            var owner = receiver as NameExpression;
            if (owner != null &&
                StringComparer.Ordinal.Equals(owner.Identifier.Value, "global") &&
                !IsShadowed(module, localIndex, position, "global"))
            {
                return catalog.TryGetRoot(name, out _);
            }

            if (owner != null &&
                !IsShadowed(module, localIndex, position, owner.Identifier.Value) &&
                catalog.TryGetRoot(owner.Identifier.Value, out _))
            {
                ownerName = owner.Identifier.Value;
                return true;
            }

            var resolver = new ExpressionTypeResolver(
                module.Module,
                builtins: builtins,
                ambient: catalog,
                workspace: index,
                modulePath: module.Path);
            if (resolver.TryResolve(
                    context.PropertyAccess.Object,
                    out var resolvedType,
                    out _,
                    out _) &&
                catalog.TryGetRoot(resolvedType.Name, out _))
            {
                ownerName = resolvedType.Name;
                instanceMembers = true;
                return true;
            }

            if (owner != null &&
                TryGetConstructedClassName(module, owner.Identifier.Value, position, out var className) &&
                catalog.TryGetRoot(className, out _))
            {
                ownerName = className;
                instanceMembers = true;
                return true;
            }

            return false;
        }

        if (context.PropertyAccess != null &&
            context.IsOnPropertyOwner &&
            context.PropertyAccess.Object is NameExpression ownerToken &&
            !IsShadowed(module, localIndex, position, ownerToken.Identifier.Value))
        {
            name = ownerToken.Identifier.Value;
            range = TextRange.FromSourceSpan(ownerToken.Identifier.Range);
            return catalog.TryGetRoot(name, out _);
        }

        if (context.Name != null &&
            !IsShadowed(module, localIndex, position, context.Name.Identifier.Value))
        {
            name = context.Name.Identifier.Value;
            range = TextRange.FromSourceSpan(context.Name.Identifier.Range);
            return catalog.TryGetRoot(name, out _);
        }

        return false;
    }

    public static bool IsShadowed(
        AuroraModuleIndex module,
        AuroraLocalSymbolIndex localIndex,
        TextPosition position,
        string name)
    {
        foreach (var symbol in localIndex.GetVisibleSymbols(position))
        {
            if (StringComparer.Ordinal.Equals(symbol.Name, name))
            {
                return true;
            }
        }

        return module.Symbols.ContainsKey(name) ||
            module.ImportsByAlias.ContainsKey(name);
    }

    private static CompletionItem ToRootCompletion(GlobalDeclarationInfo declaration)
    {
        return declaration.Kind switch
        {
            GlobalDeclarationKind.Function => new CompletionItem(
                declaration.Name,
                CompletionItemKind.Function,
                "declared function",
                documentation: declaration.Documentation?.Summary,
                readOnly: true),
            GlobalDeclarationKind.Type => new CompletionItem(
                declaration.Name,
                CompletionItemKind.Type,
                "declared type",
                documentation: declaration.Documentation?.Summary,
                readOnly: true),
            GlobalDeclarationKind.Const => new CompletionItem(
                declaration.Name,
                CompletionItemKind.Constant,
                "declared const",
                documentation: declaration.Documentation?.Summary,
                readOnly: true),
            _ => new CompletionItem(
                declaration.Name,
                CompletionItemKind.Variable,
                "declared var",
                documentation: declaration.Documentation?.Summary,
                readOnly: false)
        };
    }

    private static CompletionItem ToMemberCompletion(AmbientMemberDeclaration member, bool instanceMembers)
    {
        var readOnly = member.Kind == AmbientMemberKind.Const;
        var kind = member.Kind == AmbientMemberKind.Function
            ? (instanceMembers ? CompletionItemKind.Method : CompletionItemKind.Function)
            : member.Kind == AmbientMemberKind.Const
                ? CompletionItemKind.Constant
                : CompletionItemKind.Property;
        var detail = member.Kind == AmbientMemberKind.Function
            ? (instanceMembers ? "instance method" : "static function")
            : member.Kind == AmbientMemberKind.Const
                ? (instanceMembers ? "instance const" : "static const")
                : (instanceMembers ? "instance field" : "static field");
        return new CompletionItem(member.Name.Value, kind, detail, FormatMember(string.Empty, member), readOnly);
    }

    private static string FormatRoot(GlobalDeclarationInfo root, AmbientContractCatalog catalog)
    {
        if (catalog.TryGetFunctionType(root.Name, out var functionType))
            return WrapCode(CallableDisplay.Format("declare type", root.Name, functionType.Signature) + ";") + Documentation(root.Documentation);
        if (root.FunctionSignature is { } signature)
            return WrapCode(CallableDisplay.Format("declare func", root.Name, signature) + ";") + Documentation(root.Documentation);

        return WrapCode(root.Kind switch
        {
            GlobalDeclarationKind.Function => "declare func " + root.Name,
            GlobalDeclarationKind.Const => "declare const " + root.Name,
            GlobalDeclarationKind.Type => "declare type " + root.Name,
            _ => "declare var " + root.Name
        }) + Documentation(root.Documentation);
    }

    private static string FormatMember(string ownerName, AmbientMemberDeclaration member, bool single = false)
    {
        if (member.Kind == AmbientMemberKind.Constructor)
        {
            var constructor = CallableDisplay.Format("constructor", string.Empty, member.Signature);
            if (string.IsNullOrEmpty(ownerName))
            {
                return WrapCode(constructor) + Documentation(member.Documentation, member);
            }

            return WrapCode(BuiltinTypeFormatter.FormatDeclareType(ownerName, constructor)) + Documentation(member.Documentation, member);
        }

        if (member.Kind == AmbientMemberKind.Function)
        {
            var prefix = member.IsStatic ? "static " : string.Empty;
            var signatures = new StringBuilder();
            for (var candidate = member; candidate != null; candidate = candidate.NextOverload)
            {
                if (signatures.Length != 0) signatures.Append("\n\n");
                signatures.Append(WrapCode(prefix + CallableDisplay.Format("func", member.Name.Value, candidate.Signature)));
                signatures.Append(Documentation(candidate.Documentation, candidate));
                if (single) break;
            }
            return signatures.ToString();
        }

        var builder = new StringBuilder();
        if (member.IsStatic)
        {
            builder.Append("static ");
        }

        builder.Append(member.Kind == AmbientMemberKind.Const ? "const " : string.Empty);
        if (member.ReturnType != null)
        {
            builder.Append(member.ReturnType.DisplayName).Append(' ');
        }

        builder.Append(member.Name.Value);
        if (member.HasConstantValue) builder.Append(" = ").Append(NativeLiteral.Format(member.ConstantValue));
        return WrapCode(builder.ToString()) + Documentation(member.Documentation, member);
    }

    private static string? SignatureDocs(AmbientMemberDeclaration member) =>
        member.Documentation == null ? null : Documentation(member.Documentation, member).TrimStart();

    private static string Documentation(AmbientDocumentation? doc, AmbientMemberDeclaration? member = null)
    {
        if (doc == null) return string.Empty;
        var text = new StringBuilder();
        if (doc.Summary != null) text.Append("\n\n").Append(doc.Summary);
        if (member != null)
            foreach (var parameter in member.Parameters)
                if (doc.Parameter(parameter.Name.Value) is { } description)
                    text.Append("\n\n`").Append(parameter.Name.Value).Append("` — ").Append(description);
        if (doc.Returns != null) text.Append("\n\n**Returns** — ").Append(doc.Returns);
        return text.ToString();
    }

    private static string WrapCode(string signature)
    {
        return "```" + BuiltinTypeFormatter.MarkdownLanguageId + "\n" + signature + "\n```";
    }

    private static bool TryGetNewClassName(
        ModuleDeclaration module,
        string variableName,
        TextRange declarationRange,
        out string className)
    {
        className = string.Empty;
        if (!TryFindInitializer(module, variableName, declarationRange, out var initializer))
        {
            return false;
        }

        if (initializer is NewExpression { Expression.Target: NameExpression typeName })
        {
            className = typeName.Identifier.Value;
            return !string.IsNullOrEmpty(className);
        }

        return false;
    }

    private static bool TryFindInitializer(
        ModuleDeclaration module,
        string variableName,
        TextRange declarationRange,
        out Expression initializer)
    {
        return TryFindInitializer(module.Statements, variableName, declarationRange, out initializer) ||
            TryFindInitializer(module.Functions, variableName, declarationRange, out initializer);
    }

    private static bool TryFindInitializer(
        IReadOnlyList<AstNode> nodes,
        string variableName,
        TextRange declarationRange,
        out Expression initializer)
    {
        initializer = null!;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (TryFindInitializer(nodes[i], variableName, declarationRange, out initializer))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindInitializer(
        AstNode? node,
        string variableName,
        TextRange declarationRange,
        out Expression initializer)
    {
        initializer = null!;
        switch (node)
        {
            case VariableDeclaration variable when variable.Name != null &&
                StringComparer.Ordinal.Equals(variable.Name.Value, variableName) &&
                SameRange(TextRange.FromSourceSpan(variable.Name.Range), declarationRange) &&
                variable.Initializer != null:
                initializer = variable.Initializer;
                return true;
            case FunctionDeclaration function:
                return TryFindInitializer(function.Body, variableName, declarationRange, out initializer);
            case BlockStatement block:
                return TryFindInitializer(block.Statements, variableName, declarationRange, out initializer) ||
                    TryFindInitializer(block.Functions, variableName, declarationRange, out initializer);
            case SyncStatement sync:
                return TryFindInitializer(sync.Body, variableName, declarationRange, out initializer) ||
                    TryFindInitializer(sync.Failed, variableName, declarationRange, out initializer);
            case IfStatement ifStatement:
                return TryFindInitializer(ifStatement.Body, variableName, declarationRange, out initializer) ||
                    TryFindInitializer(ifStatement.Else, variableName, declarationRange, out initializer);
            case SwitchStatement selection:
                foreach (var arm in selection.Arms)
                    if (TryFindInitializer(arm.Body, variableName, declarationRange, out initializer)) return true;
                return false;
            case WhileStatement whileStatement:
                return TryFindInitializer(whileStatement.Body, variableName, declarationRange, out initializer);
            case ForStatement forStatement:
                return TryFindInitializer(forStatement.Initializer, variableName, declarationRange, out initializer) ||
                    TryFindInitializer(forStatement.Body, variableName, declarationRange, out initializer);
            default:
                return false;
        }
    }

    private static bool SameRange(TextRange left, TextRange right)
    {
        return left.Start.Equals(right.Start) && left.End.Equals(right.End);
    }
}
