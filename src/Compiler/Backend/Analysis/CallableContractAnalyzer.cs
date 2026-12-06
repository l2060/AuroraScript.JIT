using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Tokens;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Analysis
{
    /// <summary>
    /// Connects strongly typed callable slots to function values before typed
    /// analysis chooses native entry signatures.
    /// </summary>
    internal static class CallableContractAnalyzer
    {
        public static void Apply(
            CompileSession session,
            ModulePlan module)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(module);
            var analyzer = new Analyzer(session, module);
            analyzer.Visit(
                module.Declaration,
                module.InitializerFunction);
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                analyzer.Visit(
                    function.Declaration?.Body,
                    function);
            }
            analyzer.ApplyLocalContracts();
        }

        private sealed class Analyzer
        {
            private readonly ModulePlan _module;
            private readonly CompileSession _session;
            private Dictionary<VariableDeclaration, LocalLambda> _localLambdas;

            private sealed class LocalLambda(FunctionPlan owner, FunctionPlan function)
            {
                public readonly FunctionPlan Function = function;
                public int References, ContractUses;
                public FunctionTypeDeclaration Contract;
                public bool AllowsNull, Conflict, Initialized;
                public List<FunctionCallExpression> Calls;
                public readonly FunctionPlan Owner = owner;
            }

            public Analyzer(CompileSession session, ModulePlan module)
            {
                _session = session;
                _module = module;
            }

            private bool TryGetModuleFunction(NameExpression name, FunctionPlan owner, out FunctionPlan target)
            {
                target = null;
                if (name == null || !_module.TryGetSymbol(name.Identifier.Value, out var symbol) ||
                    !_module.TryGetFunction(_session.Symbols[symbol].Declaration, out var found) ||
                    found.IsReassigned || HasLocal(owner, name)) return false;
                target = found;
                return true;
            }

            public void Visit(AstNode node, FunctionPlan owner)
            {
                if (node == null)
                {
                    return;
                }
                if (node is FunctionDeclaration or LambdaExpression)
                {
                    return;
                }
                if (!owner.IsModuleInitializer &&
                    node is VariableDeclaration { Name: not null, Parent: BlockStatement } variable &&
                    Unwrap(variable.Initializer) is LambdaExpression literal && _module.TryGetFunction(literal.Function, out var initializer))
                {
                    // Block statements are visited in execution order. Lexical binding restricts
                    // subsequent reads to this block and its children.
                    GetLocalLambda(owner, initializer, variable).Initialized = true;
                    return;
                }
                if (node is FunctionCallExpression call && call.Parent is not NewExpression) TryApplyCall(call, owner);
                if (node is NameExpression name && TryGetLocalLambda(owner, name, out var local))
                    local.References++;
                var visitor = new ChildVisitor(this, owner);
                AstTraversal.VisitChildren(node, ref visitor);
            }

            private void TryApplyCall(
                FunctionCallExpression call,
                FunctionPlan owner)
            {
                // Spread changes positional correspondence. The ordinary call
                // remains valid, but supplies no contextual parameter proof.
                for (var i = 0; i < call.Arguments.Count; i++)
                    if (call.Arguments[i] is SpreadExpression)
                        return;

                var target = Unwrap(call.Target);
                if (target is LambdaExpression literal && _module.TryGetFunction(literal.Function, out var immediate))
                {
                    if (call.Arguments.Count == immediate.ParameterCount && CanSpecializeLambda(immediate))
                        BindDirectLambda(owner, call, immediate);
                    return;
                }
                if (target is NameExpression alias && TryGetLocalLambda(owner, alias, out var local))
                {
                    // A read before initialization must still observe the value of the local.
                    if (call.Arguments.Count == local.Function.ParameterCount && local.Initialized)
                        (local.Calls ??= new()).Add(call);
                    return;
                }

                var scope = _module;
                FunctionPlan callee;
                if (TryGetModuleFunction(target as NameExpression, owner, out callee) ||
                    (target is GetPropertyExpression { Object: NameExpression receiver, Property: NameExpression member } &&
                     !HasLocal(owner, receiver) && _module.TryGetSymbol(receiver.Identifier.Value, out var symbol) &&
                     _module.TryGetImportedModule(symbol, out scope) && scope.TryGetExportedFunction(member.Identifier.Value, out callee) &&
                     callee.IsNativeDeclared))
                {
                    var count = Math.Min(
                        call.Arguments.Count,
                        callee.Declaration.Parameters.Count);
                    for (var i = 0; i < count; i++)
                    {
                        if (TypeReferenceFacts.TryGetFunctionType(
                                scope.Declaration,
                                callee.Declaration.Parameters[i].DeclaredType,
                                out var callable))
                        {
                            ApplyArgument(
                                call.Arguments[i],
                                callable,
                                owner,
                                inferredContext: !ReferenceEquals(scope, _module));
                        }
                    }
                    return;
                }

                if (!TryGetHostCallableContract(
                        call,
                        owner,
                        out var argument,
                        out var hostCallable,
                        out var objectArgumentsAllowNull))
                {
                    return;
                }
                ApplyArgument(
                    argument,
                    hostCallable,
                    owner,
                    objectArgumentsAllowNull);
            }

            private void ApplyArgument(
                Expression argumentExpression,
                FunctionTypeDeclaration callable,
                FunctionPlan owner,
                bool objectArgumentsAllowNull = false,
                bool inferredContext = false)
            {
                var argument = Unwrap(argumentExpression);
                FunctionPlan function = null;
                if (argument is LambdaExpression lambda)
                {
                    _module.TryGetFunction(
                        lambda.Function,
                        out function);
                }
                else if (argument is NameExpression name)
                {
                    if (TryGetLocalLambda(owner, name, out var local))
                    {
                        if (local.Contract != null &&
                            (!ReferenceEquals(local.Contract, callable) || local.AllowsNull != objectArgumentsAllowNull))
                            local.Conflict = true;
                        local.Contract = callable;
                        local.AllowsNull = objectArgumentsAllowNull;
                        local.ContractUses++;
                        return;
                    }
                    if (!inferredContext) TryGetModuleFunction(name, owner, out function);
                }
                if (inferredContext) ApplyIfComplete(function, callable, objectArgumentsAllowNull);
                else ApplyContract(argumentExpression, function, callable, objectArgumentsAllowNull);
            }

            private void ApplyContract(Expression argumentExpression, FunctionPlan function,
                FunctionTypeDeclaration callable, bool objectArgumentsAllowNull)
            {
                if (function == null || function.HasRestParameter)
                    return;

                if (function.IsLambda)
                    RecordParameterPredictions(function, callable);
                if (!ValidateCompatibility(
                        argumentExpression,
                        function,
                        callable) ||
                    !HasCompleteNativeSignature(callable))
                {
                    return;
                }
                Apply(
                    function,
                    callable,
                    objectArgumentsAllowNull);
            }

            private bool TryGetLocalLambda(FunctionPlan owner, NameExpression name, out LocalLambda local)
            {
                local = null;
                if (owner.IsModuleInitializer || owner.NestedFunctions.Length == 0) return false;
                var slot = ResolveLocal(owner, name);
                if (!slot.IsValid || owner.LocalSlots[slot.Value].Declaration is not VariableDeclaration
                    { Name: not null, Pattern: null, Initializer: { } initializer } variable ||
                    Unwrap(initializer) is not LambdaExpression lambda ||
                    !_module.TryGetFunction(lambda.Function, out var function)) return false;
                foreach (var cell in owner.CapturedLocalSlots)
                    if (cell.SourceLocal.Equals(slot)) return false;
                local = GetLocalLambda(owner, function, variable);
                return true;
            }

            private LocalLambda GetLocalLambda(FunctionPlan owner, FunctionPlan function, VariableDeclaration variable)
            {
                _localLambdas ??= new(ReferenceEqualityComparer.Instance);
                if (!_localLambdas.TryGetValue(variable, out var local))
                    _localLambdas.Add(variable, local = new LocalLambda(owner, function));
                return local;
            }

            public void ApplyLocalContracts()
            {
                if (_localLambdas == null) return;
                foreach (var local in _localLambdas.Values)
                {
                    // Assignments, escaping reads and uses with another contract keep the ordinary closure.
                    if (!local.Conflict && local.Contract != null && local.References == local.ContractUses)
                        ApplyIfComplete(local.Function, local.Contract, local.AllowsNull);
                    else if (local.Calls != null && local.References == local.Calls.Count && CanSpecializeLambda(local.Function))
                    {
                        local.Function.LocalInvocationSites = local.Calls;
                        foreach (var call in local.Calls) BindDirectLambda(local.Owner, call, local.Function);
                    }
                }
            }

            // New static edges are optional optimizations. A partial or incompatible signature
            // leaves the existing checked callback boundary in charge.
            private void ApplyIfComplete(FunctionPlan function, FunctionTypeDeclaration callable, bool allowsNull)
            {
                if (function != null && !function.HasRestParameter && !function.HasDefaultParameters &&
                    function.UpvalueSlots.Length == 0 && function.CapturedLocalSlots.Length == 0 && HasCompleteNativeSignature(callable))
                    Apply(function, callable, allowsNull);
            }

            private bool CanSpecializeLambda(FunctionPlan lambda)
            {
                return _session.Options.Optimization.Level == OptimizeOptions.Release &&
                    !lambda.HasDefaultParameters && !lambda.HasRestParameter &&
                    lambda.UpvalueSlots.Length == 0 && lambda.CapturedLocalSlots.Length == 0 &&
                    lambda.NestedFunctions.Length == 0 &&
                    lambda.Declaration.Body is BlockStatement { Statements: [ReturnStatement result] } &&
                    IsScalarExpression(result.Expression, lambda);
            }

            private static void BindDirectLambda(FunctionPlan owner, FunctionCallExpression call, FunctionPlan lambda)
            {
                // This body has no calls, observable closure frame or captured storage.
                (owner.DirectLambdaCalls ??= new(ReferenceEqualityComparer.Instance))[call] = lambda;
                lambda.IsDirectCallCandidate = true;
            }

            private static bool IsScalarExpression(Expression expression, FunctionPlan lambda)
            {
                return Unwrap(expression) switch
                {
                    LiteralExpression { Token: NumberToken number } => number.Suffix is not (NumericLiteralSuffix.Int64 or NumericLiteralSuffix.UInt64),
                    LiteralExpression { Token: BooleanToken } => true,
                    NameExpression name => lambda.ResolveLocal(name.Identifier.Value, 0) is var slot && slot.IsValid &&
                        lambda.LocalSlots[slot.Value].IsParameter,
                    BinaryExpression binary => IsScalarExpression(binary.Left, lambda) && IsScalarExpression(binary.Right, lambda),
                    UnaryExpression unary when unary.Operator == Operator.Negate || unary.Operator == Operator.BitwiseNot ||
                        unary.Operator == Operator.LogicalNot => IsScalarExpression(unary.Expression, lambda),
                    _ => false
                };
            }

            // Discover each lambda's contextual facts once, alongside its ABI
            // contract. Partial contracts remain predictions, never declarations.
            private void RecordParameterPredictions(
                FunctionPlan function,
                FunctionTypeDeclaration callable)
            {
                var module = callable.Parent as ModuleDeclaration ?? _module.Declaration;
                var count = Math.Min(function.Declaration.Parameters.Count, callable.Parameters.Count);
                for (var i = 0; i < count; i++)
                {
                    var declared = callable.Parameters[i].DeclaredType;
                    var flow = TypeReferenceFacts.GetFlowType(module, declared, _session.HostExports);
                    if (flow == FlowValueType.None)
                        continue;
                    TypeReferenceFacts.TryGetNativeObject(_session.HostExports, declared, out var native);
                    _module.RecordContextualParameter(function.Id, i, new ContextualParameterType(flow, native));
                }
            }

            private bool TryGetHostCallableContract(
                FunctionCallExpression call,
                FunctionPlan owner,
                out Expression argument,
                out FunctionTypeDeclaration callable,
                out bool objectArgumentsAllowNull)
            {
                argument = null;
                callable = null;
                objectArgumentsAllowNull = false;
                if (Unwrap(call.Target) is not GetPropertyExpression property ||
                    Unwrap(property.Object) is not NameExpression receiver ||
                    Unwrap(property.Property) is not NameExpression member ||
                    HasLocal(owner, receiver))
                {
                    return false;
                }

                if (!_module.TryGetSymbol(receiver.Identifier.Value, out var symbol) ||
                    _module.Symbols[symbol].Declaration is not ImportDeclaration { Module: not null } import ||
                    !_session.HostExports.TryGetPackageTypeName(
                        import.Reference,
                        out var ownerName) ||
                    !_session.HostExports.TryGetGlobal(
                        ownerName,
                        member.Identifier.Value,
                        out var descriptor))
                {
                    return false;
                }

                string callableName = null;
                var argumentFromEnd = 0;
                for (var candidate = descriptor;
                    candidate != null;
                    candidate = candidate.NextOverload)
                {
                    if (candidate.CallableTypeName == null)
                    {
                        continue;
                    }
                    if (callableName != null &&
                        (!StringComparer.Ordinal.Equals(
                            callableName,
                            candidate.CallableTypeName) ||
                         argumentFromEnd !=
                            candidate.CallableArgumentFromEnd ||
                         objectArgumentsAllowNull !=
                            candidate.CallableObjectArgumentsAllowNull))
                    {
                        return false;
                    }
                    callableName = candidate.CallableTypeName;
                    argumentFromEnd =
                        candidate.CallableArgumentFromEnd;
                    objectArgumentsAllowNull =
                        candidate.CallableObjectArgumentsAllowNull;
                }
                var argumentIndex =
                    call.Arguments.Count - argumentFromEnd - 1;
                if (callableName == null ||
                    (uint)argumentIndex >= (uint)call.Arguments.Count ||
                    !import.Module.TryGetFunctionType(
                        callableName,
                        out callable) ||
                    callable.Access != MemberAccess.Export)
                {
                    return false;
                }
                argument = call.Arguments[argumentIndex];
                return argument != null;
            }

            private bool ValidateCompatibility(
                Expression argument,
                FunctionPlan function,
                FunctionTypeDeclaration callable)
            {
                if (!callable.IsStrong)
                {
                    return true;
                }
                if (function.Declaration.Parameters.Count !=
                    callable.Parameters.Count)
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Emission,
                        argument,
                        $"Function value is incompatible with function type '{callable.Name.Value}': expected {callable.Parameters.Count} parameters but found {function.Declaration.Parameters.Count}.");
                }
                for (var i = 0; i < callable.Parameters.Count; i++)
                {
                    var expected =
                        callable.Parameters[i].DeclaredType;
                    var actual =
                        function.Declaration.Parameters[i].DeclaredType;
                    if (actual != null &&
                        expected != null &&
                        !actual.RefersToSameType(expected))
                    {
                        throw new AuroraCompilationException(AuroraCompilationStage.Emission,
                            argument,
                            $"Function value parameter {i + 1} is incompatible with function type '{callable.Name.Value}': expected '{expected.DisplayName}' but found '{actual.DisplayName}'.");
                        }
                }
                if (function.Declaration.ReturnType != null &&
                    callable.ReturnType != null &&
                    !function.Declaration.ReturnType.RefersToSameType(callable.ReturnType))
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Emission,
                        argument,
                        $"Function value return type is incompatible with function type '{callable.Name.Value}': expected '{callable.ReturnType.DisplayName}' but found '{function.Declaration.ReturnType.DisplayName}'.");
                }
                return true;
            }

            private void Apply(
                FunctionPlan function,
                FunctionTypeDeclaration callable,
                bool objectArgumentsAllowNull)
            {
                if (function.Declaration.Parameters.Count !=
                    callable.Parameters.Count)
                {
                    return;
                }
                if (function.HasCallableTypeConflict)
                {
                    return;
                }
                if (function.CallableType != null &&
                    !ReferenceEquals(function.CallableType, callable))
                {
                    function.CallableType = null;
                    function.CallableTypeModule = null;
                    function.IsDirectCallCandidate = function.IsNativeDeclared;
                    function.HasCallableTypeConflict = true;
                    return;
                }

                for (var i = 0; i < callable.Parameters.Count; i++)
                {
                    var expected = callable.Parameters[i].DeclaredType;
                    var actual = function.Declaration.Parameters[i].DeclaredType;
                    // A checked function can serve a wider callable through its ordinary shell.
                    // Its public native entry must keep the stronger declared parameter.
                    if (actual != null && expected == null) return;
                    if (actual != null &&
                        expected != null &&
                        !actual.RefersToSameType(expected))
                    {
                        return;
                    }
                }
                if (function.Declaration.ReturnType != null &&
                    !function.Declaration.ReturnType.RefersToSameType(callable.ReturnType))
                {
                    return;
                }
                if (!function.IsLambda)
                {
                    for (var i = 0;
                        i < function.Declaration.Parameters.Count;
                        i++)
                    {
                        if (function.Declaration.Parameters[i]
                                .DeclaredType == null)
                        {
                            return;
                        }
                    }
                    if (function.Declaration.ReturnType == null)
                    {
                        return;
                    }
                }
                for (var i = 0; i < callable.Parameters.Count; i++)
                {
                    if (function.IsLambda)
                    {
                        var expected =
                            callable.Parameters[i].DeclaredType;
                        if (function.Declaration.Parameters[i].DeclaredType == null &&
                            expected != null)
                        {
                            function.Declaration.Parameters[i].DeclaredType =
                                objectArgumentsAllowNull
                                    ? new TypeReference(
                                        expected.Qualifier,
                                        expected.Token)
                                    {
                                        Declaration = expected.Declaration,
                                        AllowsNull = true
                                    }
                                    : expected;
                        }
                    }
                }
                if (function.IsLambda)
                {
                    function.Declaration.ApplyContextualReturnType(
                        callable.ReturnType);
                }
                function.CallableType = callable;
                function.CallableTypeModule =
                    callable.Parent as ModuleDeclaration ??
                    _module.Declaration;
                function.IsDirectCallCandidate = true;
            }

            private static bool HasCompleteNativeSignature(
                FunctionTypeDeclaration callable)
            {
                if (callable.ReturnType == null)
                {
                    return false;
                }
                for (var i = 0; i < callable.Parameters.Count; i++)
                {
                    if (callable.Parameters[i].Initializer != null ||
                        callable.Parameters[i].IsSpreadOperator)
                    {
                        return false;
                    }
                }
                return true;
            }

            private static bool HasLocal(FunctionPlan function, NameExpression name)
            {
                if (function == null || function.LocalScopes.Length == 0) return false;
                return ResolveLocal(function, name).IsValid || function.ResolveUpvalue(name.Identifier.Value).IsValid;
            }

            private static LocalSlotId ResolveLocal(FunctionPlan function, NameExpression name)
            {
                var scope = 0;
                for (AstNode node = name; node != null; node = node.Parent)
                    if (function.LocalScopeByNode.TryGetValue(node, out scope)) break;
                return function.ResolveLocal(name.Identifier.Value, scope);
            }

            private static Expression Unwrap(Expression expression)
            {
                while (expression is GroupExpression group &&
                    group.Expressions.Count == 1)
                {
                    expression = group.Expressions[0];
                }
                return expression;
            }

            private readonly struct ChildVisitor : IAstChildVisitor
            {
                private readonly Analyzer _owner;
                private readonly FunctionPlan _function;

                public ChildVisitor(
                    Analyzer owner,
                    FunctionPlan function)
                {
                    _owner = owner;
                    _function = function;
                }

                public void Visit(AstNode node)
                {
                    _owner.Visit(node, _function);
                }
            }
        }
    }
}
