using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Analysis;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Runtime;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Binding
{
    internal static class FunctionBinder
    {
        public static void BindFunctionBodies(
            CompileSession session,
            ModulePlan modulePlan)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(modulePlan);

            for (var i = 0; i < modulePlan.Functions.Count; i++)
            {
                BindFunction(session, modulePlan, modulePlan.Functions[i]);
            }
            new FunctionBodyBinder(session, modulePlan, modulePlan.InitializerFunction)
                .BindInitializerMembers();
        }

        public static void RegisterNestedFunctions(
            CompileSession session,
            ModulePlan modulePlan)
        {
            var collector = new ModuleInitializerFunctionCollector(session, modulePlan);
            for (var i = 0; i < modulePlan.Declaration.Statements.Count; i++)
            {
                collector.Visit(modulePlan.Declaration.Statements[i]);
            }
            // Allocate global IDs and scopes before parallel body binding starts.
            for (var i = 0; i < modulePlan.Functions.Count; i++)
                collector.VisitFunction(modulePlan.Functions[i]);
        }

        private static void BindFunction(
            CompileSession session,
            ModulePlan modulePlan,
            FunctionPlan function)
        {
            if (function.Declaration == null)
            {
                return;
            }

            var binder = new FunctionBodyBinder(session, modulePlan, function);
            binder.Bind();
        }

        private sealed class ModuleInitializerFunctionCollector
        {
            private ScopeId _parentScope;
            private readonly CompileSession _session;
            private readonly ModulePlan _modulePlan;

            public ModuleInitializerFunctionCollector(
                CompileSession session,
                ModulePlan modulePlan)
            {
                _session = session;
                _modulePlan = modulePlan;
                _parentScope = modulePlan.ModuleScope;
            }

            public void VisitFunction(FunctionPlan function)
            {
                _parentScope = function.Scope;
                foreach (var parameter in function.Declaration.Parameters) Visit(parameter.Initializer);
                Visit(function.Declaration.Body);
            }

            public void Visit(AstNode node)
            {
                if (node == null)
                {
                    return;
                }

                switch (node)
                {
                    case FunctionDeclaration function:
                        Register(function);
                        return;
                    case LambdaExpression lambda:
                        Register(lambda.Function);
                        return;
                }

                var visitor = new ModuleInitializerChildVisitor(this);
                AstTraversal.VisitChildren(node, ref visitor);
            }

            private void Register(FunctionDeclaration declaration)
            {
                if (declaration == null ||
                    declaration.Flags == FunctionFlags.Declare ||
                    _modulePlan.TryGetFunction(declaration, out _))
                {
                    return;
                }

                var functionId = _session.AllocateFunctionId();
                var functionScope = _session.Scopes.Add(new ScopeInfo(
                    _parentScope,
                    _modulePlan.Id,
                    functionId,
                    BackendScopeKind.Function));
                var plan = new FunctionPlan(functionId, _modulePlan.Id, functionScope, declaration, FunctionVisibility.InternalOnly, isModuleFunction: false);
                _modulePlan.AddFunction(plan);
            }
        }

        private sealed class FunctionBodyBinder
        {
            private readonly CompileSession _session;
            private readonly ModulePlan _modulePlan;
            private readonly FunctionPlan _function;
            private LocalSlotBuilder _localSlots;
            private Dictionary<(int Scope, string Name), LocalSlotId> _localSlotsByName;
            private List<LocalScope> _localScopes;
            private Stack<int> _scopeStack;
            private List<FunctionId> _nestedFunctions;

            public FunctionBodyBinder(
                CompileSession session,
                ModulePlan modulePlan,
                FunctionPlan function)
            {
                _session = session;
                _modulePlan = modulePlan;
                _function = function;
                _localSlots = new LocalSlotBuilder(Math.Max(4, function.Declaration?.Parameters.Count ?? 0));
                _localScopes = new List<LocalScope>();
                _scopeStack = new Stack<int>();
            }

            public void BindInitializerMembers()
            {
                // Reuse function-local declaration storage while keeping imports
                // and module functions bound through the module symbol table.
                var body = _function.Declaration.Body;
                _scopeStack.Push(AddLocalScope(-1, body));
                foreach (var statement in _modulePlan.Declaration.Statements)
                {
                    if (statement is VariableDeclaration variable) DeclarePattern(variable);
                    else if (statement is SyncStatement or SwitchStatement or ForStatement or ForInStatement or WhileStatement)
                        CollectDeclarations(statement);
                }
                _scopeStack.Pop();
                PublishLocals();
            }

            public void Bind()
            {
                var declaration = _function.Declaration;
                var rootScope = AddLocalScope(-1, declaration.Body ?? declaration);
                _scopeStack.Push(rootScope);
                try
                {
                    if (declaration.Name != null && declaration.Flags == FunctionFlags.Lambda)
                    {
                        DeclareLocal(declaration.Name.Value, BackendSymbolKind.Local, declaration.Access, declaration, false);
                    }

                    _function.FirstParameterSlot = _localSlots.Count;
                    for (var i = 0; i < declaration.Parameters.Count; i++)
                    {
                        var parameter = declaration.Parameters[i];
                        if (parameter.Initializer != null)
                        {
                            _function.HasDefaultParameters = true;
                        }
                        if (parameter.Name != null)
                        {
                            DeclareLocal(parameter.Name.Value, BackendSymbolKind.Parameter, MemberAccess.Internal, parameter, true);
                        }
                    }

                    _function.ParameterCount = _localSlots.Count - _function.FirstParameterSlot;

                    foreach (var parameter in declaration.Parameters)
                    {
                        if (parameter.Initializer == null) continue;
                        CollectDeclarations(parameter.Initializer);
                        DeclareUsedContexts(parameter.Initializer);
                    }
                    CollectDeclarations(declaration.Body);
                    DeclareUsedContexts(declaration.Body);
                    if (TypeReferenceFacts.IsVoid(declaration.ReturnType))
                    {
                        VoidReturnValidator.Validate(declaration);
                    }
                    ValidateNativeContract(declaration);
                }
                finally
                {
                    _scopeStack.Pop();
                }

                PublishLocals();
            }

            private void PublishLocals()
            {
                if (_nestedFunctions != null) _function.NestedFunctions = _nestedFunctions.ToArray();
                _function.LocalScopes = _localScopes.ToArray();
                var owners = new Dictionary<AstNode, int>(_localScopes.Count, ReferenceEqualityComparer.Instance);
                foreach (var scope in _localScopes)
                    if (scope.Owner != null) owners.TryAdd(scope.Owner, scope.Id);
                _function.LocalScopeByNode = owners;
                _function.LocalSlots = _localSlots.ToArray();
                _function.LocalSlotsByName = _localSlotsByName;
            }

            private void ValidateNativeContract(FunctionDeclaration declaration)
            {
                if (!declaration.IsNative)
                {
                    return;
                }

                if (declaration.ReturnType == null)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Binding,
                        declaration,
                        $"Native function '{declaration.Name.Value}' requires a declared return type.");
                }
                ValidateNativeDefaults(declaration);
                for (var i = 0; i < declaration.Parameters.Count; i++)
                {
                    var parameter = declaration.Parameters[i];
                    if (parameter.IsSpreadOperator)
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Binding,
                            parameter,
                            $"Native function '{declaration.Name.Value}' cannot declare spread parameters.");
                    }
                }
            }

            private sealed class VoidReturnValidator
            {
                private readonly FunctionDeclaration _function;

                private VoidReturnValidator(FunctionDeclaration function)
                {
                    _function = function;
                }

                public static void Validate(FunctionDeclaration function)
                {
                    new VoidReturnValidator(function).Visit(function.Body);
                }

                private void Visit(AstNode node)
                {
                    if (node == null ||
                        (node is FunctionDeclaration nested &&
                            !ReferenceEquals(nested, _function)) ||
                        node is LambdaExpression)
                    {
                        return;
                    }
                    if (node is ReturnStatement { Expression: not null } statement)
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Binding,
                            statement,
                            $"{(_function.IsNative ? "Native void" : "Void")} function '{_function.Name?.Value ?? "<lambda>"}' cannot return a value.");
                    }
                    var visitor = new ChildVisitor(this);
                    AstTraversal.VisitChildren(node, ref visitor);
                }

                private readonly struct ChildVisitor : IAstChildVisitor
                {
                    private readonly VoidReturnValidator _owner;

                    public ChildVisitor(VoidReturnValidator owner)
                    {
                        _owner = owner;
                    }

                    public void Visit(AstNode node)
                    {
                        _owner.Visit(node);
                    }
                }
            }

            private void ValidateNativeDefaults(
                FunctionDeclaration declaration)
            {
                var sawDefault = false;
                for (var i = 0; i < declaration.Parameters.Count; i++)
                {
                    var parameter = declaration.Parameters[i];
                    if (parameter.Initializer == null)
                    {
                        if (sawDefault)
                        {
                            throw new AuroraCompilationException(
                                AuroraCompilationStage.Binding,
                                parameter,
                                $"Native function '{declaration.Name.Value}' default parameters must be trailing.");
                        }
                        continue;
                    }

                    sawDefault = true;
                    if (!ModuleConstInliningAnalyzer.TryEvaluateConstant(
                            _session,
                            _modulePlan,
                            parameter.Initializer,
                            out var value) ||
                        value.Kind is not (
                            ValueKind.Null or
                            ValueKind.Boolean or
                            ValueKind.Number or ValueKind.Int32 or
                            ValueKind.Int64 or
                            ValueKind.UInt64 or
                            ValueKind.String))
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Binding,
                            parameter.Initializer,
                            $"Native function '{declaration.Name.Value}' default for parameter '{parameter.Name?.Value}' must be a compile-time primitive constant.");
                    }

                    if (!MatchesDeclaredDefaultType(parameter.DeclaredType, value))
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Binding,
                            parameter.Initializer,
                            $"Native function '{declaration.Name.Value}' default type '{GetDefaultTypeName(value.Kind)}' does not match declared type '{parameter.DeclaredType.Name}'.");
                    }

                    if (parameter.DeclaredType?.Name == "float32") value = TypeCheckOps.CheckFloat32(value);
                    parameter.Initializer =
                        ModuleConstInliningAnalyzer.CreateLiteralExpression(
                            value,
                            parameter.Initializer.Range);
                    parameter.Initializer.Parent = parameter;
                }
            }

            private bool MatchesDeclaredDefaultType(TypeReference declared, ScriptDatum value)
            {
                if (declared == null) return true;
                if (declared.Name == "float32")
                    return value.IsNumeric && (!value.IsNumberStorage || !double.IsFinite(value.Number) || float.IsFinite((float)value.Number));
                if (NarrowIntegerInfo.For(declared.Name) is { } narrow)
                    return TypeCheckOps.TryGetInt32(value, out var integer) && narrow.Accepts(integer);
                var type = TypeReferenceFacts.GetFlowType(_modulePlan.Declaration, declared, _session.HostExports);
                if (value.Kind == ValueKind.Null)
                    return type == FlowValueType.Null || (type & FlowValueTypeFacts.References) != 0;
                return type switch
                {
                    FlowValueType.Int32 => TypeCheckOps.TryGetInt32(value, out _),
                    FlowValueType.UInt32 => TypeCheckOps.TryGetUInt32(value, out _),
                    FlowValueType.Int64 => TypeCheckOps.TryGetInt64(value, out _),
                    FlowValueType.UInt64 => TypeCheckOps.TryGetUInt64(value, out _),
                    FlowValueType.Boolean => value.Kind == ValueKind.Boolean,
                    FlowValueType.Numeric => value.IsNumeric,
                    FlowValueType.Number => TypeCheckOps.TryGetFloat64(value, out _),
                    FlowValueType.String => value.Kind == ValueKind.String,
                    _ => false
                };
            }

            private static string GetDefaultTypeName(ValueKind valueKind)
            {
                return valueKind switch
                {
                    ValueKind.Null => "Null",
                    ValueKind.Boolean => "Boolean",
                    ValueKind.Number or ValueKind.Int32 => "Number",
                    ValueKind.Int64 => "int64",
                    ValueKind.UInt64 => "uint64",
                    ValueKind.String => "String",
                    _ => valueKind.ToString()
                };
            }

            private int CurrentScopeId => _scopeStack.Peek();

            private int AddLocalScope(int parentId, AstNode owner)
            {
                var scopeId = _localScopes.Count;
                _localScopes.Add(new LocalScope(scopeId, parentId, owner));
                return scopeId;
            }

            private void EnterLocalScope(AstNode owner)
            {
                _scopeStack.Push(AddLocalScope(CurrentScopeId, owner));
            }

            private void ExitLocalScope()
            {
                _scopeStack.Pop();
            }

            private bool IsRootBody(BlockStatement block)
            {
                return ReferenceEquals(block, _function.Declaration?.Body);
            }

            private void CollectBlock(BlockStatement block, bool createScope)
            {
                var firstSlot = _localSlots.Count;
                var firstNested = _nestedFunctions?.Count ?? 0;
                if (createScope) EnterLocalScope(block);
                try
                {
                    for (var i = 0; i < block.Functions.Count; i++)
                    {
                        CollectDeclarations(block.Functions[i]);
                    }
                    for (var i = 0; i < block.Statements.Count; i++)
                    {
                        CollectDeclarations(block.Statements[i]);
                    }
                }
                finally
                {
                    if (createScope)
                    {
                        // Children have already exited. An empty subtree has no
                        // slots or closure parents that could refer to this scope.
                        if (_localSlots.Count == firstSlot && (_nestedFunctions?.Count ?? 0) == firstNested &&
                            CurrentScopeId == _localScopes.Count - 1)
                            _localScopes.RemoveAt(CurrentScopeId);
                        ExitLocalScope();
                    }
                }
            }

            public void CollectDeclarations(AstNode node)
            {
                if (node == null)
                {
                    return;
                }

                switch (node)
                {
                    case IsExpression { Binding: { } binding } test:
                        CollectDeclarations(test.Value);
                        DeclarePattern(binding);
                        return;
                    case BlockStatement block:
                        CollectBlock(block, createScope: block is not VariableDeclarationGroup && !IsRootBody(block));
                        return;
                    case ForInStatement { Initializer.IsConst: true } loop:
                        CollectDeclarations(loop.Iterator.Right);
                        if (loop.Iterator.Left is NameExpression) _function.NameReferenceCount++;
                        EnterLocalScope(loop.Body);
                        try
                        {
                            DeclarePattern(loop.Initializer);
                            CollectBlock((BlockStatement)loop.Body, createScope: false);
                        }
                        finally
                        {
                            ExitLocalScope();
                        }
                        return;
                    case VariableDeclaration variable:
                        if (variable.IsDeclare)
                        {
                            return;
                        }
                        DeclarePattern(variable);
                        CollectDeclarations(variable.Initializer);
                        return;
                    case FunctionDeclaration nested when !ReferenceEquals(nested, _function.Declaration):
                        DeclareNestedFunction(nested, declareName: true);
                        return;
                    case LambdaExpression lambda:
                        DeclareNestedFunction(lambda.Function, declareName: false);
                        return;
                    case TryStatement tryStatement:
                        CollectDeclarations(tryStatement.Body);
                        CollectCatchBlock(tryStatement);
                        CollectDeclarations(tryStatement.FinallyBody);
                        return;
                    case NameExpression:
                        _function.NameReferenceCount++;
                        return;
                    // Static member names are keys, not lexical references.
                    case GetPropertyExpression { Property: NameExpression } get:
                        CollectDeclarations(get.Object);
                        return;
                    case SetPropertyExpression { Property: NameExpression } set:
                        CollectDeclarations(set.Object);
                        CollectDeclarations(set.Value);
                        return;
                    case DestructuringPattern pattern:
                        if (pattern.Parent is AssignmentExpression)
                            for (var i = 0; i < pattern.Count; i++)
                                if (pattern.TargetAt(i) != null) _function.NameReferenceCount++;
                        return;
                }

                var visitor = new DeclarationVisitor(this);
                AstTraversal.VisitChildren(node, ref visitor);
            }

            private void CollectCatchBlock(TryStatement statement)
            {
                if (statement.CatchBody == null)
                {
                    return;
                }

                if (string.IsNullOrEmpty(statement.CatchVariable))
                {
                    CollectDeclarations(statement.CatchBody);
                    return;
                }

                var owner = statement.CatchBody is BlockStatement catchBlock ? (AstNode)catchBlock : statement;
                EnterLocalScope(owner);
                try
                {
                    DeclareCatchVariable(statement);
                    if (statement.CatchBody is BlockStatement block)
                    {
                        CollectBlock(block, createScope: false);
                    }
                    else
                    {
                        CollectDeclarations(statement.CatchBody);
                    }
                }
                finally
                {
                    ExitLocalScope();
                }
            }

            private void DeclareCatchVariable(TryStatement statement)
            {
                if (!string.IsNullOrEmpty(statement.CatchVariable))
                {
                    DeclareLocal(statement.CatchVariable, BackendSymbolKind.Local, MemberAccess.Internal, statement, false);
                }
            }

            private void DeclareNestedFunction(FunctionDeclaration declaration, bool declareName)
            {
                if (declaration == null || declaration.Flags == FunctionFlags.Declare)
                {
                    return;
                }

                if (declareName && declaration.Name != null)
                {
                    DeclareLocal(declaration.Name.Value, BackendSymbolKind.Local, declaration.Access, declaration, false);
                }

                if (!_modulePlan.TryGetFunction(declaration, out var nestedPlan))
                    throw new InvalidOperationException("Nested function was not registered before body binding.");
                nestedPlan.ParentLocalScopeId = CurrentScopeId;
                (_nestedFunctions ??= new List<FunctionId>()).Add(nestedPlan.Id);
            }

            private void DeclarePattern(VariableDeclaration variable)
            {
                if (variable.IsDeclare)
                {
                    return;
                }

                if (variable.Name != null)
                {
                    DeclareLocal(variable.Name.Value, BackendSymbolKind.Local, variable.Access, variable, false);
                    return;
                }

                DeclarePattern(variable.Pattern, variable);
            }

            private void DeclarePattern(Expression pattern, VariableDeclaration declaration)
            {
                switch (pattern)
                {
                    case NameExpression name:
                        DeclareLocal(name.Identifier.Value, BackendSymbolKind.Local, declaration.Access, declaration, false);
                        return;
                    case SpreadExpression { Expression: NameExpression spreadName }:
                        DeclareLocal(spreadName.Identifier.Value, BackendSymbolKind.Local, declaration.Access, declaration, false);
                        return;
                    case ObjectDestructuringPattern objectPattern:
                        for (var i = 0; i < objectPattern.Properties.Count; i++)
                        {
                            DeclareLocal(objectPattern.Properties[i].Value, BackendSymbolKind.Local, declaration.Access, declaration, false);
                        }
                        return;
                    case ArrayDestructuringPattern arrayPattern:
                        for (var i = 0; i < arrayPattern.Elements.Count; i++)
                        {
                            DeclarePattern(arrayPattern.Elements[i], declaration);
                        }
                        return;
                }
            }

            private void DeclareLocal(string name, BackendSymbolKind kind, MemberAccess access, AstNode declaration, bool isParameter)
            {
                if (string.IsNullOrEmpty(name))
                {
                    return;
                }

                if (TryGetConflictingLocal(name, CurrentScopeId, out var existing))
                {
                    ThrowDuplicateLocal(name, existing, declaration);
                }

                var slot = new LocalSlot(
                    new LocalSlotId(_localSlots.Count),
                    CurrentScopeId,
                    name,
                    kind,
                    GetLocalFlags(declaration),
                    access,
                    declaration,
                    typeof(ScriptDatum),
                    isParameter);
                var pattern = (declaration.Parent as IsExpression)?.Scope;
                if (_function.PatternLocals != null && _function.PatternLocals.TryGetValue(name, out var previous))
                {
                    foreach (var entry in previous)
                        if (entry.Scope.Condition == pattern?.Condition || entry.Scope.Contains(declaration.Range.Offset))
                            ThrowDuplicateLocal(name, _localSlots[entry.Slot.Value], declaration);
                }
                _localSlots.Add(slot);
                if (pattern == null)
                {
                    (_localSlotsByName ??= new()).Add((slot.ScopeId, slot.Name), slot.Id);
                    return;
                }
                var patterns = _function.PatternLocals ??= new();
                if (!patterns.TryGetValue(name, out var entries)) patterns.Add(name, entries = new());
                entries.Add((pattern, slot.Id));
            }

            private bool TryGetConflictingLocal(string name, int scopeId, out LocalSlot slot)
            {
                if (TryGetLocalInScope(name, scopeId, out slot))
                {
                    return true;
                }

                scopeId = GetParentScopeId(scopeId);
                while (scopeId >= 0)
                {
                    if (TryGetLocalInScope(name, scopeId, out slot) &&
                        (slot.Flags & BackendSymbolFlags.Const) != 0)
                    {
                        return true;
                    }

                    scopeId = GetParentScopeId(scopeId);
                }

                slot = default;
                return false;
            }

            private bool TryGetLocalInScope(string name, int scopeId, out LocalSlot slot)
            {
                if (_localSlotsByName != null && _localSlotsByName.TryGetValue((scopeId, name), out var id))
                {
                    slot = _localSlots[id.Value];
                    return true;
                }
                slot = default;
                return false;
            }

            private int GetParentScopeId(int scopeId)
            {
                return (uint)scopeId < (uint)_localScopes.Count ? _localScopes[scopeId].ParentId : -1;
            }

            private static void ThrowDuplicateLocal(string name, LocalSlot existing, AstNode declaration)
            {
                var existingLocation = FormatLocation(existing.Declaration?.Range ?? SourceSpan.None);
                var scopeName = existing.ScopeId == 0 ? "function scope" : "block scope";
                throw new AuroraCompilationException(AuroraCompilationStage.Binding, 
                    declaration ?? existing.Declaration,
                    $"Duplicate declaration '{name}' in {scopeName}. Previous declaration: {existingLocation}.", "AS2201");
            }

            private static string FormatLocation(SourceSpan range)
            {
                if (string.IsNullOrEmpty(range.FileName))
                {
                    return $"line:{range.StartLine}, column:{range.StartColumn}";
                }

                return $"{range.FileName} line:{range.StartLine}, column:{range.StartColumn}";
            }

            private void DeclareUsedContexts(AstNode node)
            {
                if (node == null ||
                    _modulePlan.Declaration.Contexts.Count == 0)
                {
                    return;
                }

                if (node is FunctionDeclaration nested &&
                    !ReferenceEquals(nested, _function.Declaration) ||
                    node is LambdaExpression)
                {
                    return;
                }

                if (node is NameExpression name)
                {
                    var value = name.Identifier?.Value;
                    if (!string.IsNullOrEmpty(value) &&
                        _modulePlan.Declaration.TryGetContext(value, out var context) &&
                        !HasDeclaredLocal(value))
                    {
                        DeclareLocal(
                            value,
                            BackendSymbolKind.Local,
                            MemberAccess.Internal,
                            context,
                            false);
                    }
                    return;
                }

                var visitor = new ContextUseVisitor(this);
                AstTraversal.VisitChildren(node, ref visitor);
            }

            private bool HasDeclaredLocal(string name)
            {
                for (var i = 0; i < _localSlots.Count; i++)
                {
                    if (StringComparer.Ordinal.Equals(_localSlots[i].Name, name))
                    {
                        return true;
                    }
                }
                return false;
            }

            private readonly struct ContextUseVisitor : IAstChildVisitor
            {
                private readonly FunctionBodyBinder _owner;

                public ContextUseVisitor(FunctionBodyBinder owner)
                {
                    _owner = owner;
                }

                public void Visit(AstNode node)
                {
                    _owner.DeclareUsedContexts(node);
                }
            }

            private static BackendSymbolFlags GetLocalFlags(AstNode declaration)
            {
                if (declaration is VariableDeclaration { IsConst: true } ||
                    declaration is ContextDeclaration)
                {
                    return BackendSymbolFlags.Const;
                }

                return BackendSymbolFlags.None;
            }
        }

        private struct LocalSlotBuilder
        {
            private LocalSlot[] _items;

            public LocalSlotBuilder(int capacity)
            {
                _items = capacity == 0 ? Array.Empty<LocalSlot>() : new LocalSlot[capacity];
                Count = 0;
            }

            public int Count { get; private set; }

            public LocalSlot this[int index] => _items[index];

            public void Add(LocalSlot slot)
            {
                if (Count == _items.Length)
                {
                    Grow();
                }

                _items[Count++] = slot;
            }

            public LocalSlot[] ToArray()
            {
                if (Count == 0)
                {
                    return Array.Empty<LocalSlot>();
                }

                if (Count == _items.Length)
                {
                    return _items;
                }

                var result = new LocalSlot[Count];
                Array.Copy(_items, result, Count);
                return result;
            }

            private void Grow()
            {
                var newSize = _items.Length == 0 ? 4 : _items.Length * 2;
                var replacement = new LocalSlot[newSize];
                if (Count != 0)
                {
                    Array.Copy(_items, replacement, Count);
                }

                _items = replacement;
            }
        }

        private readonly struct ModuleInitializerChildVisitor : IAstChildVisitor
        {
            private readonly ModuleInitializerFunctionCollector _collector;

            public ModuleInitializerChildVisitor(ModuleInitializerFunctionCollector collector)
            {
                _collector = collector;
            }

            public void Visit(AstNode node)
            {
                _collector.Visit(node);
            }
        }

        private readonly struct DeclarationVisitor : IAstChildVisitor
        {
            private readonly FunctionBodyBinder _binder;

            public DeclarationVisitor(FunctionBodyBinder binder)
            {
                _binder = binder;
            }

            public void Visit(AstNode node)
            {
                _binder.CollectDeclarations(node);
            }
        }

    }
}
