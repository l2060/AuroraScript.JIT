using AuroraScript.Compiler;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.LanguageServices.Features.References;
using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Internal.SymbolIndex;

internal static class AuroraReferenceResolver
{
    public static IReadOnlyList<ReferenceLocation> Resolve(
        AuroraWorkspaceIndex index,
        string path,
        TextPosition position,
        bool includeDeclaration,
        bool documentOnly = false,
        bool forRename = false)
    {
        var module = index.TryGetModule(path);
        if (module == null)
        {
            return Array.Empty<ReferenceLocation>();
        }

        var localIndex = module.Locals;
        if (localIndex.TryGetReferences(position, includeDeclaration, out var localReferences))
        {
            return localReferences;
        }

        if (FieldAt(index, module, position) is { } field)
            return FieldReferences(index, field, includeDeclaration, documentOnly ? module : null);

        if (!TryResolveTarget(index, module, position, out var target))
        {
            // An untyped object can escape through an alias. Direct references
            // are useful for navigation, but cannot prove a rename is complete.
            if (!forRename && AstQuery.Find(module.Module, position) is { } context &&
                AuroraObjectMemberIndex.LiteralMember(module, context) is { } literal)
            {
                var matches = new List<ReferenceLocation>();
                foreach (var (key, site) in module.Bindings.Members)
                {
                    if (key.Value != literal.Key.Value || (!includeDeclaration && site == literal)) continue;
                    if (AuroraObjectMemberIndex.LiteralMember(module, MemberContext(key, site)) == literal)
                        matches.Add(new ReferenceLocation(module.Path, TextRange.FromSourceSpan(key.Range)));
                }
                return matches;
            }
            return Array.Empty<ReferenceLocation>();
        }

        var references = new List<ReferenceLocation>();
        if (includeDeclaration && (!documentOnly || PathComparer.Equals(target.Symbol.FilePath, module.Path)))
        {
            references.Add(ToReference(target.Symbol));
        }

        if (documentOnly)
            CollectModuleReferences(index, module, target, references);
        else
            foreach (var current in index.Modules.Values)
                CollectModuleReferences(index, current, target, references);

        return references;
    }

    internal static TypeFieldDeclaration? FieldAt(AuroraWorkspaceIndex index, AuroraModuleIndex module,
        TextPosition position)
    {
        foreach (var type in module.Module.Types)
            foreach (var field in type.Fields)
                if (field.Name.Range.Contains(position)) return field;
        var context = AstQuery.Find(module.Module, position);
        return context != null && AuroraShapeQuery.TryGetField(context, module.Module, index, module.Path,
            out var member, out _) ? member : null;
    }

    private static List<ReferenceLocation> FieldReferences(AuroraWorkspaceIndex index, TypeFieldDeclaration field,
        bool includeDeclaration, AuroraModuleIndex? document)
    {
        var result = new List<ReferenceLocation>();
        if (includeDeclaration && (document == null || PathComparer.Equals(document.Path, field.Name.Range.FileName)))
            result.Add(new ReferenceLocation(field.Name.Range.FileName, TextRange.FromSourceSpan(field.Name.Range)));
        if (document != null)
            CollectFields(document);
        else
            foreach (var module in index.Modules.Values) CollectFields(module);
        return result;

        void CollectFields(AuroraModuleIndex module)
        {
            foreach (var (key, site) in module.Bindings.Members)
            {
                if (key.Value != field.Name.Value) continue;
                var context = MemberContext(key, site);
                if (AuroraShapeQuery.TryGetField(context, module.Module, index, module.Path, out var found, out _) &&
                    ReferenceEquals(found, field))
                    result.Add(new ReferenceLocation(module.Path, TextRange.FromSourceSpan(key.Range)));
            }
        }
    }

    private static AstQueryContext MemberContext(Token key, Expression site) => new()
    {
        Expression = site,
        PropertyAccess = site as PropertyAccessExpression,
        IsOnPropertyName = site is PropertyAccessExpression,
        DestructuredKey = site is ObjectDestructuringPattern ? key : null
    };

    internal static AuroraSymbolInfo? ResolveType(AuroraWorkspaceIndex index, AuroraModuleIndex module, Token name, Token? qualifier)
    {
        if (qualifier == null)
            return module.Symbols.TryGetValue(name.Value, out var local) && local.Kind == AuroraSymbolKind.Type ? local : null;
        return module.ImportsByAlias.TryGetValue(qualifier.Value, out var import) &&
            index.TryGetModule(import.TargetPath) is { } imported &&
            imported.Exports.TryGetValue(name.Value, out var exported) && exported.Kind == AuroraSymbolKind.Type ? exported : null;
    }

    private static bool TryResolveTarget(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        TextPosition position,
        out AuroraResolvedSymbol target)
    {
        target = null!;

        if (TryResolveModuleDeclaration(module, position, out var declared))
        {
            target = AuroraResolvedSymbol.FromSymbol(declared);
            return true;
        }

        if (TryResolveImportAlias(module, position, out var declaredImportAlias, out var importAliasSymbol))
        {
            target = AuroraResolvedSymbol.FromImportAlias(declaredImportAlias, importAliasSymbol);
            return true;
        }

        var context = AstQuery.Find(module.Module, position);
        if (context == null)
        {
            return false;
        }

        if (context.TypeReference != null &&
            ResolveType(index, module, context.TypeReference, context.TypeQualifier) is { } type)
        {
            if (context.TypeQualifier?.Range.Contains(position) == true)
            {
                var alias = module.ImportsByAlias[context.TypeQualifier.Value];
                return TryResolveTarget(index, module, alias.AliasRange.Start, out target);
            }
            target = AuroraResolvedSymbol.FromSymbol(type);
            return true;
        }

        if (context.PropertyAccess != null &&
            context.IsOnPropertyName &&
            !module.IsLocalReceiver(context.PropertyAccess) &&
            TryResolveImportedMember(index, module, context.PropertyAccess, out var imported))
        {
            target = AuroraResolvedSymbol.FromSymbol(imported);
            return true;
        }

        if (context.PropertyAccess != null && context.IsOnPropertyName)
        {
            return false;
        }

        if (context.Name == null)
        {
            return false;
        }

        var name = context.Name.Identifier.Value;
        if (module.Symbols.TryGetValue(name, out var local))
        {
            target = AuroraResolvedSymbol.FromSymbol(local);
            return true;
        }

        if (module.ImportsByAlias.TryGetValue(name, out var importAlias))
        {
            target = AuroraResolvedSymbol.FromImportAlias(importAlias, new AuroraSymbolInfo(
                importAlias.Alias,
                AuroraSymbolKind.ImportAlias,
                module.Module.Source.ModulePath,
                module.Path,
                importAlias.AliasRange,
                exported: false));
            return true;
        }

        if (TryResolveIncludedExport(index, module, name, out var included))
        {
            target = AuroraResolvedSymbol.FromSymbol(included);
            return true;
        }

        return false;
    }

    private static bool TryResolveModuleDeclaration(
        AuroraModuleIndex module,
        TextPosition position,
        out AuroraSymbolInfo symbol)
    {
        foreach (var candidate in module.Symbols.Values)
        {
            if (Contains(candidate.NameRange, position))
            {
                symbol = candidate;
                return true;
            }
        }

        symbol = null!;
        return false;
    }

    private static bool TryResolveImportAlias(
        AuroraModuleIndex module,
        TextPosition position,
        out AuroraImportInfo importAlias,
        out AuroraSymbolInfo symbol)
    {
        foreach (var candidate in module.ImportsByAlias.Values)
        {
            if (!Contains(candidate.AliasRange, position))
            {
                continue;
            }

            importAlias = candidate;
            symbol = new AuroraSymbolInfo(
                candidate.Alias,
                AuroraSymbolKind.ImportAlias,
                module.Module.Source.ModulePath,
                module.Path,
                candidate.AliasRange,
                exported: false);
            return true;
        }

        importAlias = null!;
        symbol = null!;
        return false;
    }

    private static void CollectModuleReferences(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        AuroraResolvedSymbol target,
        List<ReferenceLocation> references)
    {
        if (target.Symbol.Kind == AuroraSymbolKind.Type || target.ImportAlias != null)
        {
            foreach (var type in module.Bindings.Types)
            {
                var token = target.ImportAlias == null ? type.Token : type.Qualifier;
                if (token == null || token.Value != target.Symbol.Name) continue;
                if (target.ImportAlias != null ? module.Path == target.Symbol.FilePath :
                    ResolveType(index, module, type.Token, type.Qualifier) == target.Symbol)
                    references.Add(new ReferenceLocation(module.Path, TextRange.FromSourceSpan(token.Range)));
            }
            if (target.Symbol.Kind == AuroraSymbolKind.Type) return;
        }
        var collector = new Collector(index, module, target, references, module.Locals);
        collector.Visit(module.Module);
    }

    private static bool TryResolveImportedMember(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        PropertyAccessExpression propertyAccess,
        out AuroraSymbolInfo symbol)
    {
        symbol = null!;
        if (propertyAccess.Object is not NameExpression alias ||
            propertyAccess.Property is not NameExpression property)
        {
            return false;
        }

        if (!module.ImportsByAlias.TryGetValue(alias.Identifier.Value, out var import))
        {
            return false;
        }

        var targetModule = index.TryGetModule(import.TargetPath);
        return targetModule != null && targetModule.Exports.TryGetValue(property.Identifier.Value, out symbol!);
    }

    private static bool TryResolveIncludedExport(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        string name,
        out AuroraSymbolInfo symbol)
    {
        var visited = new HashSet<string>(PathComparer);
        return TryResolveIncludedExport(index, module, name, visited, out symbol);
    }

    private static bool TryResolveIncludedExport(
        AuroraWorkspaceIndex index,
        AuroraModuleIndex module,
        string name,
        HashSet<string> visited,
        out AuroraSymbolInfo symbol)
    {
        symbol = null!;
        if (!visited.Add(module.Path))
        {
            return false;
        }

        for (var i = 0; i < module.Includes.Count; i++)
        {
            var include = module.Includes[i];
            var includedModule = index.TryGetModule(include.TargetPath);
            if (includedModule == null)
            {
                continue;
            }

            if (includedModule.Exports.TryGetValue(name, out symbol!))
            {
                return true;
            }

            if (TryResolveIncludedExport(index, includedModule, name, visited, out symbol))
            {
                return true;
            }
        }

        return false;
    }

    private static ReferenceLocation ToReference(AuroraSymbolInfo symbol)
    {
        return new ReferenceLocation(symbol.FilePath, symbol.NameRange);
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

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private struct Collector : IAstChildVisitor
    {
        private readonly AuroraWorkspaceIndex _index;
        private readonly AuroraModuleIndex _module;
        private readonly AuroraResolvedSymbol _target;
        private readonly List<ReferenceLocation> _references;
        private readonly AuroraLocalSymbolIndex _localIndex;

        public Collector(
            AuroraWorkspaceIndex index,
            AuroraModuleIndex module,
            AuroraResolvedSymbol target,
            List<ReferenceLocation> references,
            AuroraLocalSymbolIndex localIndex)
        {
            _index = index;
            _module = module;
            _target = target;
            _references = references;
            _localIndex = localIndex;
        }

        public void Visit(AstNode node)
        {
            switch (node)
            {
                case VariableDeclaration variable:
                    if (variable.Initializer != null) Visit(variable.Initializer);
                    return;
                case NameExpression name:
                    VisitName(name);
                    return;
                case PropertyAccessExpression property:
                    VisitProperty(property);
                    if (property is SetPropertyExpression setter) Visit(setter.Value);
                    return;
                default:
                    AstTraversal.VisitChildren(node, ref this);
                    return;
            }
        }

        private void VisitName(NameExpression name)
        {
            if (_localIndex.IsLocalReference(name))
            {
                return;
            }

            var value = name.Identifier.Value;
            if (_target.ImportAlias != null && value == _target.ImportAlias.Alias && _module.Path == _target.Symbol.FilePath)
            {
                _references.Add(new ReferenceLocation(_module.Path, TextRange.FromSourceSpan(name.Identifier.Range)));
                return;
            }

            if (value == _target.Symbol.Name && _module.Path == _target.Symbol.FilePath)
            {
                _references.Add(new ReferenceLocation(_module.Path, TextRange.FromSourceSpan(name.Identifier.Range)));
                return;
            }

            if (value == _target.Symbol.Name && TryResolveIncludedExport(_index, _module, value, out var included) && SameSymbol(included, _target.Symbol))
            {
                _references.Add(new ReferenceLocation(_module.Path, TextRange.FromSourceSpan(name.Identifier.Range)));
            }
        }

        private void VisitProperty(PropertyAccessExpression property)
        {
            if (property.Object is NameExpression alias &&
                property.Property is NameExpression member &&
                !_localIndex.IsLocalReference(alias) &&
                member.Identifier.Value == _target.Symbol.Name &&
                _module.ImportsByAlias.TryGetValue(alias.Identifier.Value, out var import))
            {
                var importedModule = _index.TryGetModule(import.TargetPath);
                if (importedModule != null &&
                    importedModule.Exports.TryGetValue(member.Identifier.Value, out var importedSymbol) &&
                    SameSymbol(importedSymbol, _target.Symbol))
                {
                    _references.Add(new ReferenceLocation(_module.Path, TextRange.FromSourceSpan(member.Identifier.Range)));
                }
            }

            Visit(property.Object);
        }

        private static bool SameSymbol(AuroraSymbolInfo left, AuroraSymbolInfo right)
        {
            return PathComparer.Equals(left.FilePath, right.FilePath) &&
                string.Equals(left.Name, right.Name, StringComparison.Ordinal);
        }
    }
}
