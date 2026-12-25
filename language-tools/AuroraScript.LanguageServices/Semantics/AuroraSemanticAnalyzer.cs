using AuroraScript.Compiler;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.LanguageServices.Internal;
using AuroraScript.LanguageServices.Internal.SymbolIndex;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Diagnostics;
using AuroraScript.LanguageServices.Parsing;
using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Semantics;

public sealed partial class AuroraSemanticAnalyzer
{
    private readonly BuiltinApiCatalog _builtins;

    public AuroraSemanticAnalyzer(BuiltinApiCatalog builtins)
    {
        _builtins = builtins ?? throw new ArgumentNullException(nameof(builtins));
    }

    public AuroraSemanticAnalysis Analyze(AuroraParseResult parseResult) => Analyze(parseResult, null);

    internal AuroraSemanticAnalysis Analyze(AuroraParseResult parseResult, AmbientContractCatalog? ambient)
    {
        ArgumentNullException.ThrowIfNull(parseResult);

        var diagnostics = new List<LanguageDiagnostic>();
        ExpressionTypeResolver? types = null;
        foreach (var error in parseResult.Diagnostics)
        {
            if (error.Code == "AS2109" && parseResult.Module is { } module &&
                AstQuery.Find(module, error.Range.Start)?.Expression is MapKeyValueExpression entry &&
                entry.Value is TypedDocumentExpression value)
            {
                types ??= new ExpressionTypeResolver(module, _builtins, ambient);
                diagnostics.Add(error.WithTDocFixes(entry.Key.Value, types.InferDocumentContract(value.Value)));
            }
            else diagnostics.Add(error);
        }

        if (parseResult.Module != null)
        {
            var walker = new DiagnosticWalker(_builtins, diagnostics, ambient);
            walker.Visit(parseResult.Module);
        }

        return new AuroraSemanticAnalysis(diagnostics);
    }

    public bool TryResolveBuiltinGlobal(string name, out SemanticSymbol symbol)
    {
        if (_builtins.TryGetGlobal(name, out var builtin))
        {
            symbol = SemanticSymbol.FromBuiltinGlobal(builtin);
            return true;
        }

        symbol = null!;
        return false;
    }

    public bool TryResolveBuiltinMember(string ownerName, string memberName, out SemanticSymbol symbol)
    {
        if (_builtins.TryGetGlobalMember(ownerName, memberName, out var member))
        {
            symbol = SemanticSymbol.FromBuiltinMember(member);
            return true;
        }

        symbol = null!;
        return false;
    }

    private sealed partial class DiagnosticWalker
    {
        private readonly BuiltinApiCatalog _builtins;
        private readonly List<LanguageDiagnostic> _diagnostics;
        private readonly Stack<Dictionary<string, AstNode>> _scopes = new();
        private List<IsExpression>? _patterns;
        private HashSet<AstNode>? _reassignedReceivers;
        private ModuleDeclaration _module = null!;
        private readonly AmbientContractCatalog? _ambient;
        private ExpressionTypeResolver? _documentTypes;
        private readonly HashSet<string> _importAliases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, BuiltinApiModule> _builtinModuleAliases = new(StringComparer.Ordinal);

        public DiagnosticWalker(BuiltinApiCatalog builtins, List<LanguageDiagnostic> diagnostics, AmbientContractCatalog? ambient)
        {
            _ambient = ambient;
            _builtins = builtins;
            _diagnostics = diagnostics;
        }

        public void Visit(AstNode? node)
        {
            if (node == null)
            {
                return;
            }

            switch (node)
            {
                case ModuleDeclaration module:
                    VisitModule(module);
                    return;
                case VariableDeclarationGroup group:
                    foreach (var declaration in group.Statements) Visit(declaration);
                    return;
                case BlockStatement block:
                    VisitBlock(block);
                    return;
                case FunctionDeclaration function:
                    var firstPattern = _patterns?.Count ?? 0;
                    var outer = _function;
                    _function = function;
                    ValidateSignature(function.Signature);
                    PushScope();
                    foreach (var parameter in function.Parameters)
                    {
                        Declare(parameter.Name, parameter);
                        Visit(parameter.Initializer);
                    }
                    Visit(function.Body);
                    PopScope();
                    _function = outer;
                    if (_patterns != null) _patterns.RemoveRange(firstPattern, _patterns.Count - firstPattern);
                    return;
                case VariableDeclaration variable:
                    ValidateType(variable.DeclaredType);
                    if (variable.Initializer == null && variable.DeclaredType != null &&
                        !variable.IsDeclare && variable.Parent is not ForInStatement)
                        Error("AS2106", "A typed variable requires an initializer.", variable.Range);
                    ValidateValue(variable.DeclaredType, variable.Initializer);
                    Visit(variable.Initializer);
                    return;
                case TypedDocumentExpression typedDocument:
                    if (typedDocument.Kind == TypedDocumentValueKind.Expression ||
                        typedDocument is { Type: null, Value: LiteralExpression })
                        ValidateDocumentAssignment(typedDocument);
                    Visit(typedDocument.Value);
                    return;
                case IsExpression test:
                    ValidateType(test.TargetType);
                    Visit(test.Value);
                    if (test.Binding != null)
                    {
                        if (test.Scope.Condition == null)
                            _diagnostics.Add(new LanguageDiagnostic("AS2203", IsExpression.InvalidPosition,
                                TextRange.FromSourceSpan(test.Binding.Range), LanguageDiagnosticSeverity.Error));
                        else
                            (_patterns ??= new()).Add(test);
                    }
                    return;
                case NameExpression name:
                    ValidatePatternUse(name, write: false);
                    return;
                case CheckExpression check:
                    ValidateType(check.AssertedType);
                    Visit(check.Value);
                    return;
                case AssignmentExpression assignment:
                    ValidateAssignmentTarget(assignment.Left);
                    Visit(assignment.Right);
                    return;
                case CompoundExpression compound:
                    ValidateAssignmentTarget(compound.Left);
                    Visit(compound.Right);
                    return;
                case UnaryExpression unary:
                    if (IsIncrementOrDecrement(unary.Operator))
                    {
                        ValidateAssignmentTarget(unary.Expression);
                    }
                    else
                    {
                        Visit(unary.Expression);
                    }
                    return;
                case SwitchStatement selection:
                    ValidateCases(selection);
                    break;
                case FunctionCallExpression call:
                    ValidateCall(call);
                    break;
                case SetPropertyExpression setProperty:
                    ValidateAssignmentTarget(setProperty);
                    Visit(setProperty.Value);
                    return;
                case MapExpression map:
                    if (map.ConstructedType != null && map.Parent is not TypedDocumentExpression)
                        ValidateConstruction(map);
                    break;
                case ReturnStatement returnStatement:
                    if (returnStatement.Expression != null && TypeReferenceFacts.IsVoid(_function?.ReturnType))
                        Error("AS2000", "A void function cannot return a value.", returnStatement.Range);
                    else ValidateValue(_function?.ReturnType, returnStatement.Expression);
                    Visit(returnStatement.Expression);
                    return;
                case DeleteStatement deleteStatement:
                    ValidateAssignmentTarget(deleteStatement.Expression, "Cannot delete readonly builtin member '{0}'.");
                    return;
                case ForStatement loop:
                    PushScope();
                    if (loop.Initializer is Statement init) Declare(init);
                    Visit(loop.Initializer);
                    Visit(loop.Condition);
                    Visit(loop.Incrementor);
                    Visit(loop.Body);
                    PopScope();
                    return;
                case ForInStatement loop:
                    Visit(loop.Iterator.Right);
                    PushScope();
                    if (loop.Initializer != null)
                    {
                        Declare(loop.Initializer);
                        Visit(loop.Initializer);
                    }
                    else ValidateAssignmentTarget(loop.Iterator.Left);
                    Visit(loop.Body);
                    PopScope();
                    return;
                case TryStatement guarded:
                    Visit(guarded.Body);
                    if (guarded.CatchBody != null)
                    {
                        PushScope();
                        Declare(guarded.CatchIdentifier, guarded);
                        Visit(guarded.CatchBody);
                        PopScope();
                    }
                    Visit(guarded.FinallyBody);
                    return;
            }

            // Share the compiler's traversal for all ordinary children. Only
            // scopes, binding order and write targets need a custom walk.
            var visitor = new ChildVisitor(this);
            AstTraversal.VisitChildren(node, ref visitor);
        }

        private readonly struct ChildVisitor(DiagnosticWalker walker) : IAstChildVisitor
        {
            public void Visit(AstNode node) => walker.Visit(node);
        }

        private void ValidateDocumentAssignment(TypedDocumentExpression document)
        {
            var target = document.GetScriptType();
            if (target == null && document.Parent is MapKeyValueExpression
                { Parent: MapExpression { Parent: TypedDocumentExpression owner } } entry &&
                _module.TryResolveType(owner.Type, out var shape) && shape.TryGetField(entry.Key.Value, out var field))
                target = field.Type;
            if (target == null) return;
            var expected = FlowValueTypeFacts.FromCheckedTypeName(target.Name);
            if (expected == FlowValueType.None) return;

            // Avoid using the initial value of a mutable local as a permanent
            // type contract. The compiler has the full flow and host information.
            var actual = FlowValueType.None;
            if (document.Value is LiteralExpression literal) actual = LiteralTypeFacts.GetType(literal);
            else if (document.Value is FunctionCallExpression or CheckExpression or TemplateStringExpression &&
                (_documentTypes ??= new ExpressionTypeResolver(_module, _builtins, _ambient))
                    .TryResolve(document.Value, out var source, out _, out _))
                actual = FlowValueTypeFacts.FromCheckedTypeName(source.Name);
            if (!FlowValueTypeFacts.CanAssign(expected, actual))
                _diagnostics.Add(new LanguageDiagnostic("AS2108",
                    $"TDoc type mismatch, expected {target.DisplayName}, actual {actual}.",
                    TextRange.FromSourceSpan(document.Value.Range), LanguageDiagnosticSeverity.Error));
        }

        private void VisitModule(ModuleDeclaration module)
        {
            _module = module;
            foreach (var type in module.FunctionTypes) ValidateSignature(type.Signature);
            foreach (var shape in module.Types)
                foreach (var field in shape.Fields)
                    if (field.Method != null) ValidateSignature(field.Method.Signature);
                    else ValidateType(field.Type);
            IndexImports(module);
            PushScope();
            try
            {
                for (var i = 0; i < module.Functions.Count; i++)
                {
                    Declare(function: module.Functions[i]);
                }

                for (var i = 0; i < module.Statements.Count; i++)
                {
                    Declare(module.Statements[i]);
                }

                for (var i = 0; i < module.Statements.Count; i++)
                {
                    Visit(module.Statements[i]);
                }

                for (var i = 0; i < module.Functions.Count; i++)
                {
                    Visit(module.Functions[i]);
                }
            }
            finally
            {
                PopScope();
            }
        }

        private void IndexImports(ModuleDeclaration module)
        {
            _importAliases.Clear();
            _builtinModuleAliases.Clear();
            for (var i = 0; i < module.Imports.Count; i++)
            {
                var import = module.Imports[i];
                var alias = import.Name?.Value;
                if (import.Include || string.IsNullOrEmpty(alias))
                {
                    continue;
                }

                _importAliases.Add(alias);
                var modulePath = import.File?.Value;
                if (!string.IsNullOrEmpty(modulePath) &&
                    _builtins.TryGetModule(modulePath, out var builtinModule))
                {
                    _builtinModuleAliases[alias] = builtinModule;
                }
            }
        }

        private void VisitBlock(BlockStatement block)
        {
            PushScope();
            try
            {
                for (var i = 0; i < block.Functions.Count; i++)
                {
                    Declare(function: block.Functions[i]);
                }

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    Declare(block.Statements[i]);
                }

                for (var i = 0; i < block.Functions.Count; i++)
                {
                    Visit(block.Functions[i]);
                }

                for (var i = 0; i < block.Statements.Count; i++)
                {
                    Visit(block.Statements[i]);
                }
            }
            finally
            {
                PopScope();
            }
        }

        private void ValidatePatternUse(NameExpression name, bool write)
        {
            if (_patterns == null || name.Parent is PropertyAccessExpression property && property.Property == name) return;
            var key = name.Identifier.Value;
            var declared = false;
            foreach (var pattern in _patterns)
            {
                if (pattern.Binding.Name.Value != key) continue;
                declared = true;
                if (!pattern.Scope.Contains(name.Range.Offset)) continue;
                if (write)
                    _diagnostics.Add(new LanguageDiagnostic("AS2202", $"Cannot assign to constant '{key}'.",
                        TextRange.FromSourceSpan(name.Range), LanguageDiagnosticSeverity.Error));
                return;
            }
            if (declared && !IsDeclared(key))
                _diagnostics.Add(new LanguageDiagnostic("AS2203", IsExpression.Unassigned(key),
                    TextRange.FromSourceSpan(name.Range), LanguageDiagnosticSeverity.Error));
        }

        private void ValidateAssignmentTarget(Expression? target)
        {
            ValidateAssignmentTarget(target, "Cannot assign to readonly builtin member '{0}'.");
        }

        private void ValidateAssignmentTarget(Expression? target, string messageFormat)
        {
            if (target is GroupExpression group)
            {
                ValidateAssignmentTarget(group.Expression, messageFormat);
                return;
            }

            if (target is DestructuringPattern pattern)
            {
                for (var i = 0; i < pattern.Count; i++) ValidateAssignmentTarget(pattern.TargetAt(i), messageFormat);
                return;
            }
            if (target is NameExpression name)
            {
                var declaration = Lookup(name.Identifier.Value);
                if (declaration is VariableDeclaration { IsConst: true })
                    Error("AS2202", $"Cannot assign to constant '{name.Identifier.Value}'.", name.Identifier.Range);
                else if (declaration is TryStatement or VariableDeclaration { DeclaredType: null, Initializer: NewExpression })
                    (_reassignedReceivers ??= new()).Add(declaration);
                ValidatePatternUse(name, write: true);
                return;
            }

            if (TryResolveReadonlyBuiltinMember(target, out var member))
            {
                _diagnostics.Add(new LanguageDiagnostic(
                    "AURORA-BUILTIN-READONLY",
                    string.Format(messageFormat, member.FullName),
                    TextRange.FromSourceSpan(target!.Range),
                    LanguageDiagnosticSeverity.Error));
                return;
            }

            VisitAssignmentTargetChildren(target);
        }

        private void VisitAssignmentTargetChildren(Expression? target)
        {
            switch (target)
            {
                case SetPropertyExpression setProperty:
                    Visit(setProperty.Object);
                    Visit(setProperty.Property);
                    return;
                case GetPropertyExpression getProperty:
                    Visit(getProperty.Object);
                    Visit(getProperty.Property);
                    return;
                case SetElementExpression setElement:
                    Visit(setElement.Object);
                    Visit(setElement.Index);
                    return;
                default:
                    Visit(target);
                    return;
            }
        }

        private bool TryResolveReadonlyBuiltinMember(Expression? target, out BuiltinApiMember member)
        {
            member = null!;

            if (target is SetPropertyExpression setProperty)
            {
                return TryResolveReadonlyBuiltinMember(setProperty.Object, setProperty.Property, out member);
            }

            if (target is GetPropertyExpression getProperty)
            {
                return TryResolveReadonlyBuiltinMember(getProperty.Object, getProperty.Property, out member);
            }

            return false;
        }

        private bool TryResolveReadonlyBuiltinMember(Expression ownerExpression, Expression propertyExpression, out BuiltinApiMember member)
        {
            member = null!;
            if (propertyExpression is not NameExpression property) return false;
            while (ownerExpression is GroupExpression { Expressions.Count: 1 } group)
                ownerExpression = group.Expressions[0];

            if (ownerExpression is NewExpression created)
                return IsReadonlyProperty(created, property.Identifier.Value, out member);
            if (ownerExpression is not NameExpression owner) return false;
            var ownerName = owner.Identifier.Value;
            if (Lookup(ownerName) is { } binding)
            {
                // An initializer only proves the receiver's type until its first write.
                if (_reassignedReceivers?.Contains(binding) == true) return false;
                if (binding is VariableDeclaration { DeclaredType: null, Pattern: null, Initializer: NewExpression init })
                    return IsReadonlyProperty(init, property.Identifier.Value, out member);
                var type = binding switch
                {
                    TryStatement => "Error",
                    VariableDeclaration { DeclaredType: { Qualifier: null } declared } => declared.Name,
                    _ => null
                };
                return type != null && !_module.TryGetType(type, out _) &&
                    _builtins.TryGetPrototypeMember(type, property.Identifier.Value, out member) &&
                    member.Kind == BuiltinApiKind.Property && member.ReadOnly;
            }

            if (_builtinModuleAliases.TryGetValue(ownerName, out var builtinModule))
            {
                return builtinModule.TryGetMember(property.Identifier.Value, out member) &&
                    member.ReadOnly;
            }

            return !_importAliases.Contains(ownerName) &&
                _builtins.TryGetGlobalMember(ownerName, property.Identifier.Value, out member) &&
                member.ReadOnly;
        }

        private bool IsReadonlyProperty(NewExpression created, string key, out BuiltinApiMember member)
        {
            member = null!;
            return created.Expression.Target is NameExpression constructor &&
                !IsDeclared(constructor.Identifier.Value) && !_importAliases.Contains(constructor.Identifier.Value) &&
                _builtins.TryGetPrototypeMember(constructor.Identifier.Value, key, out member) &&
                member.Kind == BuiltinApiKind.Property && member.ReadOnly;
        }

        private void PushScope()
        {
            _scopes.Push(new Dictionary<string, AstNode>(StringComparer.Ordinal));
        }

        private void PopScope()
        {
            _scopes.Pop();
        }

        private void Declare(Statement statement)
        {
            switch (statement)
            {
                case VariableDeclarationGroup group:
                    foreach (var declaration in group.Statements) Declare(declaration);
                    break;
                case VariableDeclaration { Pattern: DestructuringPattern pattern } variable:
                    for (var i = 0; i < pattern.Count; i++) Declare(pattern.TargetAt(i)?.Identifier, variable);
                    break;
                case VariableDeclaration variable: Declare(variable.Name, variable); break;
                case FunctionDeclaration function: Declare(function); break;
            }
        }

        private void Declare(FunctionDeclaration function) => Declare(function.Name, function);

        private void Declare(Token? name, AstNode declaration)
        {
            if (name == null) return;
            var scope = _scopes.Peek();
            var hiddenConstant = declaration is VariableDeclaration and not ParameterDeclaration &&
                declaration.Parent is not ForInStatement && Lookup(name.Value) is VariableDeclaration { IsConst: true };
            if (!scope.TryAdd(name.Value, declaration) || hiddenConstant)
                Error("AS2201", $"Duplicate declaration '{name.Value}'.", name.Range);
        }

        private AstNode? Lookup(string name)
        {
            foreach (var scope in _scopes)
                if (scope.TryGetValue(name, out var symbol)) return symbol;
            return null;
        }

        private bool IsDeclared(string name) => Lookup(name) != null;

        private static bool IsIncrementOrDecrement(Operator op)
        {
            return op == Operator.PreIncrement ||
                op == Operator.PostIncrement ||
                op == Operator.PreDecrement ||
                op == Operator.PostDecrement;
        }
    }
}
