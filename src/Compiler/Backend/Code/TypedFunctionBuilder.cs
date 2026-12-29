using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Analysis;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace AuroraScript.Compiler.Backend.Code
{
    internal static partial class TypedFunctionBuilder
    {
        private static Expression UnwrapGroups(Expression expression)
        {
            while (expression is GroupExpression { Expressions.Count: 1 } group)
                expression = group.Expression;
            return expression;
        }

        private static bool IsMutation(Operator op)
        {
            return op == Operator.PreIncrement || op == Operator.PostIncrement ||
                op == Operator.PreDecrement || op == Operator.PostDecrement;
        }

        internal readonly struct LocalDefinition(AstNode write)
        {
            public AstNode Write => write;
            public bool IsMutation => write is UnaryExpression;
            public Expression Value => write switch
            {
                VariableDeclaration declaration => declaration.Initializer,
                AssignmentExpression assignment => assignment.Right,
                _ => (Expression)write
            };
        }

        internal sealed class FunctionBinding
        {
            public FunctionBinding(
                ModulePlan module,
                FunctionPlan function,
                Dictionary<NameExpression, BoundName> names,
                Dictionary<VariableDeclaration, LocalSlotId> declarations,
                IReadOnlyList<ReturnStatement> returns,
                IReadOnlyList<FunctionCallExpression> calls,
                int bodyCallStart,
                int expressionCount,
                DirectParameterInference parameters)
            {
                Module = module;
                Function = function;
                Names = names;
                Declarations = declarations;
                Returns = returns;
                Calls = calls;
                BodyCallStart = bodyCallStart;
                ExpressionCount = expressionCount;
                Parameters = parameters;
                LocalDefinitions = new FunctionLocalDefinitions(this);
                HasDirectFunctionReference = function.DirectLambdaCalls != null;
                foreach (var binding in names.Values)
                {
                    HasDirectFunctionReference |= binding.DirectFunction.IsValid;
                    HasUpvalueReference |= binding.Upvalue.IsValid;
                }
            }

            public ModulePlan Module { get; }
            public FunctionPlan Function { get; }
            public Dictionary<NameExpression, BoundName> Names { get; }
            public Dictionary<VariableDeclaration, LocalSlotId> Declarations { get; }
            public IReadOnlyList<ReturnStatement> Returns { get; }
            public IReadOnlyList<FunctionCallExpression> Calls { get; }
            public int BodyCallStart { get; }
            public int ExpressionCount { get; }
            public DirectParameterInference Parameters { get; }
            public bool HasDirectFunctionReference { get; }
            public bool HasUpvalueReference { get; }
            public bool TryGetCallee(FunctionCallExpression call, out FunctionId id, out bool scalarLambda)
            {
                if (Function.DirectLambdaCalls?.TryGetValue(call, out var lambda) == true)
                {
                    id = lambda.Id;
                    scalarLambda = true;
                    return true;
                }
                scalarLambda = false;
                id = call.Target is NameExpression name && Names.TryGetValue(name, out var binding)
                    ? binding.DirectFunction : FunctionId.Invalid;
                return id.IsValid;
            }

            internal LocalClosurePlan Closures { get; set; }
            public FunctionLocalDefinitions LocalDefinitions { get; }
        }

        public static TypedFunctionCode Build(
            ModulePlan module,
            FunctionPlan function)
        {
            return Build(
                module,
                function,
                new HostExportCatalog(Array.Empty<Type>()));
        }

        public static TypedFunctionCode Build(
            ModulePlan module,
            FunctionPlan function,
            HostExportCatalog hostExports,
            DirectParameterType[] parameterTypes = null,
            IReadOnlyDictionary<FunctionId, FlowValueType> directReturnTypes = null,
            DirectParameterType[][] directParameterTypes = null,
            IReadOnlyDictionary<FunctionId, FlowValueType> universalReturnTypes = null,
            IReadOnlyDictionary<FunctionId, FlowValueType[]> upvalueTypes = null)
        {
            ArgumentNullException.ThrowIfNull(hostExports);

            return Analyze(
                Bind(module, function),
                hostExports,
                parameterTypes,
                directReturnTypes,
                directParameterTypes,
                universalReturnTypes,
                upvalueTypes);
        }

        internal static FunctionBinding Bind(
            ModulePlan module,
            FunctionPlan function)
        {
            ArgumentNullException.ThrowIfNull(module);
            ArgumentNullException.ThrowIfNull(function);

            return Bind(
                module,
                function,
                BuildDirectFunctionMap(module));
        }

        internal static FunctionBinding BindModule(ModulePlan module, FunctionBinding[] bindings)
        {
            ArgumentNullException.ThrowIfNull(module);
            var directFunctions = BuildDirectFunctionMap(module);
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                bindings[function.Id.Value] = Bind(
                    module,
                    function,
                    directFunctions);
            }
            foreach (var function in module.Functions)
            {
                var owner = bindings[function.Id.Value];
                if (owner.Calls.Count != 0)
                    owner.Closures = LocalClosurePlan.Analyze(owner, bindings);
            }
            return Bind(module, module.InitializerFunction, directFunctions);
        }

        private static FunctionBinding Bind(
            ModulePlan module,
            FunctionPlan function,
            Dictionary<SymbolId, FunctionId> directFunctions)
        {
            var binder = new NameBinder(module, function, directFunctions);
            binder.Bind();
            return new FunctionBinding(
                module,
                function,
                binder.Names,
                binder.Declarations,
                binder.Returns ?? (IReadOnlyList<ReturnStatement>)Array.Empty<ReturnStatement>(),
                binder.Calls ?? (IReadOnlyList<FunctionCallExpression>)Array.Empty<FunctionCallExpression>(),
                binder.BodyCallStart,
                binder.ExpressionCount,
                binder.Parameters);
        }

        internal static TypedFunctionCode Analyze(
            FunctionBinding binding,
            HostExportCatalog hostExports,
            DirectParameterType[] parameterTypes = null,
            IReadOnlyDictionary<FunctionId, FlowValueType> directReturnTypes = null,
            DirectParameterType[][] directParameterTypes = null,
            IReadOnlyDictionary<FunctionId, FlowValueType> universalReturnTypes = null,
            IReadOnlyDictionary<FunctionId, FlowValueType[]> upvalueTypes = null,
            Func<Expression, CallableReturnPrediction?> callableReturnPrediction = null)
        {
            ArgumentNullException.ThrowIfNull(binding);
            ArgumentNullException.ThrowIfNull(hostExports);

            TypeAnalyzer CreateAnalyzer() => new TypeAnalyzer(
                binding,
                hostExports,
                parameterTypes,
                directReturnTypes,
                directParameterTypes,
                universalReturnTypes,
                upvalueTypes != null &&
                    upvalueTypes.TryGetValue(binding.Function.Id, out var functionUpvalues)
                        ? functionUpvalues
                        : null,
                callableReturnPrediction);
            var analyzer = CreateAnalyzer();
            var code = analyzer.Analyze();
            var arrays = analyzer.FindNumericArrays();
            if (arrays == null) return code;

            // Narrowing element reads can change overload selection and storage
            // of dependent locals. Solve from the original inputs, then check
            // every premise again before accepting the new representation.
            var fallthrough = binding.Function.BodyFallthrough;
            var refined = CreateAnalyzer();
            var result = refined.Analyze(arrays);
            var verified = refined.FindNumericArrays();
            foreach (var (slot, element) in arrays)
                if (verified == null || !verified.TryGetValue(slot, out var actual) || actual != element)
                {
                    binding.Function.BodyFallthrough = fallthrough;
                    return code;
                }
            return result;
        }

        private static Dictionary<SymbolId, FunctionId> BuildDirectFunctionMap(
            ModulePlan module)
        {
            var result = new Dictionary<SymbolId, FunctionId>();
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                if (function.IsModuleFunction && function.IsDirectCallCandidate &&
                    !string.IsNullOrEmpty(function.Name) &&
                    module.TryGetSymbol(function.Name, out var symbol))
                {
                    result[symbol] = function.Id;
                }
            }
            return result;
        }

        private sealed partial class NameBinder
        {
            private readonly ModulePlan _module;
            private readonly FunctionPlan _function;
            private int _scope;
            private readonly Dictionary<SymbolId, FunctionId> _directFunctions;
            private Statement _breakTarget;
            private int _breakFinallyDepth;
            private Statement _loop;
            private int _loopFinallyDepth;
            private int _finallyDepth;
            public List<ReturnStatement> Returns { get; private set; }
            public List<FunctionCallExpression> Calls { get; private set; }
            public int BodyCallStart { get; private set; }
            public int ExpressionCount { get; private set; }
            public DirectParameterInference Parameters { get; private set; }

            public NameBinder(
                ModulePlan module,
                FunctionPlan function,
                Dictionary<SymbolId, FunctionId> directFunctions)
            {
                _module = module;
                _function = function;
                // The declaration walk already visits the references on both sides of
                // destructuring. Reserve the binding table once, including repeated targets.
                Names = new Dictionary<NameExpression, BoundName>(
                    function.IsModuleInitializer ? 0 : function.NameReferenceCount, ReferenceEqualityComparer.Instance);
                _directFunctions = directFunctions;

                // Destructured declarations share one entry across consecutive slots.
                var declarationCount = 0;
                for (var i = 0; i < function.LocalSlots.Length; i++)
                    if (function.LocalSlots[i].Declaration is VariableDeclaration variable &&
                        (i == 0 || function.LocalSlots[i - 1].Declaration != variable))
                        declarationCount++;
                Declarations = new Dictionary<VariableDeclaration, LocalSlotId>(declarationCount, ReferenceEqualityComparer.Instance);
                for (var i = 0; i < function.LocalSlots.Length; i++)
                {
                    if (function.LocalSlots[i].Declaration is VariableDeclaration declaration)
                    {
                        Declarations.TryAdd(declaration, function.LocalSlots[i].Id);
                    }
                }
            }

            public Dictionary<NameExpression, BoundName> Names { get; }
            public Dictionary<VariableDeclaration, LocalSlotId> Declarations { get; }

            public void Bind()
            {
                var declaration = _function.Declaration;
                if (declaration == null)
                {
                    return;
                }

                for (var i = 0; i < declaration.Parameters.Count; i++)
                {
                    BindExpression(declaration.Parameters[i].Initializer);
                }
                BodyCallStart = Calls?.Count ?? 0;
                if (_function.IsDirectCallCandidate && _function.ParameterCount > 0)
                    Parameters = new DirectParameterInference(_module, _function);
                BindNode(declaration.Body);
            }

            private void BindNode(AstNode node)
            {
                switch (node)
                {
                    case null:
                        return;
                    case Statement statement:
                        BindStatement(statement);
                        return;
                    case Expression expression:
                        BindExpression(expression);
                        return;
                }
            }

            private void BindStatement(Statement statement)
            {
                var parent = _scope;
                if (statement is BlockStatement or TryStatement &&
                    _function.LocalScopeByNode != null &&
                    _function.LocalScopeByNode.TryGetValue(statement, out var scope))
                    _scope = scope;
                try
                {
                    switch (statement)
                    {
                        case BlockStatement block:
                            for (var i = 0; i < block.Functions.Count; i++) BindStatement(block.Functions[i]);
                            for (var i = 0; i < block.Statements.Count; i++) BindStatement(block.Statements[i]);
                            break;
                        case VariableDeclaration variable:
                            BindExpression(variable.Pattern);
                            BindExpression(variable.Initializer);
                            break;
                        case FunctionDeclaration nested:
                            // Nested bodies are compiled as their own FunctionPlan.
                            if (nested.Flags == FunctionFlags.Declare)
                            {
                                BindNode(nested.Body);
                            }
                            break;
                        case ExpressionStatement expression:
                            BindExpression(expression.Expression);
                            break;
                        case ReturnStatement @return:
                            if (_function.IsModuleInitializer)
                                throw new AuroraCompilationException(AuroraCompilationStage.Binding, @return, "Return requires a function.");
                            (Returns ??= new()).Add(@return);
                            _function.HasReturnInFinally |= _finallyDepth != 0;
                            BindExpression(@return.Expression);
                            break;
                        case BreakStatement:
                            if (_breakTarget is SwitchStatement target)
                                _function.Switches[target].HasBreak = true;
                            if (_breakTarget != null && _finallyDepth > _breakFinallyDepth)
                                (_function.LoopsWithFinallyTransfer ??= new()).Add(_breakTarget);
                            break;
                        case SwitchStatement selection:
                            BindSwitch(selection);
                            break;
                        case ContinueStatement:
                            if (_loop != null && _finallyDepth > _loopFinallyDepth)
                                (_function.LoopsWithFinallyTransfer ??= new()).Add(_loop);
                            break;
                        case SyncStatement sync:
                            _function.HasProtectedRegion = true;
                            BindExpression(sync.Target);
                            BindExpression(sync.Timeout);
                            BindNode(sync.Body);
                            BindNode(sync.Failed);
                            break;
                        case IfStatement @if:
                            BindExpression(@if.Condition);
                            BindNode(@if.Body);
                            BindNode(@if.Else);
                            break;
                        case WhileStatement @while:
                            BindExpression(@while.Condition);
                            BindLoop(@while, @while.Body);
                            break;
                        case ForStatement @for:
                            BindNode(@for.Initializer);
                            BindExpression(@for.Condition);
                            BindExpression(@for.Incrementor);
                            BindLoop(@for, @for.Body);
                            break;
                        case ForInStatement forIn:
                            BindNode(forIn.Initializer);
                            if (forIn.Initializer?.IsConst == true)
                            {
                                BindExpression(forIn.Iterator.Right);
                                _scope = _function.LocalScopeByNode[forIn.Body];
                                BindExpression(forIn.Iterator.Left);
                            }
                            else BindExpression(forIn.Iterator);
                            BindLoop(forIn, forIn.Body);
                            break;
                        case TryStatement @try:
                            _function.HasProtectedRegion = true;
                            BindNode(@try.Body);
                            BindNode(@try.CatchBody);
                            _finallyDepth++;
                            BindNode(@try.FinallyBody);
                            _finallyDepth--;
                            break;
                        case ThrowStatement @throw:
                            BindExpression(@throw.Expression);
                            break;
                        case DeleteStatement delete:
                            BindExpression(delete.Expression);
                            break;
                    }
                }
                finally
                {
                    _scope = parent;
                }
            }

            private void BindLoop(Statement loop, Statement body)
            {
                var previous = (_loop, _loopFinallyDepth, _breakTarget, _breakFinallyDepth);
                _loop = _breakTarget = loop;
                _loopFinallyDepth = _breakFinallyDepth = _finallyDepth;
                BindNode(body);
                (_loop, _loopFinallyDepth, _breakTarget, _breakFinallyDepth) = previous;
            }

            private void BindName(NameExpression name)
            {
                var binding = Names[name] = ResolveName(name);
                if (binding.IsLocal)
                    Parameters?.RecordUse(_module, name, binding.Local.Value - _function.FirstParameterSlot, Names);
            }

            private void BindExpression(Expression expression)
            {
                if (expression == null)
                {
                    return;
                }

                ExpressionCount++;
                // Expressions inherit the statement scope. A lambda has its own binder.
                switch (expression)
                {
                    case IsExpression test:
                        BindExpression(test.Value);
                        break;
                    case CheckExpression check:
                        BindExpression(check.Value);
                        break;
                    case TypedDocumentExpression tdoc:
                        BindExpression(tdoc.Value);
                        break;
                    case NameExpression name:
                        BindName(name);
                        break;
                    case ConditionalExpression conditional:
                        BindExpression(conditional.Condition);
                        BindExpression(conditional.WhenTrue);
                        BindExpression(conditional.WhenFalse);
                        break;
                    case BinaryExpression binary:
                        BindExpression(binary.Left);
                        BindExpression(binary.Right);
                        break;
                    case AssignmentExpression assignment:
                        if (assignment.Left is DestructuringPattern pattern)
                        {
                            // Write-only names need bindings, but no expression facts.
                            for (var i = 0; i < pattern.Count; i++)
                                if (pattern.TargetAt(i) is { } targetName) BindName(targetName);
                        }
                        else BindExpression(assignment.Left);
                        BindExpression(assignment.Right);
                        break;
                    case CompoundExpression compound:
                        BindExpression(compound.Left);
                        BindExpression(compound.Right);
                        break;
                    case UnaryExpression unary:
                        BindExpression(unary.Expression);
                        break;
                    case GroupExpression group:
                        for (var i = 0; i < group.Expressions.Count; i++) BindExpression(group.Expressions[i]);
                        break;
                    case FunctionCallExpression call:
                        (Calls ??= new()).Add(call);
                        BindExpression(call.Target);
                        BindImportedCall(call);
                        if (!call.HasSpread && call.Target is NameExpression target &&
                            Names[target].ModuleSymbol is { IsValid: true } symbol &&
                            _module.TryGetFunction(_module.Symbols[symbol].Declaration, out var callee) &&
                            callee.IsModuleFunction && callee.Visibility == FunctionVisibility.ModuleVisible &&
                            !callee.IsReassigned && callee.ParameterCount == call.Arguments.Count)
                            callee.HasFixedModuleCall = true;
                        for (var i = 0; i < call.Arguments.Count; i++) BindExpression(call.Arguments[i]);
                        break;
                    case GetPropertyExpression property:
                        BindExpression(property.Object);
                        ValidateMemberName(property.Object, property.Property);
                        BindConstantProperty(property);
                        // A member name is a key, not a lexical name.
                        if (property.Property is not NameExpression) BindExpression(property.Property);
                        break;
                    case SetPropertyExpression property:
                        BindExpression(property.Object);
                        ValidateMemberName(property.Object, property.Property);
                        if (property.Property is not NameExpression) BindExpression(property.Property);
                        BindExpression(property.Value);
                        break;
                    case GetElementExpression element:
                        BindExpression(element.Object);
                        BindExpression(element.Index);
                        break;
                    case SetElementExpression element:
                        BindExpression(element.Object);
                        BindExpression(element.Index);
                        BindExpression(element.Value);
                        break;
                    case ArrayLiteralExpression array:
                        for (var i = 0; i < array.Elements.Count; i++) BindExpression(array.Elements[i]);
                        break;
                    case MapExpression map:
                        for (var i = 0; i < map.Entries.Count; i++) BindExpression(map.Entries[i]);
                        break;
                    case MapKeyValueExpression entry:
                        BindExpression(entry.Value);
                        break;
                    case TemplateStringExpression template:
                        for (var i = 0; i < template.Parts.Count; i++) BindExpression(template.Parts[i].Expression);
                        break;
                    case IncludedExpression included:
                        BindExpression(included.Left);
                        BindExpression(included.Right);
                        break;
                    case InExpression @in:
                        BindExpression(@in.Left);
                        BindExpression(@in.Right);
                        break;
                    case NewExpression @new:
                        BindExpression(@new.Expression);
                        break;
                    case SpreadExpression spread:
                        BindExpression(spread.Expression);
                        break;
                }
            }

            private void BindImportedCall(FunctionCallExpression call)
            {
                if (!call.HasSpread && TypeReferenceFacts.GetImportedFunction(_module, Names, call.Target)
                    is { IsNativeDeclared: true } target)
                    _function.ImportedNativeCalls[call] = target;
            }

            private void BindConstantProperty(GetPropertyExpression property)
            {
                var root = property.Object is GetPropertyExpression parent ? parent.Object : property.Object;
                if (root is NameExpression name && Names.TryGetValue(name, out var binding) &&
                    (!binding.IsLocal && !binding.Upvalue.IsValid && binding.ModuleSymbol.IsValid || binding.IsUnshadowedGlobal) &&
                    ModuleConstInliningAnalyzer.TryResolvePropertyConstantInfo(_module, property, out var constant))
                    _function.SetConstantProperty(property, constant);
            }

            private void ValidateMemberName(Expression owner, Expression property)
            {
                while (owner is GroupExpression { Expressions.Count: 1 } group) owner = group.Expression;
                if (owner is not NameExpression alias || property is not NameExpression member ||
                    !Names.TryGetValue(alias, out var binding) || binding.IsLocal || binding.Upvalue.IsValid)
                    return;
                if (binding.IsUnshadowedGlobal &&
                    ModuleConstInliningAnalyzer.TryNumericConstant(binding.Name, member.Identifier.Value, out _) &&
                    (owner.Parent is SetPropertyExpression || owner.Parent?.Parent is DeleteStatement ||
                     owner.Parent?.Parent is CompoundExpression compound && compound.Left == owner.Parent ||
                     owner.Parent?.Parent is AssignmentExpression assignment && assignment.Left == owner.Parent ||
                     owner.Parent?.Parent is UnaryExpression unary && IsMutation(unary.Operator)))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, member,
                        $"Constant '{binding.Name}.{member.Identifier.Value}' is read-only.");
                foreach (var import in _module.Declaration.Imports)
                {
                    if (!import.Include && import.Name?.Value == binding.Name &&
                        import.Module?.IsExportedTypeOnly(member.Identifier.Value) == true)
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, member,
                            $"Type '{binding.Name}.{member.Identifier.Value}' is compile-time only and cannot be used as a value.");
                }
            }

            private BoundName ResolveName(NameExpression expression)
            {
                var name = expression.Identifier?.Value;
                if (string.IsNullOrEmpty(name))
                {
                    return default;
                }

                var local = _function.ResolveLocal(name, _scope, expression);
                var upvalue = local.IsValid ? UpvalueSlotId.Invalid : _function.ResolveUpvalue(name);
                // Initializer variables have local storage and an observable module
                // binding. A local slot alone does not prove that a read can use it.
                var moduleSymbol = (local.IsValid && (!_function.IsModuleInitializer || _function.LocalSlots[local.Value].ScopeId != 0)) || upvalue.IsValid || !_module.TryGetSymbol(name, out var symbol)
                    ? SymbolId.Invalid
                    : symbol;
                if (!local.IsValid && !upvalue.IsValid && !moduleSymbol.IsValid &&
                    _function.PatternLocals?.ContainsKey(name) == true)
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, expression,
                        IsExpression.Unassigned(name), "AS2203");
                if (!local.IsValid && !upvalue.IsValid && !moduleSymbol.IsValid &&
                    (_module.Declaration.TryGetFunctionType(name, out _) ||
                     _module.Declaration.TryGetAmbientFunctionType(name, out _)))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, expression,
                        $"Function type '{name}' is compile-time only and cannot be used as a value.");
                if (!local.IsValid && !upvalue.IsValid && !moduleSymbol.IsValid && _module.Declaration.TryGetType(name, out _))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, expression,
                        $"Type '{name}' is compile-time only and cannot be used as a value.");
                var directFunction = moduleSymbol.IsValid && _directFunctions.TryGetValue(moduleSymbol, out var direct)
                    ? direct
                    : FunctionId.Invalid;
                var constant = default(InlineConstant);
                var hasConstant = moduleSymbol.IsValid &&
                    _module.TryGetInlineConstantInfo(moduleSymbol, out constant);
                var isDeclaredOnly = _module.IsDeclaredOnly(name);
                return new BoundName(
                    name,
                    local,
                    upvalue,
                    moduleSymbol,
                    directFunction,
                    constant.Value,
                    constant.NumericHint,
                    hasConstant,
                    isDeclaredOnly,
                    isContext: _function.IsModuleInitializer && _module.Declaration.TryGetContext(name, out _));
            }

        }

        private sealed partial class TypeAnalyzer : IExpressionTypes
        {
            private readonly FunctionBinding _binding;
            private readonly ModulePlan _module;
            private readonly FunctionPlan _function;
            private readonly Dictionary<NameExpression, BoundName> _names;
            private readonly Dictionary<VariableDeclaration, LocalSlotId> _declarations;
            private readonly HostExportCatalog _hostExports;
            private readonly ClrTypeCatalog _clrCatalog;
            private readonly ExpressionFacts _expressions;
            private Dictionary<FunctionCallExpression, HostNativeMethodDescriptor> _nativeCalls;
            private Dictionary<FunctionCallExpression, HostExportDescriptor> _hostCalls;
            private Func<Expression, FlowValueType> _hostArgumentType;
            private Func<Expression, FlowValueType> HostArgumentType => _hostArgumentType ??= GetExpressionType;
            private Func<Expression, Type> _clrArgumentType;
            Type IExpressionTypes.GetNativeArgumentType(Expression expression) =>
                _nativeObjectTypes?.GetValueOrDefault(expression)?.ClrType;
            private Dictionary<Expression, TypeDeclaration> _structuralTypes;
            private Dictionary<Expression, HostNativeObjectDescriptor> _nativeObjectTypes;
            private readonly FlowValueType[] _locals;
            private Dictionary<Expression, Type> _clrTypes;
            private Dictionary<FunctionCallExpression, MethodBase> _clrCalls;
            private Dictionary<Expression, MemberInfo> _clrMembers;
            private readonly LocalShape[] _entryShapes;
            private LocalShape[] _localShapes;
            private Stack<LocalShape[]> _freeShapes;
            private enum ReadDependency : byte { None, Type, Range }

            private struct LocalState
            {
                public FlowValueType FixedStorage;
                public NativeCoercionKind Demand;
                public bool CannotCoerce;
                public ReadDependency Dependency;
                public bool IsBoundedCounter;
                public bool ExcludesZero;
            }

            private readonly LocalState[] _slotStates;
            private readonly bool[] _unobservedInitialNulls;
            private readonly IReadOnlyDictionary<FunctionId, FlowValueType> _directReturnTypes;
            private readonly IReadOnlyDictionary<FunctionId, FlowValueType> _universalReturnTypes;
            private readonly DirectParameterType[][] _directParameterTypes;
            private readonly FlowValueType[] _upvalueTypes;
            private LocalSlotId _activeInduction = LocalSlotId.Invalid;
            private readonly bool _optimisticDirect;
            private readonly Func<Expression, CallableReturnPrediction?> _callableReturnPrediction;
            private readonly List<LocalDefinition>[] _localDefinitions;
            private readonly bool[] _definitionCandidates;
            private bool _needsReanalysis;
            private FlowValueType _passReturnType;
            private bool _sawReturn;

            public TypeAnalyzer(
                FunctionBinding binding,
                HostExportCatalog hostExports,
                DirectParameterType[] parameterTypes,
                IReadOnlyDictionary<FunctionId, FlowValueType> directReturnTypes,
                DirectParameterType[][] directParameterTypes,
                IReadOnlyDictionary<FunctionId, FlowValueType> universalReturnTypes,
                FlowValueType[] upvalueTypes,
                Func<Expression, CallableReturnPrediction?> callableReturnPrediction)
            {
                _binding = binding;
                var module = binding.Module;
                var function = binding.Function;
                _module = module;
                _callableReturnPrediction = callableReturnPrediction;
                _function = function;
                _upvalueTypes = upvalueTypes;
                _names = binding.Names;
                _declarations = binding.Declarations;
                _hostExports = hostExports;
                _clrCatalog = hostExports.ClrTypes;
                _expressions = new(binding.ExpressionCount);
                _locals = new FlowValueType[function.LocalSlots.Length];
                _slotStates = new LocalState[function.LocalSlots.Length];
                _localDefinitions = binding.LocalDefinitions.Definitions;
                _definitionCandidates = binding.LocalDefinitions.Candidates;
                _unobservedInitialNulls = binding.LocalDefinitions.UnobservedInitialNulls;
                _directReturnTypes = directReturnTypes;
                _universalReturnTypes = universalReturnTypes;
                _directParameterTypes = directParameterTypes;
                _optimisticDirect = parameterTypes != null;

                var parameterIndex = 0;
                for (var i = 0; i < function.LocalSlots.Length; i++)
                {
                    if (function.LocalSlots[i].IsParameter)
                    {
                        var checkedType = function.LocalSlots[i].Declaration is
                            ParameterDeclaration parameter
                                ? TypeReferenceFacts.GetFlowType(
                                    module.Declaration,
                                    parameter.DeclaredType,
                                    hostExports)
                                : FlowValueType.None;
                        var directParameter = parameterTypes != null &&
                            parameterIndex < parameterTypes.Length &&
                            parameterTypes[parameterIndex].Type != FlowValueType.None
                                ? parameterTypes[parameterIndex]
                                : default;
                        var parameterType = checkedType == FlowValueType.Number &&
                            directParameter.IsInt32Coercion
                            ? FlowValueType.Int32
                            : checkedType != FlowValueType.None
                                ? checkedType
                                : directParameter.Type != FlowValueType.None
                                    ? FlowValueTypeFacts.GetDirectLocalType(directParameter)
                                    : FlowValueType.Dynamic;
                        // Every closure cell stores a ScriptDatum, including typed parameters.
                        _locals[i] = IsCaptured(function.LocalSlots[i].Id)
                                ? FlowValueType.Dynamic
                                : parameterType;
                        // Only a declared type that is also the storage pins the
                        // slot. A declared Number that every use narrows to a
                        // bitwise Int32 must stay free to widen again.
                        if (checkedType != FlowValueType.None && _locals[i] == checkedType)
                        {
                            _slotStates[i].FixedStorage = checkedType;
                        }
                        if (function.LocalSlots[i].Declaration is
                                ParameterDeclaration typedParameter &&
                            TypeReferenceFacts.TryGetCustomType(
                                module.Declaration,
                                typedParameter.DeclaredType,
                                out var parameterStructuralType))
                        {
                            (_localShapes ??= new LocalShape[_locals.Length])[i].Structural = parameterStructuralType;
                        }
                        if (function.LocalSlots[i].Declaration is
                                ParameterDeclaration nativeParameter &&
                            !IsCaptured(function.LocalSlots[i].Id) &&
                            TypeReferenceFacts.TryGetNativeObject(
                                hostExports,
                                nativeParameter.DeclaredType,
                                out var parameterNativeType))
                        {
                            (_localShapes ??= new LocalShape[_locals.Length])[i].Native = parameterNativeType;
                            if (_locals[i] == FlowValueType.None ||
                                _locals[i] == FlowValueType.Dynamic)
                            {
                                _locals[i] = FlowValueType.Object;
                            }
                        }
                        if (function.LocalSlots[i].Declaration is
                                ParameterDeclaration clrParameter &&
                            TypeReferenceFacts.TryGetClrType(
                                hostExports,
                                clrParameter.DeclaredType,
                                out var parameterClrType))
                        {
                            (_localShapes ??= new LocalShape[_locals.Length])[i].Clr = parameterClrType;
                            _locals[i] = FlowValueType.Object;
                        }
                        parameterIndex++;
                    }
                    else if (function.LocalSlots[i].Declaration is ContextDeclaration context)
                    {
                        _locals[i] = FlowValueType.Object;
                        if (TypeReferenceFacts.TryGetNativeObject(
                            hostExports,
                            context.DeclaredType,
                            out var contextNative))
                        {
                            (_localShapes ??= new LocalShape[_locals.Length])[i].Native = contextNative;
                        }
                    }
                    else if (function.LocalSlots[i].Declaration is FunctionDeclaration &&
                        !IsCaptured(function.LocalSlots[i].Id) && binding.LocalDefinitions.WrittenLocals[i] == LocalWriteKind.None)
                    {
                        // A block initializes its nested functions before executing statements.
                        _locals[i] = FlowValueType.Object;
                        (_localShapes ??= new LocalShape[_locals.Length])[i].Native = HostNativeObjectDescriptor.Closure;
                    }
                    else if (function.LocalSlots[i].Declaration is VariableDeclaration { Parent: IsExpression, DeclaredType: { } contract } &&
                        !IsCaptured(function.LocalSlots[i].Id))
                    {
                        _slotStates[i].FixedStorage = _locals[i] = TypeReferenceFacts.GetFlowType(module.Declaration, contract, hostExports);
                        var shape = ContractShape(contract);
                        shape.NonNull = contract.Name != "Null";
                        (_localShapes ??= new LocalShape[_locals.Length])[i] = shape;
                    }
                    else if (function.LocalSlots[i].Declaration is VariableDeclaration { DeclaredType: { } declared } variable &&
                        !IsCaptured(function.LocalSlots[i].Id) && (_definitionCandidates[i] || variable.Parent is ForInStatement))
                    {
                        _slotStates[i].FixedStorage = _locals[i] =
                            TypeReferenceFacts.GetFlowType(module.Declaration, declared, hostExports);
                    }
                    else if (!_definitionCandidates[i])
                    {
                        _locals[i] = FlowValueType.Dynamic;
                    }
                    else if (_localDefinitions[i].Count > 1 && TryGetSignInvariant(i, out var magnitude))
                    {
                        _slotStates[i].ExcludesZero = true;
                        _slotStates[i].FixedStorage = _locals[i] = FlowValueType.Int32;
                        (_invariantIntegerRanges ??= new())[i] = (-magnitude, magnitude);
                    }
                }
                // The last assignment of a pass cannot seed the next pass.
                _entryShapes = _localShapes;
                _localShapes = null;
            }

            public TypedFunctionCode Analyze(Dictionary<int, FlowValueType> numericArrays = null)
            {
                _numericArrays = numericArrays;
                var body = _function.Declaration?.Body as Statement;
                AnalyzeToFixedPoint(body);
                if (PlanLocalStorage()) AnalyzeToFixedPoint(body);

                // The budget limits optional precision only. Each accepted invariant
                // is proven against all definitions and gets a complete type pass.
                var rangeBudget = Math.Max(4, _locals.Length + 2);
                while (rangeBudget-- > 0 && ApplyProvenIntegerRanges())
                    AnalyzeToFixedPoint(body);
                var returnType = _sawReturn
                    ? _passReturnType
                    : FlowValueType.Null;
                if (_function.BodyFallthrough != Fallthrough.Never)
                    returnType = FlowValueTypeFacts.Merge(returnType, FlowValueType.Null);
                var declaredReturnType = TypeReferenceFacts.GetFlowType(
                    _module.Declaration, _function.Declaration?.ReturnType, _hostExports);
                if (declaredReturnType != FlowValueType.None &&
                    !(_optimisticDirect &&
                        declaredReturnType == FlowValueType.Numeric &&
                        FlowValueTypeFacts.IsNumeric(returnType)))
                {
                    returnType = declaredReturnType;
                }
                // Expression facts are flow-sensitive. A CLR local, however, must
                // hold every write, including the initializer. Only declared native
                // contracts can pin a reassigned slot to a specific CLR class.
                var writtenLocals = _binding.LocalDefinitions.WrittenLocals;
                HostNativeObjectDescriptor[] nativeLocals = null;
                if (_nativeObjectTypes != null || _entryShapes != null)
                {
                    for (var i = 0; i < writtenLocals.Length; i++)
                    {
                        var native = _entryShapes?[i].Native;
                        // A branch-local slot outlives the flow snapshot of its initializer.
                        if (writtenLocals[i] == LocalWriteKind.None && _definitionCandidates[i] &&
                            _function.LocalSlots[i].Declaration is VariableDeclaration { Initializer: { } initializer } variable)
                        {
                            native = variable.DeclaredType == null
                                ? _nativeObjectTypes?.GetValueOrDefault(initializer)
                                : ContractShape(variable.DeclaredType).Native;
                        }
                        if (native != null)
                            (nativeLocals ??= new HostNativeObjectDescriptor[_locals.Length])[i] = native;
                    }
                }

                return new TypedFunctionCode(
                    _function,
                    _names,
                    _declarations,
                    _expressions,
                    _structuralTypes,
                    _nativeObjectTypes,
                    _locals,
                    nativeLocals ?? Array.Empty<HostNativeObjectDescriptor>(),
                    writtenLocals,
                    returnType,
                    _nativeCalls,
                    _hostCalls,
                    _clrTypes,
                    _clrCalls,
                    _clrMembers)
                {
                    Constants = _binding.LocalDefinitions.Constants,
                    Calls = _binding.Calls,
                    UnusedStores = _binding.LocalDefinitions.UnusedStores,
                    NumericArrays = _numericArrays,
                    Closures = _binding.Closures,
                    ScalarFields = _binding.LocalDefinitions.HasFieldCandidates ? _binding.LocalDefinitions.ScalarFields(GetExpressionType) : null,
                    ModuleCachedReads = _moduleCachedReads,
                    ReducedDividends = _reducedDividends,
                    LocalIntegerRanges = _invariantIntegerRanges
                };
            }

            private void AnalyzeToFixedPoint(Statement body)
            {
                // Within this phase MergeLocal can only widen a finite set of
                // storage types. Never emit a pass with stale earlier reads.
                do
                {
                    PrepareAnalysisPass();
                    _function.BodyFallthrough = AnalyzeStatement(body);
                    if (_needsReanalysis && _binding.LocalDefinitions.HasCopies) PropagateCopyTypes();
                }
                while (_needsReanalysis);
            }

            // A late write can widen a source after an earlier read. Pass that
            // widening along direct copies before repeating the full body. This
            // never substitutes for rechecking calls, guards and return types.
            private void PropagateCopyTypes()
            {
                var definitions = _binding.LocalDefinitions;
                var order = definitions.CopyOrder;
                for (var i = 0; i < _locals.Length; i++)
                {
                    var slot = order?[i] ?? i;
                    if (!_definitionCandidates[slot] || _slotStates[slot].FixedStorage != FlowValueType.None ||
                        _locals[slot] == FlowValueType.Dynamic) continue;
                    foreach (var definition in _localDefinitions[slot])
                    {
                        var source = definitions.CopySource(definition.Value);
                        if (source < 0 || source == slot) continue;
                        var type = _locals[source];
                        // A guarded Number read can be narrower than its slot.
                        if (type == FlowValueType.Number && _expressions.IsRefinedInt32(UnwrapGroups(definition.Value)))
                            continue;
                        _locals[slot] = FlowValueTypeFacts.Merge(_locals[slot], type);
                    }
                }
            }

            private void PrepareAnalysisPass()
            {
                ReleaseShapes(_localShapes);
                _localShapes = CopyShapes(_entryShapes);
                _needsReanalysis = false;
                _passReturnType = FlowValueType.None;
                _sawReturn = false;
                _guardedIntegerRanges?.Clear();
                _reducedDividends?.Clear();
                _indexBounds?.Clear();
                _boundedArrayReads?.Clear();
                _moduleValues?.Clear();
                _moduleCachedReads?.Clear();
                _moduleValueEpoch = 0;
                _expressions.Clear();
                _nativeCalls?.Clear();
                _hostCalls?.Clear();
                _clrCalls?.Clear();
                _clrMembers?.Clear();
                _structuralTypes?.Clear();
                _nativeObjectTypes?.Clear();
                _clrTypes?.Clear();
                if (_function.HasDefaultParameters)
                {
                    foreach (var parameter in _function.Declaration.Parameters)
                    {
                        if (parameter.Initializer == null) continue;
                        var before = CopyShapes(_localShapes);
                        AnalyzeExpression(parameter.Initializer);
                        JoinShapes(before);
                        _guardedIntegerRanges?.Clear();
                        _moduleValues?.Clear();
                    }
                }
            }

            // Timed acquisition has two paths like an if, with no predicate to refine.
            private Fallthrough AnalyzeBranches(Expression condition, Statement whenTrue, Statement whenFalse)
            {
                var indexBoundsBeforeIf = IndexBoundCount;
                var integerBeforeIf = SnapshotIntegerRanges();
                var ifBefore = CopyShapes(_localShapes);
                if (condition != null) RefineCondition(condition);
                var thenExit = AnalyzeStatement(whenTrue);
                var thenShapes = _localShapes;
                // Keep the completed path and give the other path its own entry state.
                var integerThen = StartAlternatePath(integerBeforeIf);
                RestoreIndexBounds(indexBoundsBeforeIf);
                _localShapes = ifBefore;
                if (condition != null) RefineCondition(condition, truth: false);
                else if (_function.IsModuleInitializer) InvalidateModuleValues();
                var elseExit = AnalyzeStatement(whenFalse);
                RestoreIndexBounds(indexBoundsBeforeIf);
                if (elseExit == Fallthrough.Never)
                {
                    ReleaseShapes(_localShapes);
                    _localShapes = thenShapes;
                    RestoreIntegerRanges(integerThen);
                }
                else if (thenExit != Fallthrough.Never)
                {
                    JoinShapes(thenShapes);
                    MergeIntegerRanges(integerThen);
                }
                else
                {
                    ReleaseShapes(thenShapes);
                    ReleaseIntegerRanges(integerThen);
                }
                return thenExit > elseExit ? thenExit : elseExit;
            }

            private Fallthrough AnalyzeStatement(Statement statement)
            {
                switch (statement)
                {
                    case null:
                        return Fallthrough.Normal;
                    case BlockStatement block:
                        // Unreachable statements still need types for IL generation.
                        // Only reachable exits contribute to the enclosing block.
                        var exit = Fallthrough.Normal;
                        for (var i = 0; i < block.Statements.Count; i++)
                        {
                            var next = AnalyzeStatement(block.Statements[i]);
                            if (next < exit) exit = next;
                        }
                        return exit;
                    case VariableDeclaration variable:
                        if (variable.Pattern != null)
                        {
                            AnalyzeExpression(variable.Initializer);
                            if (_function.IsModuleInitializer && variable.Pattern is ObjectDestructuringPattern)
                                InvalidateModuleValues();
                            return Fallthrough.Normal;
                        }
                        var initializerType = variable.Initializer == null
                            ? FlowValueType.Null
                            : AnalyzeExpression(variable.Initializer);
                        if (variable.DeclaredType != null)
                            initializerType = TypeReferenceFacts.GetFlowType(_module.Declaration, variable.DeclaredType, _hostExports);
                        var initialShape = ExpressionShape(variable.Initializer, initializerType, variable.DeclaredType);
                        if (_declarations.TryGetValue(variable, out var slot))
                        {
                            if (!_function.IsModuleInitializer && variable.Initializer == null && _unobservedInitialNulls?[slot.Value] == true)
                                return Fallthrough.Normal;
                            MergeLocal(slot, initializerType);
                            RecordIntegerRange(slot, TryGetIntegerRange(variable.Initializer, out var initializerMin, out var initializerMax), initializerMin, initializerMax);
                            if (variable.Initializer != null && !IsCaptured(slot))
                                SetShape(slot.Value, initialShape);
                        }
                        if (_function.IsModuleInitializer) RecordModuleVariable(variable, initializerType, initialShape);
                        return Fallthrough.Normal;
                    case FunctionDeclaration:
                        return Fallthrough.Normal;
                    case ExpressionStatement expression:
                        AnalyzeExpression(expression.Expression);
                        return Fallthrough.Normal;
                    case ReturnStatement @return:
                        _sawReturn = true;
                        _passReturnType = FlowValueTypeFacts.Merge(
                            _passReturnType,
                            @return.Expression == null
                                ? FlowValueType.Null
                                : AnalyzeExpression(@return.Expression));
                        return Fallthrough.Never;
                    case SwitchStatement selection:
                        return AnalyzeSwitch(selection);
                    case IfStatement @if:
                        AnalyzeExpression(@if.Condition);
                        return AnalyzeBranches(@if.Condition, @if.Body, @if.Else);
                    case SyncStatement sync:
                        AnalyzeExpression(sync.Target);
                        AnalyzeExpression(sync.Timeout);
                        // A different thread may have changed module storage while we waited.
                        if (_function.IsModuleInitializer) InvalidateModuleValues();
                        var syncExit = sync.Timeout == null
                            ? AnalyzeStatement(sync.Body)
                            : AnalyzeBranches(null, sync.Body, sync.Failed);
                        if (_function.IsModuleInitializer) InvalidateModuleValues();
                        return syncExit;
                    case WhileStatement @while:
                        var indexBoundsBeforeWhile = IndexBoundCount;
                        InvalidateLoopWrites(@while);
                        var integerBeforeWhile = SnapshotIntegerRanges();
                        var beforeWhile = CopyShapes(_localShapes);
                        if (@while.IsDoWhile)
                        {
                            AnalyzeStatement(@while.Body);
                            // A continue can reach the condition before any later write in the body.
                            RestoreShapes(CopyShapes(beforeWhile));
                            RestoreIntegerRanges(integerBeforeWhile);
                            integerBeforeWhile = SnapshotIntegerRanges();
                            RestoreIndexBounds(indexBoundsBeforeWhile);
                            AnalyzeExpression(@while.Condition);
                        }
                        else
                        {
                            AnalyzeExpression(@while.Condition);
                            RefineCondition(@while.Condition);
                            AnalyzeStatement(@while.Body);
                        }
                        RestoreShapes(beforeWhile);
                        RestoreIntegerRanges(integerBeforeWhile);
                        RestoreIndexBounds(indexBoundsBeforeWhile);
                        return Fallthrough.Normal;
                    case ForStatement @for:
                        AnalyzeFor(@for);
                        return Fallthrough.Normal;
                    case ForInStatement forIn:
                        AnalyzeStatement(forIn.Initializer);
                        AnalyzeExpression(forIn.Iterator?.Right);
                        if (forIn.Iterator?.Left != null && _names.TryGetValue(forIn.Iterator.Left, out var iterator))
                            MergeLocal(iterator.Local, FlowValueType.Dynamic);
                        // The source is evaluated once. Its writes cannot describe
                        // a later iteration after the body has run.
                        InvalidateLoopWrites(forIn);
                        var integerBeforeForIn = SnapshotIntegerRanges();
                        var beforeForIn = CopyShapes(_localShapes);
                        AnalyzeStatement(forIn.Body);
                        RestoreShapes(beforeForIn);
                        RestoreIntegerRanges(integerBeforeForIn);
                        return Fallthrough.Normal;
                    case TryStatement @try:
                        _guardedIntegerRanges?.Clear();
                        // An exception can reach catch or finally before any successful dereference.
                        var tryBefore = CopyShapes(_localShapes);
                        var finallyBefore = @try.CatchBody != null && @try.FinallyBody != null
                            ? CopyShapes(_localShapes) : null;
                        var tryExit = AnalyzeStatement(@try.Body);
                        var catchExit = Fallthrough.AfterImplicitCatch;
                        if (@try.CatchBody != null)
                        {
                            var afterTry = _localShapes;
                            _localShapes = tryBefore;
                            InvalidateWrittenShapes(@try.Body);
                            _guardedIntegerRanges?.Clear();
                            catchExit = AnalyzeStatement(@try.CatchBody);
                            JoinShapes(afterTry);
                        }
                        _guardedIntegerRanges?.Clear();
                        if (@try.CatchBody == null || @try.FinallyBody != null)
                        {
                            RestoreShapes(@try.CatchBody == null ? tryBefore : finallyBefore);
                            InvalidateWrittenShapes(@try);
                        }
                        var finalExit = AnalyzeStatement(@try.FinallyBody);
                        _guardedIntegerRanges?.Clear();
                        var guardedExit = tryExit > catchExit ? tryExit : catchExit;
                        return guardedExit < finalExit ? guardedExit : finalExit;
                    case ThrowStatement @throw:
                        AnalyzeExpression(@throw.Expression);
                        return Fallthrough.Never;
                    case BreakStatement or ContinueStatement:
                        return Fallthrough.Never;
                    case DeleteStatement delete:
                        AnalyzeExpression(delete.Expression);
                        return Fallthrough.Normal;
                }
                return Fallthrough.Normal;
            }

            private FlowValueType AnalyzeExpression(Expression expression)
            {
                if (expression == null)
                {
                    return FlowValueType.Null;
                }

                FlowValueType type;
                NarrowIntegerInfo narrow = null;
                HostNativeObjectDescriptor constantNative = null;
                switch (expression)
                {
                    case IsExpression test:
                        AnalyzeExpression(test.Value);
                        type = FlowValueType.Boolean;
                        break;
                    case CheckExpression check:
                        AnalyzeExpression(check.Value);
                        narrow = NarrowIntegerInfo.For(check.AssertedType.Name);
                        type = TypeReferenceFacts.GetFlowType(
                            _module.Declaration,
                            check.AssertedType,
                            _hostExports);
                        break;
                    case TypedDocumentExpression tdoc:
                        var inferredTDocType = AnalyzeExpression(tdoc.Value);
                        type = GetTypedDocumentFlowType(tdoc, inferredTDocType);
                        break;
                    case LiteralExpression literal:
                        type = LiteralTypeFacts.GetType(literal);
                        break;
                    case NameExpression name:
                        return AnalyzeName(name);
                    case ConditionalExpression conditional:
                        return AnalyzeConditional(conditional);
                    case BinaryExpression binary:
                        if (binary.Operator == Operator.Coalesce)
                            return AnalyzeCoalesce(binary, binary.Left, binary.Right);
                        if (binary.Operator == Operator.LogicalAnd || binary.Operator == Operator.LogicalOr)
                            return AnalyzeLogical(binary);
                        type = AnalyzeBinary(binary.Operator, binary.Left, binary.Right,
                            AnalyzeExpression(binary.Left), AnalyzeExpression(binary.Right));
                        break;
                    case AssignmentExpression assignment:
                        type = AnalyzeExpression(assignment.Right);
                        if (assignment.Left is DestructuringPattern pattern)
                        {
                            for (var i = 0; i < pattern.Count; i++)
                                WriteTarget(pattern.TargetAt(i), FlowValueType.Dynamic, false, 0, 0);
                            if (_function.IsModuleInitializer) InvalidateModuleValues();
                            if (assignment.Parent is ExpressionStatement)
                                return RecordValue(assignment, type, false, 0, 0);
                            break;
                        }
                        // Binding already resolved the destination. A simple store
                        // does not read its previous value or depend on its type.
                        var assignmentRange = TryGetIntegerRange(assignment.Right, out var assignmentMin, out var assignmentMax);
                        TypeReference assignmentContract = null;
                        if (assignment.Left is NameExpression target && _names.TryGetValue(target, out var destination) &&
                            TypeReferenceFacts.GetBindingContract(_module, _function, destination) is { } contract)
                        {
                            var expected = TypeReferenceFacts.GetFlowType(_module.Declaration, contract, _hostExports);
                            // A Number check preserves the representation of a proven integer.
                            if (!(expected == FlowValueType.Numeric && FlowValueTypeFacts.IsNumeric(type)) &&
                                !(expected == FlowValueType.Number && type == FlowValueType.Int32 &&
                                  destination.IsLocal && _locals[destination.Local.Value] == FlowValueType.Int32))
                                type = expected;
                            if (contract.Name == "float32") assignmentRange = false;
                            assignmentContract = contract;
                        }
                        var assignedShape = ExpressionShape(assignment.Right, type, assignmentContract);
                        WriteTarget(assignment.Left, type, assignmentRange, assignmentMin, assignmentMax, assignedShape);
                        RecordShape(assignment, assignedShape);
                        return RecordValue(assignment, type, assignmentRange, assignmentMin, assignmentMax, assignedShape.NonNull);
                    case CompoundExpression compound:
                        if (compound.Operator == Operator.CompoundCoalesce)
                            return AnalyzeCoalesce(compound, compound.Left, compound.Right);
                        var left = AnalyzeExpression(compound.Left);
                        var right = AnalyzeExpression(compound.Right);
                        var inductionCompound = TryGetPositiveStep(compound, out _)
                            ? GetInductionType(compound.Left) : FlowValueType.None;
                        type = inductionCompound != FlowValueType.None
                            ? inductionCompound
                            : AnalyzeBinary(compound.Operator.SimplerOperator, compound.Left, compound.Right, left, right);
                        var compoundRange = TryGetBinaryIntegerRange(compound.Operator.SimplerOperator,
                            compound.Left, compound.Right, out var compoundMin, out var compoundMax);
                        if (compoundRange && type == FlowValueType.Number && FitsInt32(compoundMin, compoundMax))
                            type = FlowValueType.Int32;
                        if (TryGetDeclaredNumericType(compound.Left, out var declaredCompound) &&
                            CanStoreCompoundResult(declaredCompound, type))
                        {
                            type = declaredCompound;
                        }
                        WriteTarget(compound.Left, type, compoundRange, compoundMin, compoundMax);
                        return RecordValue(compound, type, compoundRange, compoundMin, compoundMax);
                    case UnaryExpression unary:
                        var operand = AnalyzeExpression(unary.Expression);
                        if (IsMutation(unary.Operator)) return AnalyzeMutation(unary, operand);
                        type = AnalyzeUnary(unary, operand);
                        break;
                    case GroupExpression group:
                        type = FlowValueType.Null;
                        for (var i = 0; i < group.Expressions.Count; i++) type = AnalyzeExpression(group.Expressions[i]);
                        break;
                    case FunctionCallExpression call:
                        _hostCalls?.Remove(call);
                        AnalyzeExpression(call.Target);
                        for (var i = 0; i < call.Arguments.Count; i++)
                            AnalyzeExpression(call.Arguments[i]);

                        if (_binding.Closures?.Calls.ContainsKey(call) == true)
                            type = FlowValueType.Number;
                        else if (TryBindClrCall(call, out var clrCall))
                        {
                            type = ClrTypeCatalog.GetFlowType(
                                clrCall is MethodInfo clrMethod
                                    ? clrMethod.ReturnType
                                    : clrCall.DeclaringType);
                        }
                        else if (TryGetNativeValueCallType(call, out var stringCallType))
                        {
                            type = stringCallType;
                        }
                        else if (TryGetValueFactory(call, out var valueFactory) &&
                            ScriptType.IsPrimitiveConversion(valueFactory.Method.DeclaringType))
                        {
                            type = GetFactoryResult(call, valueFactory);
                        }
                        else if (TryGetDirectReturn(call, out var directReturn, out narrow))
                        {
                            type = directReturn;
                        }
                        else if (call.Target is NameExpression universalTarget &&
                            _names.TryGetValue(universalTarget, out var universalBinding) &&
                            universalBinding.DirectFunction.IsValid &&
                            _universalReturnTypes != null &&
                            _universalReturnTypes.TryGetValue(
                                universalBinding.DirectFunction,
                                out var universalReturn) &&
                            universalReturn != FlowValueType.None &&
                            universalReturn != FlowValueType.Dynamic)
                        {
                            type = universalReturn;
                        }
                        else if (_callableReturnPrediction?.Invoke(call.Target) is CallableReturnPrediction predictedReturn)
                        {
                            // A prediction is analyzed in a separate graph. It must
                            // never become a proof or select a direct-call ABI.
                            type = predictedReturn.Type;
                        }
                        else if (_function.ImportedNativeCalls.TryGetValue(
                                call,
                                out var importedNative) &&
                            FlowValueTypeFacts.CanPassArguments(call, importedNative, null, this))
                        {
                            type = TypeReferenceFacts.GetFlowType(
                                importedNative.Declaration.Parent
                                    as ModuleDeclaration,
                                importedNative.Declaration.ReturnType);
                            if (type == FlowValueType.None)
                            {
                                type = FlowValueType.Dynamic;
                            }
                        }
                        else if (TryGetNativeMethodCall(call, out _, out var nativeMethod))
                        {
                            type = GetNativeFlowType(nativeMethod.ReturnKind);
                            if (type == FlowValueType.Int32) narrow = NarrowIntegerInfo.For(nativeMethod.Method.ReturnType);
                            if (!call.HasSpread && call.Target is GetPropertyExpression method)
                                MarkNonNull(method.Object, call);
                        }
                        else if (TryGetHostExport(call, out var hostExport))
                        {
                            type = GetFactoryResult(call, hostExport);
                            if (type == FlowValueType.Int32) narrow = NarrowIntegerInfo.For(hostExport.Method.ReturnType);
                        }
                        else if (TryGetCallableType(
                                     call.Target,
                                     out var callable,
                                     out var callableModule) &&
                            callable.ReturnType != null)
                        {
                            type = TypeReferenceFacts.GetFlowType(
                                callableModule,
                                callable.ReturnType,
                                _hostExports);
                            if (type == FlowValueType.None)
                            {
                                type = FlowValueType.Dynamic;
                            }
                        }
                        else
                        {
                            type = FlowValueType.Dynamic;
                        }
                        break;
                    case GetPropertyExpression property:
                        var propertyObjectType = AnalyzeExpression(property.Object);
                        CheckNativeMember(property.Object, property.Property);
                        BindLoadedConstant(property);
                        type = _function.TryGetConstantProperty(
                                property,
                                out var propertyConstant)
                            ? FromInlineConstant(propertyConstant)
                            : TryBindClrMember(property, write: false, out var clrMember)
                                ? ClrTypeCatalog.GetFlowType(
                                    clrMember is PropertyInfo clrProperty
                                        ? clrProperty.PropertyType
                                        : ((FieldInfo)clrMember).FieldType)
                            : TryGetNativeValuePropertyType(propertyObjectType, property.Property, out var stringPropertyType)
                                ? stringPropertyType
                            : FlowValueTypeFacts.IsPackedArray(propertyObjectType) &&
                            IsStaticProperty(property.Property, "length")
                                ? FlowValueType.Int32
                                : TryGetNativeMemberType(property, out var nativeMemberType, out narrow)
                                    ? nativeMemberType
                                : TryGetStructuralFieldType(
                                    property.Object,
                                    (property.Property as NameExpression)?.Identifier.Value,
                                    out var structuralFieldType)
                                    ? structuralFieldType
                                : TryGetLocalFieldType(property, out var fieldType)
                                    ? fieldType
                                : TryGetHostExportConstant(property, out var constantType, out constantNative, out narrow)
                                    ? constantType
                                    : FlowValueType.Dynamic;
                        break;
                    case SetPropertyExpression property:
                        AnalyzeExpression(property.Object);
                        CheckNativeMember(property.Object, property.Property);
                        type = AnalyzeExpression(property.Value);
                        if (_nativeObjectTypes?.ContainsKey(property.Object) == true)
                            MarkNonNull(property.Object, property);
                        break;
                    case GetElementExpression element:
                        var elementObjectType = AnalyzeExpression(element.Object);
                        var indexType = AnalyzeExpression(element.Index);
                        if (FlowValueTypeFacts.IsNumeric(indexType) && IsValueRead(element) &&
                            (FlowValueTypeFacts.IsPackedArray(elementObjectType) || _nativeObjectTypes?.ContainsKey(element.Object) == true))
                            MarkNonNull(element.Object, element);
                        type = FlowValueTypeFacts.IsPackedArray(elementObjectType)
                            ? FlowValueTypeFacts.GetPackedElementType(elementObjectType)
                            : element.Index is LiteralExpression { Token: StringToken key } &&
                              TryGetStructuralFieldType(element.Object, key.Value, out var indexedType)
                                ? indexedType : FlowValueType.Dynamic;
                        if (elementObjectType == FlowValueType.Object && (_numericArrays != null || _indexBounds?.Count > 0) &&
                            TryGetArraySlot(element.Object, out var arraySlot))
                        {
                            if (_numericArrays != null && _numericArrays.TryGetValue(arraySlot, out var itemType))
                                type = itemType;
                            if (IsBoundedIndex(element.Index, arraySlot))
                                (_boundedArrayReads ??= new()).Add(element);
                        }
                        if (FlowValueTypeFacts.IsPackedArray(elementObjectType) &&
                            FlowValueTypeFacts.IsNumberCompatible(indexType) &&
                            TryGetIntegerRange(element.Index, out _, out _))
                            RefineIntegerRange(element.Index, 0, MaxNativeLength - 1);
                        break;
                    case SetElementExpression element:
                        var setObjectType = AnalyzeExpression(element.Object);
                        var setIndexType = AnalyzeExpression(element.Index);
                        type = AnalyzeExpression(element.Value);
                        if (FlowValueTypeFacts.IsNumeric(setIndexType) &&
                            (FlowValueTypeFacts.IsPackedArray(setObjectType) || _nativeObjectTypes?.ContainsKey(element.Object) == true))
                            MarkNonNull(element.Object, element);
                        if (UnwrapGroups(element.Index) is NameExpression setIndex &&
                            _names.TryGetValue(setIndex, out var indexBinding) && indexBinding.IsLocal &&
                            !WritesLocal(element.Value, indexBinding.Local))
                        {
                            if (FlowValueTypeFacts.IsPackedArray(setObjectType) &&
                                FlowValueTypeFacts.IsNumberCompatible(setIndexType) &&
                                TryGetIntegerRange(element.Index, out _, out _))
                                RefineIntegerRange(element.Index, 0, MaxNativeLength - 1);
                            else if (setIndexType == FlowValueType.Int32 &&
                                _nativeObjectTypes?.TryGetValue(element.Object, out var indexOwner) == true &&
                                indexOwner.ClrType == typeof(ScriptArray))
                                // Array accepts negative indices (including no-op writes).
                                RefineIntegerRange(element.Index, int.MinValue, MaxNativeLength - 1);
                        }
                        break;
                    case ArrayLiteralExpression array:
                        for (var i = 0; i < array.Elements.Count; i++)
                        {
                            AnalyzeExpression(array.Elements[i]);
                        }
                        // A discarded destructuring assignment only consumes the elements.
                        // No caller can use native member metadata for the array itself.
                        if (array.Parent is AssignmentExpression { Left: ArrayDestructuringPattern, Parent: ExpressionStatement })
                            return RecordValue(array, FlowValueType.Object, false, 0, 0, nonNull: true);
                        type = FlowValueType.Object;
                        break;
                    case MapExpression map:
                        for (var i = 0; i < map.Entries.Count; i++)
                        {
                            AnalyzeExpression(map.Entries[i]);
                        }
                        type = FlowValueType.Object;
                        break;
                    case MapKeyValueExpression entry:
                        type = AnalyzeExpression(entry.Value);
                        break;
                    case TemplateStringExpression template:
                        for (var i = 0; i < template.Parts.Count; i++)
                        {
                            if (template.Parts[i].IsLiteral) continue;
                            AnalyzeExpression(template.Parts[i].Expression);
                            InvalidateModuleCoercion(template.Parts[i].Expression);
                        }
                        type = FlowValueType.String;
                        break;
                    case IncludedExpression included:
                        AnalyzeExpression(included.Left);
                        AnalyzeExpression(included.Right);
                        type = FlowValueType.Boolean;
                        break;
                    case InExpression @in:
                        AnalyzeExpression(@in.Left);
                        AnalyzeExpression(@in.Right);
                        type = FlowValueType.Boolean;
                        break;
                    case NewExpression @new:
                        AnalyzeExpression(@new.Expression);
                        type = TryGetValueFactory(@new.Expression, out var newFactory)
                            ? GetFactoryResult(@new.Expression, newFactory)
                            : @new.Expression.Target is NameExpression { Identifier.Value: "Number" } numberName &&
                              _names.TryGetValue(numberName, out var numberBinding) && numberBinding.IsUnshadowedGlobal
                            ? FlowValueType.Numeric
                            : GetPackedArrayConstructionType(@new, out var packedType)
                            ? packedType
                            : FlowValueType.Object;
                        break;
                    case LambdaExpression:
                        type = FlowValueType.Object;
                        break;
                    case SpreadExpression spread:
                        type = AnalyzeExpression(spread.Expression);
                        break;
                    default:
                        type = FlowValueType.Dynamic;
                        break;
                }

                return RecordExpression(expression, type, narrow, constantNative);
            }

            private FlowValueType AnalyzeConditional(ConditionalExpression conditional)
            {
                AnalyzeExpression(conditional.Condition);
                var bounds = IndexBoundCount;
                var before = SnapshotIntegerRanges();
                var shapes = CopyShapes(_localShapes);
                RefineCondition(conditional.Condition);
                var whenTrue = AnalyzeExpression(conditional.WhenTrue);
                var trueShapes = _localShapes;
                var trueRanges = StartAlternatePath(before);
                RestoreIndexBounds(bounds);
                _localShapes = shapes;
                RefineCondition(conditional.Condition, truth: false);
                var whenFalse = AnalyzeExpression(conditional.WhenFalse);
                RestoreIndexBounds(bounds);
                JoinShapes(trueShapes);
                MergeIntegerRanges(trueRanges);
                RecordAlternativeShape(conditional, conditional.WhenTrue, whenTrue, conditional.WhenFalse, whenFalse);
                return RecordValue(conditional, FlowValueTypeFacts.Merge(whenTrue, whenFalse), false, 0, 0,
                    _expressions.IsNonNull(conditional.WhenTrue) && _expressions.IsNonNull(conditional.WhenFalse));
            }

            private void RecordAlternativeShape(Expression result, Expression first, FlowValueType firstType,
                Expression second, FlowValueType secondType, TypeReference secondContract = null)
            {
                if (((firstType | secondType) & FlowValueTypeFacts.References) == 0) return;
                var shape = ExpressionShape(UnwrapGroups(first), firstType, null);
                var other = ExpressionShape(UnwrapGroups(second), secondType, secondContract);
                if (firstType == FlowValueType.Null) shape = other;
                else if (secondType != FlowValueType.Null) IntersectShape(ref shape, other);
                RecordShape(result, shape);
            }

            private FlowValueType AnalyzeCoalesce(Expression operation, Expression left, Expression right)
            {
                var existing = AnalyzeExpression(left);
                var bounds = IndexBoundCount;
                var before = SnapshotIntegerRanges();
                var shapes = CopyShapes(_localShapes);
                var fallback = AnalyzeExpression(right);
                TypeReference contract = null;
                if (operation is CompoundExpression)
                {
                    if (left is NameExpression name && _names.TryGetValue(name, out var binding))
                        contract = TypeReferenceFacts.GetBindingContract(_module, _function, binding);
                    if (contract != null)
                        fallback = TypeReferenceFacts.GetFlowType(_module.Declaration, contract, _hostExports);
                    WriteTarget(left, fallback, false, 0, 0, ExpressionShape(right, fallback, contract));
                }
                RestoreIndexBounds(bounds);
                JoinShapes(shapes);
                MergeIntegerRanges(before);
                // Reference contracts can carry null even without an explicit Null flag.
                var type = (existing & (FlowValueType.Null | FlowValueTypeFacts.References)) == 0
                    ? existing : FlowValueTypeFacts.Merge(existing & ~FlowValueType.Null, fallback);
                RecordAlternativeShape(operation, left, existing, right, fallback, contract);
                return RecordValue(operation, type, false, 0, 0, _expressions.IsNonNull(right));
            }

            private FlowValueType AnalyzeLogical(BinaryExpression root)
            {
                // In a && b && c, reaching c already proves a and b. Share the
                // skipped path until a conditional write needs its own join.
                var node = root;
                while (node.Left is BinaryExpression prefix && prefix.Operator == root.Operator &&
                    ReferenceEquals(prefix.Parent, node) && !_binding.LocalDefinitions.HasWrites(prefix.Right))
                    node = prefix;

                var test = node.Left;
                var type = AnalyzeExpression(test);
                var bounds = IndexBoundCount;
                var skipped = SnapshotIntegerRanges();
                var writes = _binding.LocalDefinitions.HasWrites(root.Right);
                var shapes = CopyShapes(_localShapes);
                while (true)
                {
                    RefineCondition(test, root.Operator == Operator.LogicalAnd);
                    var right = AnalyzeExpression(node.Right);
                    type = RecordExpression(node, FlowValueTypeFacts.BinaryResult(node.Operator, type, right));
                    if (ReferenceEquals(node, root)) break;
                    test = node.Right;
                    node = (BinaryExpression)node.Parent;
                }
                RestoreIndexBounds(bounds);
                JoinShapes(shapes);
                if (writes) MergeIntegerRanges(skipped);
                else RestoreIntegerRanges(skipped);
                return type;
            }

            private FlowValueType RecordExpression(Expression expression, FlowValueType type,
                NarrowIntegerInfo narrow = null, HostNativeObjectDescriptor constantNative = null)
            {
                var nonNull = expression is LiteralExpression { Token: StringToken or RegexToken } ||
                    type == FlowValueType.String && (expression is BinaryExpression add && add.Operator == Operator.Add ||
                        expression is UnaryExpression unary && unary.Operator == Operator.TypeOf);
                if (expression is LiteralExpression { Token: RegexToken })
                {
                    if (_hostExports != null && _hostExports.TryGetNativeObject(typeof(ScriptRegex), out var regex))
                        RecordShape(expression, new LocalShape { Native = regex });
                }
                else if (expression is not (LiteralExpression or BinaryExpression or UnaryExpression))
                {
                    var native = constantNative ?? InferNativeObjectType(expression);
                    nonNull |= expression switch
                    {
                        NewExpression creation => native?.Constructor != null ||
                            BuiltinBindings.Find(native)?.Resolve(creation.Expression, _expressions, out _) != null ||
                            FlowValueTypeFacts.IsPackedArray(type) && !creation.Expression.HasSpread && creation.Expression.Arguments.Count <= 1,
                        ArrayLiteralExpression or MapExpression or LambdaExpression or TemplateStringExpression => true,
                        FunctionCallExpression call =>
                            _nativeCalls?.GetValueOrDefault(call)?.ReturnsNonNull == true ||
                            _hostCalls?.GetValueOrDefault(call)?.ReturnsNonNull == true,
                        GroupExpression { Expressions.Count: > 0 } group => _expressions.IsNonNull(group.Expressions[^1]),
                        CheckExpression check when check is not NumericCastExpression => _expressions.IsNonNull(check.Value),
                        _ => false
                    };
                    RecordShape(expression, new LocalShape
                    {
                        Structural = InferStructuralType(expression),
                        Native = native,
                        Clr = InferClrType(expression)
                    });
                }
                if (narrow != null) return RecordValue(expression, type, true, narrow.Min, narrow.Max, nonNull);
                long min = 0, max = 0;
                var known = FlowValueTypeFacts.IsNumberCompatible(type) && ComputeIntegerRange(expression, type, out min, out max);
                return RecordValue(expression, type, known, min, max, nonNull);
            }

            private void RecordShape(Expression expression, LocalShape shape)
            {
                if (shape.Structural != null)
                    (_structuralTypes ??= new(ReferenceEqualityComparer.Instance))[expression] = shape.Structural;
                if (shape.Native != null)
                    (_nativeObjectTypes ??= new(ReferenceEqualityComparer.Instance))[expression] = shape.Native;
                if (shape.Clr != null)
                    (_clrTypes ??= new(ReferenceEqualityComparer.Instance))[expression] = shape.Clr;
            }

            private FlowValueType RecordValue(Expression expression, FlowValueType type, bool known, long min, long max, bool nonNull = false)
            {
                known &= FlowValueTypeFacts.IsNumberCompatible(type);
                if (known && expression is BinaryExpression && type == FlowValueType.Number && FitsInt32(min, max))
                    type = FlowValueType.Int32;
                _expressions.Record(expression, type, known, min, max, nonNull);
                InvalidateModuleValuesAfter(expression);
                return type;
            }

            private Type InferClrType(Expression expression)
            {
                switch (expression)
                {
                    case CheckExpression check
                        when TypeReferenceFacts.TryGetClrType(
                            _hostExports,
                            check.AssertedType,
                            out var assertedClrType):
                        return assertedClrType;
                    case NewExpression construction
                        when TryBindClrConstructor(construction, out var constructedType):
                        return constructedType;
                    case FunctionCallExpression call
                        when _clrCalls != null &&
                            _clrCalls.TryGetValue(call, out var method) &&
                            method is MethodInfo info &&
                            _clrCatalog.TryGetType(info.ReturnType, out var returned):
                        return returned;
                    case GetPropertyExpression property
                        when _clrMembers != null &&
                            _clrMembers.TryGetValue(property, out var member):
                        var memberType = member is PropertyInfo propertyInfo
                            ? propertyInfo.PropertyType
                            : ((FieldInfo)member).FieldType;
                        return _clrCatalog.TryGetType(memberType, out var memberReturned)
                            ? memberReturned
                            : null;
                    case GroupExpression group when group.Expressions.Count != 0:
                        return _clrTypes?.GetValueOrDefault(group.Expressions[group.Expressions.Count - 1]);
                    default:
                        return null;
                }
            }

            private bool TryBindClrConstructor(
                NewExpression construction,
                out Type constructedType)
            {
                constructedType = null;
                if (construction?.Expression is not FunctionCallExpression call ||
                    call.Target is not NameExpression name ||
                    !_names.TryGetValue(name, out var binding) ||
                    !binding.IsUnshadowedGlobal ||
                    !_clrCatalog.TryGetType(
                        name.Identifier?.Value,
                        TypeAccess.Constructor,
                        out constructedType))
                {
                    return false;
                }

                var constructor = _clrCatalog.Bind(
                    constructedType,
                    null,
                    isStatic: true,
                    call,
                    HostArgumentType,
                    _clrArgumentType ??= GetAnalyzedClrType);
                if (constructor is not ConstructorInfo)
                {
                    constructedType = null;
                    return false;
                }

                (_clrCalls ??= new Dictionary<FunctionCallExpression, MethodBase>(
                    ReferenceEqualityComparer.Instance))[call] = constructor;
                return true;
            }

            private bool TryBindClrCall(FunctionCallExpression call, out MethodBase method)
            {
                method = null;
                if (call?.Target is not GetPropertyExpression
                    {
                        Object: { } receiver,
                        Property: NameExpression member
                    } ||
                    _clrTypes?.TryGetValue(receiver, out var owner) != true)
                {
                    return false;
                }

                var isStatic = IsStaticClrReceiver(receiver, owner);
                method = _clrCatalog.Bind(
                    owner,
                    member.Identifier?.Value,
                    isStatic,
                    call,
                    HostArgumentType,
                    _clrArgumentType ??= GetAnalyzedClrType);
                if (method == null)
                {
                    return false;
                }

                (_clrCalls ??= new Dictionary<FunctionCallExpression, MethodBase>(
                    ReferenceEqualityComparer.Instance))[call] = method;
                return true;
            }

            private bool TryBindClrMember(
                GetPropertyExpression property,
                bool write,
                out MemberInfo member)
            {
                member = null;
                if (property?.Object == null ||
                    property.Property is not NameExpression name ||
                    _clrTypes?.TryGetValue(property.Object, out var owner) != true)
                {
                    return false;
                }

                member = _clrCatalog.BindMember(
                    owner,
                    name.Identifier?.Value,
                    IsStaticClrReceiver(property.Object, owner),
                    write);
                if (member == null)
                {
                    return false;
                }

                (_clrMembers ??= new Dictionary<Expression, MemberInfo>(
                    ReferenceEqualityComparer.Instance))[property] = member;
                return true;
            }

            private bool IsStaticClrReceiver(Expression expression, Type owner)
            {
                return expression is NameExpression name &&
                    _names.TryGetValue(name, out var binding) &&
                    binding.IsUnshadowedGlobal &&
                    _clrCatalog.TryGetType(
                        name.Identifier?.Value,
                        TypeAccess.Static,
                        out var registered) &&
                    registered == owner;
            }

            public FlowValueType GetExpressionType(Expression expression)
            {
                return expression != null &&
                    _expressions.TryGetType(expression, out var type)
                        ? type
                        : FlowValueType.Dynamic;
            }

            private Type GetAnalyzedClrType(Expression expression)
            {
                return expression == null ? null : _clrTypes?.GetValueOrDefault(expression);
            }

            private HostNativeObjectDescriptor InferNativeObjectType(Expression expression)
            {
                if (expression is FunctionCallExpression predictedCall &&
                    _callableReturnPrediction?.Invoke(predictedCall.Target)?.NativeObject is { } predictedNative)
                    return predictedNative;
                if (_hostExports == null)
                {
                    return null;
                }

                switch (expression)
                {
                    case LambdaExpression:
                        return HostNativeObjectDescriptor.Closure;
                    case ArrayLiteralExpression:
                        return _hostExports.TryGetNativeObject(typeof(ScriptArray), out var arrayType) ? arrayType : null;
                    case TypedDocumentExpression { TypeName: "Array" }:
                        return _hostExports.TryGetNativeObject(typeof(ScriptArray), out var documentArray) ? documentArray : null;
                    case NewExpression @new:
                        return TryGetNativeConstruction(@new, out var constructed)
                            ? constructed
                            : null;
                    case TypedDocumentExpression tdoc:
                        if (tdoc.Contract == null) return _nativeObjectTypes?.GetValueOrDefault(tdoc.Value);
                        return TypeReferenceFacts.TryGetNativeObject(_hostExports, tdoc.Contract, out var documentType)
                            ? documentType : null;
                    case CheckExpression check
                        when TypeReferenceFacts.TryGetNativeObject(
                            _hostExports,
                            check.AssertedType,
                            out var asserted):
                        return asserted;
                    case FunctionCallExpression call
                        when TryGetNativeMethodCall(call, out _, out var method) &&
                            method.ReturnKind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject &&
                            _hostExports.TryGetNativeObject(
                                method.Method.ReturnType,
                                out var returned):
                        return returned;
                    case FunctionCallExpression call
                        when TryGetHostExport(call, out var export) &&
                            export.ReturnKind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject &&
                            _hostExports.TryGetNativeObject(
                                export.Method.ReturnType,
                                out var returned):
                        return returned;
                    case FunctionCallExpression call
                        when TryGetHostExportContract(
                            call,
                            out var contractReturned):
                        return contractReturned;
                    case FunctionCallExpression call
                        when TryGetScriptNativeReturn(call, out var scriptReturned):
                        return scriptReturned;
                    case FunctionCallExpression call
                        when TryGetCallableType(
                                call.Target,
                                out var callable,
                                out _) &&
                            TypeReferenceFacts.TryGetNativeObject(
                                _hostExports,
                                callable.ReturnType,
                                out var callableReturned):
                        return callableReturned;
                    case GetPropertyExpression property when TryGetStaticPropertyName(property.Property, out var key) &&
                        InferFieldNativeType(property.Object, key) is { } fieldNative:
                        return fieldNative;
                    case GetElementExpression { Index: LiteralExpression { Token: StringToken key } } element:
                        return InferFieldNativeType(element.Object, key.Value);
                    case GetPropertyExpression property
                        when _nativeObjectTypes?.TryGetValue(property.Object, out var receiver) == true &&
                            TryGetStaticPropertyName(
                                property.Property,
                                out var memberName):
                        if (receiver.TryGetField(memberName, out var field) &&
                            field.Kind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject &&
                            _hostExports.TryGetNativeObject(
                                field.Field.FieldType,
                                out var fieldType))
                        {
                            return fieldType;
                        }
                        if (receiver.TryGetGetter(memberName, out var getter) &&
                            getter.ReturnKind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject &&
                            _hostExports.TryGetNativeObject(
                                getter.Method.ReturnType,
                                out var getterType))
                        {
                            return getterType;
                        }
                        return null;
                    case GroupExpression group when group.Expressions.Count != 0:
                        return _nativeObjectTypes?.GetValueOrDefault(group.Expressions[group.Expressions.Count - 1]);
                    default:
                        return null;
                }
            }

            private bool TryGetScriptNativeReturn(
                FunctionCallExpression call,
                out HostNativeObjectDescriptor descriptor)
            {
                descriptor = null;
                if (TypeReferenceFacts.TryGetNativeObject(
                    _hostExports, GetDirectCallDeclaration(call)?.ReturnType, out descriptor))
                {
                    return true;
                }

                if (_function.ImportedNativeCalls.TryGetValue(call, out var imported) &&
                    TypeReferenceFacts.TryGetNativeObject(
                        _hostExports,
                        imported.Declaration?.ReturnType,
                        out descriptor))
                {
                    return true;
                }

                return false;
            }

            /// <summary>
            /// Identifies the native result of a constructor call, including constructors
            /// whose argument conversions are handled by a compatibility adapter.
            /// </summary>
            private bool TryGetNativeConstruction(
                NewExpression expression,
                out HostNativeObjectDescriptor descriptor)
            {
                descriptor = null;
                var call = expression.Expression;
                if (_hostExports == null ||
                    call == null ||
                    call.Target is not NameExpression target ||
                    !_names.TryGetValue(target, out var binding) ||
                    !binding.IsUnshadowedGlobal ||
                    !_hostExports.TryGetNativeObject(
                        target.Identifier?.Value,
                        out var candidate) ||
                    // A declared variable can impose a check on the global read
                    // before any constructor arguments are evaluated.
                    binding.IsDeclaredOnly && TypeReferenceFacts.GetBindingContract(_module, _function, binding) != null ||
                    candidate.Constructor != null && !HostExportArgumentFacts.CanBindArguments(
                        call,
                        candidate.ConstructorParameterKinds,
                        candidate.RequiredConstructorParameterCount,
                        candidate.ConstructorParameters, 0, this))
                {
                    return false;
                }

                descriptor = candidate;
                return true;
            }

            /// <summary>
            /// True when <c>receiver.member(...)</c> resolves to an exported instance
            /// method of a proven native object.
            /// </summary>
            private bool TryGetNativeMethodCall(
                FunctionCallExpression call,
                out HostNativeObjectDescriptor owner,
                out HostNativeMethodDescriptor method)
            {
                owner = null;
                method = null;
                if (call?.Target is not GetPropertyExpression property ||
                    !TryGetStaticPropertyName(property.Property, out var name) ||
                    _nativeObjectTypes?.TryGetValue(property.Object, out var receiver) != true ||
                    !receiver.TryGetMethod(name, out var candidate))
                {
                    return false;
                }

                owner = receiver;
                if (_nativeCalls == null || !_nativeCalls.TryGetValue(call, out method))
                {
                    method = HostExportArgumentFacts.SelectNativeOverload(
                        candidate, call.Arguments, this);
                    (_nativeCalls ??= new())[call] = method;
                }
                if (method != null) return true;
                owner = null;
                return false;
            }

            /// <summary>
            /// Native member access is only bound when the receiver is a proven native
            /// object and the member name matches an exported field or method.
            /// </summary>
            private bool TryGetNativeMemberType(
                GetPropertyExpression property,
                out FlowValueType type, out NarrowIntegerInfo narrow)
            {
                narrow = null;
                type = FlowValueType.Dynamic;
                if (_nativeObjectTypes?.TryGetValue(property.Object, out var receiver) != true ||
                    !TryGetStaticPropertyName(property.Property, out var name))
                {
                    return false;
                }

                if (receiver.TryGetField(name, out var field))
                {
                    type = GetNativeFlowType(field.Kind);
                    if (type == FlowValueType.Int32) narrow = NarrowIntegerInfo.For(field.Field.FieldType);
                    if (IsValueRead(property)) MarkNonNull(property.Object);
                    return type != FlowValueType.None;
                }
                if (receiver.TryGetGetter(name, out var getter))
                {
                    type = GetNativeFlowType(getter.ReturnKind);
                    if (type == FlowValueType.Int32) narrow = NarrowIntegerInfo.For(getter.Method.ReturnType);
                    if (IsValueRead(property)) MarkNonNull(property.Object);
                    return type != FlowValueType.None;
                }
                if (receiver.TryGetMethod(name, out _))
                {
                    // A bare member reference still materializes a bound function.
                    type = FlowValueType.Object;
                    return true;
                }
                return false;
            }

            private void CheckNativeMember(Expression receiver, Expression property)
            {
                // A derived contract can still add members. Computed keys always use runtime resolution.
                if (property is NameExpression name &&
                    _nativeObjectTypes?.TryGetValue(receiver, out var type) == true &&
                    type.Plain is { Extensible: false } members && type.ClrType.IsSealed &&
                    !members.Contains(name.Identifier.Value))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, name,
                        $"NativeType '{type.TypeName}' has no member '{name.Identifier.Value}'.");
            }

            private static FlowValueType GetNativeFlowType(AuroraExportValueKind kind)
            {
                return kind switch
                {
                    AuroraExportValueKind.Void => FlowValueType.Null,
                    AuroraExportValueKind.Float32 or AuroraExportValueKind.Number => FlowValueType.Number,
                    AuroraExportValueKind.UInt32 => FlowValueType.UInt32,
                    AuroraExportValueKind.Int8 or AuroraExportValueKind.UInt8 or
                    AuroraExportValueKind.Int16 or AuroraExportValueKind.UInt16 or AuroraExportValueKind.Int32 => FlowValueType.Int32,
                    AuroraExportValueKind.Int64 => FlowValueType.Int64,
                    AuroraExportValueKind.UInt64 => FlowValueType.UInt64,
                    AuroraExportValueKind.Boolean => FlowValueType.Boolean,
                    AuroraExportValueKind.String => FlowValueType.String,
                    AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject => FlowValueType.Object,
                    _ => FlowValueType.Dynamic
                };
            }

            private HostNativeObjectDescriptor InferFieldNativeType(Expression owner, string name)
            {
                var field = TypeReferenceFacts.GetFieldContract(_module, _function, _names, _structuralTypes, owner, name);
                if (TypeReferenceFacts.TryGetNativeObject(_hostExports, field, out var native)) return native;
                return field == null && TryGetFieldValue(owner, name, out var value)
                    ? _nativeObjectTypes?.GetValueOrDefault(value) : null;
            }

            private bool TryGetFieldValue(Expression owner, string name, out Expression value)
            {
                value = null;
                return owner is NameExpression local && _names.TryGetValue(local, out var binding) && binding.IsLocal &&
                    _binding.LocalDefinitions.TryGetFieldInitializer(binding.Local, name, out value);
            }

            private TypeDeclaration InferStructuralType(Expression expression)
            {
                if (expression is TypedDocumentExpression document)
                    return document.Contract?.Declaration as TypeDeclaration ??
                        _structuralTypes?.GetValueOrDefault(document.Value);
                if (expression is CheckExpression check &&
                    TypeReferenceFacts.TryGetCustomType(
                        _module.Declaration,
                        check.AssertedType,
                        out var asserted))
                {
                    return asserted;
                }

                if (expression is FunctionCallExpression predictedCall &&
                    _callableReturnPrediction?.Invoke(predictedCall.Target)?.StructuralType is { } predictedStructural)
                    return predictedStructural;

                if (expression is FunctionCallExpression call &&
                    TypeReferenceFacts.TryGetCustomType(
                        _module.Declaration, GetDirectCallDeclaration(call)?.ReturnType,
                        out var returned))
                {
                    return returned;
                }

                if (expression is FunctionCallExpression callableCall &&
                    TryGetCallableType(
                        callableCall.Target,
                        out var callable,
                        out var callableModule) &&
                    TypeReferenceFacts.TryGetCustomType(
                        callableModule,
                        callable.ReturnType,
                        out var callableReturned))
                {
                    return callableReturned;
                }

                if (expression is GetPropertyExpression property && TryGetStaticPropertyName(property.Property, out var member))
                    return InferStructuralFieldType(property.Object, member);
                if (expression is GetElementExpression { Index: LiteralExpression { Token: StringToken text } } element)
                    return InferStructuralFieldType(element.Object, text.Value);

                if (expression is MapExpression { ConstructedType: { } type } &&
                    TypeReferenceFacts.TryGetCustomType(_module.Declaration, type, out var constructed))
                    return constructed;

                return null;
            }

            private TypeDeclaration InferStructuralFieldType(Expression owner, string name)
            {
                var field = TypeReferenceFacts.GetFieldContract(_module, _function, _names, _structuralTypes, owner, name);
                if (TypeReferenceFacts.TryGetCustomType(_module.Declaration, field, out var nested)) return nested;
                return field == null && TryGetFieldValue(owner, name, out var value)
                    ? _structuralTypes?.GetValueOrDefault(value) : null;
            }

            private static ModuleDeclaration GetTypeModule(TypeDeclaration declaration)
            {
                return declaration.Parent as ModuleDeclaration;
            }

            private bool TryGetCallableType(
                Expression expression,
                out FunctionTypeDeclaration declaration,
                out ModuleDeclaration declarationModule) =>
                TypeReferenceFacts.TryGetCallableType(
                    _module, _function, _names, _structuralTypes, expression,
                    out declaration, out declarationModule);

            private void RefineTypeTest(Expression operand, Expression literal, bool equals)
            {
                if (_function.IsModuleInitializer ||
                    UnwrapGroups(literal) is not LiteralExpression { Token: StringToken text }) return;
                operand = UnwrapGroups(operand);
                var saved = operand is NameExpression;
                if (operand is NameExpression alias && _names.TryGetValue(alias, out var source) &&
                    source.IsLocal && _definitionCandidates[source.Local.Value] &&
                    _binding.LocalDefinitions.WrittenLocals[source.Local.Value] == LocalWriteKind.None &&
                    _function.LocalSlots[source.Local.Value].Declaration is VariableDeclaration { Initializer: { } init })
                    operand = UnwrapGroups(init);
                if (operand is not UnaryExpression unary || unary.Operator != Operator.TypeOf ||
                    UnwrapGroups(unary.Expression) is not NameExpression name ||
                    !_names.TryGetValue(name, out var binding) || !binding.IsLocal || IsCaptured(binding.Local)) return;

                var slot = binding.Local.Value;
                // A saved type name need not describe a subsequently overwritten local.
                if (saved && _binding.LocalDefinitions.WrittenLocals[slot] != LocalWriteKind.None) return;
                if (equals ? text.Value == "null" : text.Value != "null") return;
                var shape = _localShapes?[slot] ?? default;
                if (!saved) shape.NonNull = true;
                // Host objects can override TypeOfValue. Specialize only behind a real tag/CLR guard.
                if (equals && _locals[slot] == FlowValueType.Dynamic)
                    shape.TypeHint = text.Value switch
                    {
                        "array" => FlowValueType.Object,
                        "string" => FlowValueType.String,
                        "float64" => FlowValueType.Number,
                        "int32" => FlowValueType.Int32,
                        "boolean" => FlowValueType.Boolean,
                        "int64" => FlowValueType.Int64,
                        "uint64" => FlowValueType.UInt64,
                        _ => FlowValueType.None
                    };
                SetShape(slot, shape);
            }

            /// <summary>
            /// Per-local shape facts that only survive a branch when both paths agree.
            /// </summary>
            private struct LocalShape
            {
                public TypeDeclaration Structural;
                public HostNativeObjectDescriptor Native;
                public Type Clr;
                public bool NonNull;
                public FlowValueType TypeHint;
            }

            private LocalShape ExpressionShape(Expression value, FlowValueType type, TypeReference contract)
            {
                var shape = contract == null ? default : ContractShape(contract);
                if (value == null) return shape;
                if (contract == null)
                {
                    _structuralTypes?.TryGetValue(value, out shape.Structural);
                    _nativeObjectTypes?.TryGetValue(value, out shape.Native);
                    _clrTypes?.TryGetValue(value, out shape.Clr);
                }
                if ((type & FlowValueTypeFacts.References) != 0) shape.NonNull = _expressions.IsNonNull(value);
                return shape;
            }

            private static bool IsValueRead(Expression value)
            {
                while (value.Parent is GroupExpression group) value = group;
                return value.Parent is not DeleteStatement &&
                    !(value.Parent is FunctionCallExpression call && call.Target == value);
            }

            // The fact belongs to this local value, never to an aliasable cell
            // or a module binding. Arguments can overwrite a saved receiver.
            private void MarkNonNull(Expression value, AstNode evaluation = null)
            {
                if (_function.IsModuleInitializer || _expressions.IsNonNull(value) ||
                    UnwrapGroups(value) is not NameExpression name ||
                    !_names.TryGetValue(name, out var binding) || !binding.IsLocal || IsCaptured(binding.Local) ||
                    evaluation != null && WritesLocal(evaluation, binding.Local)) return;
                var slot = binding.Local.Value;
                var shape = _localShapes?[slot] ?? default;
                if (shape.NonNull) return;
                shape.NonNull = true;
                SetShape(slot, shape);
            }

            private void SetShape(int slot, LocalShape shape)
            {
                if (_localShapes == null)
                {
                    if (shape.Structural == null && shape.Native == null && shape.Clr == null && !shape.NonNull && shape.TypeHint == FlowValueType.None) return;
                    _localShapes = RentShapes();
                    Array.Clear(_localShapes);
                }
                _localShapes[slot] = shape;
            }

            // Null represents a path with no shape facts. Only live branches
            // need distinct buffers, and the entry contracts stay immutable.
            private LocalShape[] RentShapes() =>
                _freeShapes != null && _freeShapes.TryPop(out var buffer) ? buffer : new LocalShape[_locals.Length];

            private LocalShape[] CopyShapes(LocalShape[] source)
            {
                if (source == null) return null;
                var copy = RentShapes();
                source.CopyTo(copy, 0);
                return copy;
            }

            private void ReleaseShapes(LocalShape[] shapes)
            {
                if (shapes != null) (_freeShapes ??= new()).Push(shapes);
            }

            private void RestoreShapes(LocalShape[] before)
            {
                ReleaseShapes(_localShapes);
                _localShapes = before;
            }

            private static void IntersectShape(ref LocalShape shape, in LocalShape other)
            {
                if (shape.Structural != other.Structural) shape.Structural = null;
                if (shape.Native != other.Native) shape.Native = null;
                if (shape.Clr != other.Clr) shape.Clr = null;
                if (shape.TypeHint != other.TypeHint) shape.TypeHint = FlowValueType.None;
                shape.NonNull &= other.NonNull;
            }

            private void JoinShapes(LocalShape[] other)
            {
                if (other == null)
                {
                    ReleaseShapes(_localShapes);
                    _localShapes = null;
                    return;
                }
                if (_localShapes != null)
                {
                    for (var i = 0; i < _localShapes.Length; i++)
                        IntersectShape(ref _localShapes[i], other[i]);
                }
                ReleaseShapes(other);
            }

            private bool TryGetStructuralFieldType(Expression owner, string name, out FlowValueType type)
            {
                var field = TypeReferenceFacts.GetFieldContract(_module, _function, _names, _structuralTypes, owner, name);
                type = TypeReferenceFacts.GetFlowType(_module.Declaration, field, _hostExports);
                return type != FlowValueType.None;
            }

            private FlowValueType GetTypedDocumentFlowType(TypedDocumentExpression expression, FlowValueType inferred)
            {
                if (expression.Contract == null) return inferred;
                var type = TypeReferenceFacts.GetFlowType(_module.Declaration, expression.Contract, _hostExports);
                return type == FlowValueType.None ? FlowValueType.Dynamic : type;
            }

            private bool TryGetDirectReturn(FunctionCallExpression call, out FlowValueType result, out NarrowIntegerInfo narrow)
            {
                narrow = null;
                result = FlowValueType.None;
                if (call.HasSpread || _directReturnTypes == null || !_binding.TryGetCallee(call, out var id, out var scalarLambda) ||
                    !_directReturnTypes.TryGetValue(id, out result)) return false;
                if (result == FlowValueType.None) return _optimisticDirect;
                if (!CanUseDirectReturn(call, id, scalarLambda)) return false;
                if (result == FlowValueType.Int32)
                    narrow = NarrowIntegerInfo.For(_module.Functions[_module.GetFunctionIndex(id)].Declaration.ReturnType?.Name);
                return true;
            }

            private bool CanUseDirectReturn(FunctionCallExpression call, FunctionId function, bool scalarLambda)
            {
                var index = _module.GetFunctionIndex(function);
                if (_directParameterTypes == null ||
                    (uint)index >= (uint)_directParameterTypes.Length)
                {
                    return false;
                }

                return _directParameterTypes[index] is { } parameters &&
                    FlowValueTypeFacts.CanPassArguments(call, _module.Functions[index], parameters, this, scalarLambda);
            }

            private static bool CanStoreCompoundResult(
                FlowValueType declared,
                FlowValueType result)
            {
                if (declared is FlowValueType.Int64 or FlowValueType.UInt64)
                {
                    return FlowValueTypeFacts.IsNumeric(result);
                }
                return FlowValueTypeFacts.IsNumberCompatible(declared) &&
                    FlowValueTypeFacts.IsNumberCompatible(result);
            }

            private LocalShape ContractShape(TypeReference contract)
            {
                LocalShape shape = default;
                TypeReferenceFacts.TryGetCustomType(_module.Declaration, contract, out shape.Structural);
                TypeReferenceFacts.TryGetNativeObject(_hostExports, contract, out shape.Native);
                TypeReferenceFacts.TryGetClrType(_hostExports, contract, out shape.Clr);
                return shape;
            }

            private FlowValueType AnalyzeName(NameExpression name)
            {
                // Resolve storage, path range and shape from the same binding and read.
                var binding = _names.TryGetValue(name, out var bound) ? bound : BoundName.Unbound;
                var type = FlowValueType.Dynamic;
                LocalShape shape = default;
                (long Min, long Max) range = default;
                var known = false;
                if (binding.IsContext && _module.Declaration.TryGetContext(binding.Name, out var context))
                {
                    type = TypeReferenceFacts.GetFlowType(_module.Declaration, context.DeclaredType, _hostExports);
                    if (type == FlowValueType.None) type = FlowValueType.Object;
                    TypeReferenceFacts.TryGetNativeObject(_hostExports, context.DeclaredType, out shape.Native);
                }
                else if (binding.HasConstant)
                {
                    type = FromDatum(binding.Constant, binding.ConstantNumericHint);
                    if (binding.Constant.IsNumberStorage && TypeCheckOps.IsInt32(binding.Constant.Number))
                    {
                        known = true;
                        range.Min = range.Max = (int)binding.Constant.Number;
                    }
                }
                else if (binding.IsLocal)
                {
                    var slot = binding.Local.Value;
                    type = _locals[slot];
                    if (type == FlowValueType.None) type = FlowValueType.Dynamic;
                    ref var state = ref _slotStates[slot];
                    if (state.Dependency == ReadDependency.None) state.Dependency = ReadDependency.Type;
                    if (FlowValueTypeFacts.IsNumberCompatible(type))
                    {
                        known = _guardedIntegerRanges?.TryGetValue(slot, out range) == true;
                        if (!known)
                        {
                            // Missing facts are dependencies too. A later pass may prove an invariant.
                            state.Dependency = ReadDependency.Range;
                            known = _invariantIntegerRanges?.TryGetValue(slot, out range) == true;
                        }
                        else if (type == FlowValueType.Number && FitsInt32(range.Min, range.Max))
                            type = FlowValueType.Int32;
                    }
                    if (_localShapes != null) shape = _localShapes[slot];
                }
                else if (binding.Upvalue.IsValid) type = GetUpvalueType(binding.Upvalue);
                else if (TryGetModuleValue(binding, out var moduleValue))
                {
                    if (moduleValue.CacheDeclaration != null)
                        (_moduleCachedReads ??= new())[name] = moduleValue.CacheDeclaration;
                    type = moduleValue.Type;
                    shape.Native = moduleValue.NativeType;
                    shape.Structural = moduleValue.StructuralType;
                }
                else if (binding.ModuleSymbol.IsValid && TypeReferenceFacts.GetBindingContract(_module, _function, binding) is { } contract)
                {
                    type = TypeReferenceFacts.GetFlowType(_module.Declaration, contract, _hostExports);
                    shape = ContractShape(contract);
                }
                else if (binding.IsUnshadowedGlobal)
                    _clrCatalog.TryGetType(name.Identifier?.Value, 0, out shape.Clr);
                if (!known && type == FlowValueType.Int32 &&
                    NarrowIntegerInfo.For(TypeReferenceFacts.GetBindingContract(_module, _function, binding)?.Name) is { } narrow)
                {
                    known = true;
                    range = (narrow.Min, narrow.Max);
                }
                if (shape.TypeHint != FlowValueType.None)
                    _expressions.RecordTypeHint(name, shape.TypeHint, _hostExports);
                RecordShape(name, shape);
                return RecordValue(name, type, known, range.Min, range.Max, shape.NonNull);
            }

            private FlowValueType GetUpvalueType(UpvalueSlotId slot)
            {
                if (_upvalueTypes == null ||
                    !slot.IsValid ||
                    (uint)slot.Value >= (uint)_upvalueTypes.Length)
                {
                    return FlowValueType.Dynamic;
                }
                var type = _upvalueTypes[slot.Value];
                return type == FlowValueType.None ? FlowValueType.Dynamic : type;
            }

            private bool GetPackedArrayConstructionType(
                NewExpression expression,
                out FlowValueType type)
            {
                type = FlowValueType.None;
                if (expression?.Expression?.Target is not NameExpression name ||
                    !_names.TryGetValue(name, out var binding) ||
                    !binding.IsUnshadowedGlobal)
                {
                    return false;
                }
                return FlowValueTypeFacts.TryGetPackedArrayType(binding.Name, out type);
            }

            private FlowValueType GetFactoryResult(FunctionCallExpression call, HostExportDescriptor descriptor)
            {
                if (descriptor.Method.DeclaringType == typeof(NumberValue) &&
                    descriptor.Method.Name == nameof(NumberValue.CreateCore) && call.Arguments.Count == 1 &&
                    GetExpressionType(call.Arguments[0]) == FlowValueType.Int32)
                    return FlowValueType.Int32;
                return GetNativeFlowType(descriptor.ReturnKind);
            }

            private bool TryGetValueFactory(FunctionCallExpression call, out HostExportDescriptor factory)
            {
                factory = null;
                return call?.Target is NameExpression name && _names.TryGetValue(name, out var binding) &&
                    binding.IsUnshadowedGlobal && _hostExports.TryGetValueFactory(binding.Name, out factory) &&
                    HostExportArgumentFacts.CanBindArguments(call, factory.ParameterKinds, factory.RequiredScriptParameterCount,
                        factory.Parameters, factory.TakesContext ? 1 : 0, this,
                        factory.UseDynamicForExtraArguments);
            }

            private bool TryGetHostExport(FunctionCallExpression call, out HostExportDescriptor descriptor)
            {
                if (_hostCalls != null && _hostCalls.TryGetValue(call, out descriptor))
                    return descriptor != null;
                descriptor = null;
                if (call?.Target is GetPropertyExpression property &&
                    TryGetStaticPropertyName(property.Property, out var memberName) &&
                    property.Object is NameExpression receiver && _names.TryGetValue(receiver, out var binding))
                {
                    var import = LoadedImportFacts.Resolve(_module, _function, binding);
                    if (import != null) descriptor = LoadedImportFacts.GetNative(import, memberName, _hostExports);
                    else if (_hostExports.TryResolveExportOwner(binding, receiver.Identifier?.Value,
                        _module.Declaration.Imports, out var ownerName))
                        _hostExports.TryGetGlobal(ownerName, memberName, out descriptor);
                    if (descriptor != null)
                    {
                        HostExportArgumentFacts.TrySelectOverload(descriptor, call.Arguments,
                            this, out descriptor);
                    }
                }
                (_hostCalls ??= new())[call] = descriptor;
                return descriptor != null;
            }

            private bool TryGetHostExportContract(
                FunctionCallExpression call,
                out HostNativeObjectDescriptor nativeType)
            {
                nativeType = null;
                if (call?.Target is not GetPropertyExpression property ||
                    !TryGetStaticPropertyName(
                        property.Property,
                        out var memberName) ||
                    property.Object is not NameExpression receiver ||
                    !_names.TryGetValue(receiver, out var binding))
                {
                    return false;
                }

                HostExportDescriptor descriptor = null;
                var import = LoadedImportFacts.Resolve(
                    _module,
                    _function,
                    binding);
                if (import != null)
                {
                    descriptor = LoadedImportFacts.GetNative(
                        import,
                        memberName,
                        _hostExports);
                }
                else if (_hostExports.TryResolveExportOwner(
                    binding,
                    receiver.Identifier?.Value,
                    _module.Declaration.Imports,
                    out var ownerName))
                {
                    _hostExports.TryGetGlobal(
                        ownerName,
                        memberName,
                        out descriptor);
                }
                if (descriptor == null)
                {
                    return false;
                }

                Type returnType = null;
                for (var candidate = descriptor;
                    candidate != null;
                    candidate = candidate.NextOverload)
                {
                    if (candidate.ReturnKind is not (AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject) ||
                        returnType != null &&
                        returnType != candidate.Method.ReturnType)
                    {
                        return false;
                    }
                    returnType = candidate.Method.ReturnType;
                }
                return returnType != null &&
                    _hostExports.TryGetNativeObject(returnType, out nativeType);
            }

            private void BindLoadedConstant(GetPropertyExpression property)
            {
                if (property.Object is not NameExpression receiver ||
                    !TryGetStaticPropertyName(property.Property, out var name) ||
                    !_names.TryGetValue(receiver, out var binding)) return;
                var import = LoadedImportFacts.Resolve(_module, _function, binding);
                if (!LoadedImportFacts.TryGetStatic(import, name, out var value) ||
                    value.Kind is not (ValueKind.Null or ValueKind.Boolean or ValueKind.Number or ValueKind.Int32 or
                        ValueKind.Int64 or ValueKind.UInt64 or ValueKind.String)) return;
                _function.SetConstantProperty(property, new InlineConstant(value));
                LoadedImportFacts.Record(import, name, value);
            }

            private bool TryGetHostExportConstant(GetPropertyExpression property, out FlowValueType type,
                out HostNativeObjectDescriptor native, out NarrowIntegerInfo narrow)
            {
                native = null;
                narrow = null;
                type = FlowValueType.None;
                if (property.Object is NameExpression receiver &&
                    TryGetStaticPropertyName(property.Property, out var memberName) &&
                    _names.TryGetValue(receiver, out var binding) &&
                    _hostExports.TryResolveExportOwner(
                        binding,
                        receiver.Identifier?.Value,
                        _module.Declaration.Imports,
                        out var ownerName) &&
                    _hostExports.TryGetConstant(ownerName, memberName, out var field))
                {
                    type = ClrTypeCatalog.GetFlowType(field.FieldType);
                    if (type == FlowValueType.Object) _hostExports.TryGetNativeObject(field.FieldType, out native);
                    if (type == FlowValueType.Int32) narrow = NarrowIntegerInfo.For(field.FieldType);
                    return true;
                }
                return false;
            }

            private static bool IsStaticProperty(Expression property, string expected)
            {
                return property is NameExpression name &&
                    StringComparer.Ordinal.Equals(name.Identifier?.Value, expected);
            }

            private bool TryGetNativeValuePropertyType(
                FlowValueType receiver, Expression property, out FlowValueType type)
            {
                var member = TryGetStaticPropertyName(property, out var name) && _hostExports.TryGetNativeValue(receiver, out var owner)
                    ? owner.GetValueGetter(name) : null;
                type = member != null ? GetNativeFlowType(member.ReturnKind) : FlowValueType.None;
                return member != null;
            }

            private bool TryGetNativeValueCallType(FunctionCallExpression call, out FlowValueType type)
            {
                type = FlowValueType.None;
                _nativeCalls?.Remove(call);
                if (call.Target is not GetPropertyExpression property ||
                    !TryGetStaticPropertyName(property.Property, out var name) ||
                    !_expressions.TryGetType(property.Object, out var receiver))
                    return false;
                if (!_hostExports.TryGetNativeValue(receiver, out var owner)) return false;
                var binding = owner.BindValueMethod(name, call.Arguments, this, receiver);
                (_nativeCalls ??= new Dictionary<FunctionCallExpression, HostNativeMethodDescriptor>())[call] = binding;
                if (binding == null) return false;
                type = GetNativeFlowType(binding.ReturnKind);
                if (binding.Method.DeclaringType == typeof(StringValue) && binding.Method.Name == nameof(StringValue.CharCodeAtCore) &&
                    IsBoundedCharacterRead(call, property)) type = FlowValueType.Int32;
                return true;
            }

            private bool TryGetLocalFieldType(GetPropertyExpression property, out FlowValueType type)
            {
                type = FlowValueType.Dynamic;
                return property.Object is NameExpression name &&
                    _names.TryGetValue(name, out var binding) && binding.IsLocal &&
                    TryGetStaticPropertyName(property.Property, out var field) &&
                    _binding.LocalDefinitions.TryGetFieldInitializer(binding.Local, field, out var value) &&
                    _expressions.TryGetType(value, out type) &&
                    (FlowValueTypeFacts.IsPackedArray(type) || FlowValueTypeFacts.IsNumeric(type) ||
                     type is FlowValueType.Boolean or FlowValueType.String);
            }

            private static bool TryGetStaticPropertyName(
                Expression property,
                out string name)
            {
                if (property is NameExpression nameExpression &&
                    !string.IsNullOrEmpty(nameExpression.Identifier?.Value))
                {
                    name = nameExpression.Identifier.Value;
                    return true;
                }
                name = null;
                return false;
            }

            private void WriteTarget(Expression target, FlowValueType type, bool known, long min, long max, LocalShape shape = default)
            {
                if (target is not NameExpression name || !_names.TryGetValue(name, out var binding)) return;
                if (_function.IsModuleInitializer && binding.ModuleSymbol.IsValid)
                    WriteModuleTarget(binding, type, shape.Structural, shape.Native);
                if (!binding.Local.IsValid) return;

                var slot = binding.Local.Value;
                if (IsCaptured(binding.Local)) shape = default;
                InvalidateIndex(slot);
                if (_entryShapes != null && _function.LocalSlots[slot].IsParameter)
                {
                    shape.Structural = _entryShapes[slot].Structural ?? shape.Structural;
                    shape.Native = _entryShapes[slot].Native ?? shape.Native;
                }
                SetShape(slot, shape);
                MergeLocal(binding.Local, type);
                RecordIntegerRange(binding.Local, binding.IsLocal && known, min, max);
            }

            private void MergeLocal(LocalSlotId slot, FlowValueType type)
            {
                if (!slot.IsValid || (uint)slot.Value >= (uint)_locals.Length)
                {
                    return;
                }
                if (IsCaptured(slot)) type = FlowValueType.Dynamic;
                else if (_slotStates[slot.Value].FixedStorage != FlowValueType.None)
                {
                    type = _slotStates[slot.Value].FixedStorage;
                }
                if (type == FlowValueType.None && _optimisticDirect)
                {
                    return;
                }
                var merged = FlowValueTypeFacts.Merge(
                    _locals[slot.Value],
                    type == FlowValueType.None ? FlowValueType.Dynamic : type);
                if (merged != _locals[slot.Value])
                {
                    // Later reads see the new type immediately. Only earlier reads
                    // of this slot can depend on the old value.
                    _needsReanalysis |= _slotStates[slot.Value].Dependency != ReadDependency.None;
                    _locals[slot.Value] = merged;
                }

            }

            private bool PlanLocalStorage()
            {
                if (!_definitionCandidates.AsSpan().Contains(true)) return false;
                if (_names.Count != 0)
                    new LocalCoercionAnalyzer(_binding, _expressions, _directParameterTypes, _slotStates).Analyze();

                var changed = false;
                for (var i = 0; i < _locals.Length; i++)
                {
                    if (!_definitionCandidates[i] || _slotStates[i].FixedStorage != FlowValueType.None) continue;
                    ref var state = ref _slotStates[i];
                    var storage = _locals[i];
                    if (!FlowValueTypeFacts.IsNumeric(storage) && HasOnlyNumberDefinitions(i))
                        storage = FlowValueType.Number;

                    // A numeric use accepts an already proven integer representation.
                    if (!state.CannotCoerce && state.Demand != NativeCoercionKind.None &&
                        !(state.Demand == NativeCoercionKind.ArithmeticNumber && FlowValueTypeFacts.IsNumeric(storage)))
                        storage = DirectParameterType.FromCoercion(state.Demand).Type;
                    if (storage == _locals[i]) continue;
                    state.FixedStorage = _locals[i] = storage;
                    changed |= state.Dependency != ReadDependency.None;
                }
                return changed;
            }

            private FunctionDeclaration GetDirectCallDeclaration(FunctionCallExpression call)
            {
                if (call?.Target is not NameExpression target)
                    return TypeReferenceFacts.GetImportedFunction(_module, _names, call?.Target)?.Declaration;
                if (!_names.TryGetValue(target, out var binding)) return null;
                if (binding.DirectFunction.IsValid)
                {
                    var index = _module.GetFunctionIndex(binding.DirectFunction);
                    return index >= 0 ? _module.Functions[index].Declaration : null;
                }
                if (binding.ModuleSymbol.IsValid &&
                    _module.TryGetFunction(_module.Symbols[binding.ModuleSymbol].Declaration, out var function) &&
                    !function.IsReassigned) return function.Declaration;
                return null;
            }

            private bool HasOnlyNumberDefinitions(int slot)
            {
                var hasDefinition = false;
                foreach (var definition in _localDefinitions[slot])
                {
                    // A mutation writes a numeric value. An assignment whose RHS is a
                    // mutation still contributes its own expression type to its target.
                    if (definition.IsMutation) continue;
                    if (definition.Value == null || !_expressions.TryGetType(definition.Value, out var type) ||
                        !FlowValueTypeFacts.IsNumberCompatible(type)) return false;
                    hasDefinition = true;
                }
                return hasDefinition;
            }

            private bool IsCaptured(LocalSlotId slot) => _binding.LocalDefinitions.IsCaptured(slot);

            private void AnalyzeFor(ForStatement loop)
            {
                if (loop.Initializer is Statement initializer) AnalyzeStatement(initializer);
                else if (loop.Initializer is Expression expression) AnalyzeExpression(expression);

                // Only the possible counter needs its incoming lower bound.
                var counter = LocalSlotId.Invalid;
                if (loop.Condition is BinaryExpression { Left: NameExpression name } comparison &&
                    (comparison.Operator == Operator.LessThan || comparison.Operator == Operator.LessThanOrEqual) &&
                    _names.TryGetValue(name, out var binding) && binding.IsLocal && !IsCaptured(binding.Local))
                    counter = binding.Local;
                var min = counter.IsValid && _guardedIntegerRanges?.TryGetValue(counter.Value, out var entry) == true
                    ? entry.Min : int.MinValue;

                InvalidateLoopWrites(loop);
                var before = SnapshotIntegerRanges();
                var beforeFor = CopyShapes(_localShapes);
                var indexBounds = IndexBoundCount;
                AnalyzeExpression(loop.Condition);
                RefineCondition(loop.Condition);

                var outer = _activeInduction;
                var safe = TryGetSafeInt32Induction(loop, counter, out var incrementorMax);
                if (loop.Initializer is VariableDeclaration declaration && _declarations.TryGetValue(declaration, out var slot))
                {
                    // An unrelated declaration in the header gives no information
                    // about the starting value of the variable in the condition.
                    _slotStates[slot.Value].IsBoundedCounter = safe && counter.Value == slot.Value;
                }
                _activeInduction = safe ? counter : LocalSlotId.Invalid;
                if (safe && _guardedIntegerRanges?.TryGetValue(counter.Value, out var range) == true)
                    _guardedIntegerRanges[counter.Value] = (Math.Max(min, range.Min), range.Max);
                AnalyzeStatement(loop.Body);
                // A continue can skip both writes and successful dereferences.
                InvalidateLoopWrites(loop.Body);
                if (loop.Incrementor != null) RestoreShapes(CopyShapes(beforeFor));
                if (safe && min <= incrementorMax)
                    WritableRanges.TryAdd(counter.Value, (min, incrementorMax));
                AnalyzeExpression(loop.Incrementor);
                _activeInduction = outer;
                RestoreShapes(beforeFor);
                RestoreIntegerRanges(before);
                RestoreIndexBounds(indexBounds);
            }

            private bool TryGetSafeInt32Induction(ForStatement statement, LocalSlotId slot, out long incrementorMax)
            {
                incrementorMax = 0;
                if (!slot.IsValid || _locals[slot.Value] != FlowValueType.Int32 ||
                    statement.Condition is not BinaryExpression condition ||
                    !_expressions.TryGetType(condition.Right, out var boundType) ||
                    boundType != FlowValueType.Int32 || WritesLocal(condition.Right, slot))
                    return false;

                var writes = new Int32InductionWriteAnalyzer(this, slot);
                writes.Analyze(statement.Body, rejectNestedLoops: true);
                var bodyDelta = writes.MaximumDelta;
                writes.Analyze(statement.Incrementor, rejectNestedLoops: false);
                if (!writes.IsValid || writes.MaximumDelta <= 0)
                {
                    return false;
                }

                // The condition bounds every iteration, including paths that continue.
                // Use an upper bound independent of the counter's previous inferred range.
                long bound = TryEvaluateInt32Constant(condition.Right, out var constant) ? constant :
                    condition.Right is NameExpression name && _names.TryGetValue(name, out var binding) &&
                    binding.IsLocal && !IsCaptured(binding.Local) && !WritesLocal(statement, binding.Local) &&
                    _expressions.TryGetRange(name, out var range) ? range.Max :
                    IsNativeLengthBound(condition.Right) ? MaxNativeLength : int.MaxValue;
                var bodyMax = condition.Operator == Operator.LessThan ? bound - 1 : bound;
                if (bodyMax + writes.MaximumDelta > int.MaxValue) return false;
                incrementorMax = bodyMax + bodyDelta;
                return true;
            }

            private const int MaxNativeLength = int.MaxValue - 32;

            private Expression ResolveLengthBound(Expression expression)
            {
                expression = UnwrapGroups(expression);
                if (expression is NameExpression name && _names.TryGetValue(name, out var binding) &&
                    binding.IsLocal && !IsCaptured(binding.Local) && !FunctionWritesLocal(binding.Local))
                {
                    var slot = _function.LocalSlots[binding.Local.Value];
                    // Callers can override a parameter's default length.
                    if (!slot.IsParameter && _definitionCandidates[binding.Local.Value] && slot.Declaration is VariableDeclaration declaration)
                        return UnwrapGroups(declaration.Initializer);
                }
                return expression;
            }

            private bool IsNativeLengthBound(Expression expression)
            {
                expression = ResolveLengthBound(expression);
                if (expression is not GetPropertyExpression property ||
                    !IsStaticProperty(property.Property, "length") ||
                    !_expressions.TryGetType(property.Object, out var ownerType))
                {
                    return false;
                }
                return ownerType == FlowValueType.String ||
                    FlowValueTypeFacts.IsPackedArray(ownerType);
            }

            private struct Int32InductionWriteAnalyzer : IAstChildVisitor
            {
                private readonly TypeAnalyzer _owner;
                private readonly LocalSlotId _slot;
                private readonly bool _allowSignedSteps;
                private bool _rejectNestedLoops;

                public Int32InductionWriteAnalyzer(
                    TypeAnalyzer owner,
                    LocalSlotId slot, bool allowSignedSteps = false)
                {
                    _owner = owner;
                    _slot = slot;
                    _allowSignedSteps = allowSignedSteps;
                    IsValid = true;
                }

                public bool IsValid { get; private set; }
                public long MinimumDelta { get; private set; }
                public long MaximumDelta { get; private set; }

                public void Analyze(AstNode node, bool rejectNestedLoops)
                {
                    if (!IsValid || node == null) return;
                    _rejectNestedLoops = rejectNestedLoops;
                    Visit(node);
                }

                public void Visit(AstNode node)
                {
                    if (!IsValid || !_owner.WritesLocal(node, _slot)) return;

                    if (_rejectNestedLoops &&
                        node is ForStatement or ForInStatement or WhileStatement)
                    {
                        IsValid = false;
                        return;
                    }

                    if (node is IfStatement conditional)
                    {
                        Visit(conditional.Condition);
                        var before = (MinimumDelta, MaximumDelta);
                        Visit(conditional.Body);
                        var then = (MinimumDelta, MaximumDelta);
                        (MinimumDelta, MaximumDelta) = before;
                        Visit(conditional.Else);
                        MinimumDelta = Math.Min(then.MinimumDelta, MinimumDelta);
                        MaximumDelta = Math.Max(then.MaximumDelta, MaximumDelta);
                        return;
                    }

                    if (node is AssignmentExpression { Left: DestructuringPattern })
                    {
                        IsValid = false;
                        return;
                    }
                    if (_owner.IsLocalName(WriteTargetOf(node), _slot))
                    {
                        if (TryGetPositiveStep(node, out var delta))
                            MaximumDelta += delta;
                        else if (!_allowSignedSteps) IsValid = false;
                        else if (node is UnaryExpression) MinimumDelta--;
                        else if (node is CompoundExpression compound && !_owner.WritesLocal(compound.Right, _slot) &&
                            _owner.TryGetIntegerRange(compound.Right, out var low, out var high) && FitsInt32(low, high))
                        {
                            if (compound.Operator.SimplerOperator == Operator.Subtract) (low, high) = (-high, -low);
                            else if (compound.Operator.SimplerOperator != Operator.Add) IsValid = false;
                            // Include intermediate values even if later writes
                            // cancel this step or a continue skips the next one.
                            MinimumDelta += Math.Min(0, low);
                            MaximumDelta += Math.Max(0, high);
                        }
                        else IsValid = false;
                        if (!_allowSignedSteps && MaximumDelta > int.MaxValue) IsValid = false;
                        return;
                    }
                    AstTraversal.VisitChildren(node, ref this);
                }
            }

            private bool FunctionWritesLocal(LocalSlotId slot) => _binding.LocalDefinitions.WrittenLocals[slot.Value] != LocalWriteKind.None;

            private bool WritesLocal(AstNode node, LocalSlotId slot) => _binding.LocalDefinitions.Writes(node).Contains(slot.Value);

            private bool IsLocalName(Expression expression, LocalSlotId slot)
            {
                return expression is NameExpression name &&
                    _names.TryGetValue(name, out var binding) &&
                    binding.IsLocal &&
                    binding.Local.Equals(slot);
            }

            // CLR string storage can also carry script null. Only specialize + when
            // at least one operand is known to produce an actual string.
            private bool StringMayBeNull(Expression expression, HashSet<int> visiting = null)
            {
                while (expression is GroupExpression group && group.Expressions.Count == 1)
                    expression = group.Expression;
                if (expression is LiteralExpression or TemplateStringExpression ||
                    expression is UnaryExpression unary && unary.Operator == Operator.TypeOf)
                    return expression is LiteralExpression literal && literal.Token is not StringToken;
                if (expression is BinaryExpression binary && binary.Operator == Operator.Add)
                    return StringMayBeNull(binary.Left, visiting) && StringMayBeNull(binary.Right, visiting);
                if (expression is CompoundExpression compound && compound.Operator.SimplerOperator == Operator.Add)
                    return StringMayBeNull(compound.Left, visiting) && StringMayBeNull(compound.Right, visiting);
                if (expression is NameExpression name && _names.TryGetValue(name, out var binding) &&
                    binding.IsLocal && _definitionCandidates[binding.Local.Value])
                {
                    var slot = binding.Local.Value;
                    visiting ??= new();
                    if (!visiting.Add(slot)) return false;
                    foreach (var definition in _localDefinitions[slot])
                        if (definition.Value != null || _unobservedInitialNulls?[slot] != true)
                            if (StringMayBeNull(definition.Value, visiting)) { visiting.Remove(slot); return true; }
                    visiting.Remove(slot);
                    return _localDefinitions[slot].Count == 0;
                }
                return true;
            }

            private FlowValueType AnalyzeBinary(Operator op, Expression leftExpression, Expression rightExpression,
                FlowValueType left, FlowValueType right)
            {
                var concatenates = op == Operator.Add &&
                    (left == FlowValueType.String && !StringMayBeNull(leftExpression) ||
                     right == FlowValueType.String && !StringMayBeNull(rightExpression));
                return FlowValueTypeFacts.BinaryResult(op, left, right, concatenates);
            }

            private bool TryGetDeclaredNumericType(
                Expression expression,
                out FlowValueType type)
            {
                type = FlowValueType.None;
                expression = UnwrapGroups(expression);
                if (expression is CheckExpression check)
                {
                    type = TypeReferenceFacts.GetFlowType(
                        _module.Declaration,
                        check.AssertedType,
                        _hostExports);
                    return FlowValueTypeFacts.IsNumeric(type);
                }
                if (expression is NameExpression name &&
                    _names.TryGetValue(name, out var binding) &&
                    binding.IsLocal)
                {
                    // Inferred storage is an implementation choice, not a numeric
                    // contract on assignments to a weak local.
                    if (_function.LocalSlots[binding.Local.Value].Declaration is not VariableDeclaration { DeclaredType: not null }) return false;
                    type = _slotStates[binding.Local.Value].FixedStorage;
                    return FlowValueTypeFacts.IsNumeric(type);
                }
                // Packed element conversion applies only to the stored value.
                // The assignment expression keeps the operator's result.
                if (expression is GetPropertyExpression property &&
                    TryGetStaticPropertyName(property.Property, out var fieldName) &&
                    _structuralTypes?.TryGetValue(property.Object, out var owner) == true)
                {
                    var module = GetTypeModule(owner);
                    for (var i = 0; i < owner.Fields.Count; i++)
                    {
                        var field = owner.Fields[i];
                        if (StringComparer.Ordinal.Equals(field.Name.Value, fieldName))
                        {
                            type = TypeReferenceFacts.GetFlowType(module, field.Type);
                            return FlowValueTypeFacts.IsNumeric(type);
                        }
                    }
                }
                return false;
            }

            private FlowValueType AnalyzeUnary(UnaryExpression expression, FlowValueType operand)
            {
                var op = expression.Operator;
                if (op == Operator.LogicalNot) return FlowValueType.Boolean;
                if (op == Operator.TypeOf) return FlowValueType.String;
                if (op == Operator.BitwiseNot)
                {
                    if (operand is FlowValueType.Int64 or FlowValueType.UInt64)
                    {
                        return operand;
                    }
                    if (FlowValueTypeFacts.ContainsExact64(operand))
                    {
                        return FlowValueType.Dynamic;
                    }
                    return FlowValueTypeFacts.IsNumberCompatible(operand) ? FlowValueType.Int32 : FlowValueType.Number;
                }
                if (op == Operator.Negate)
                {
                    if (operand is FlowValueType.Int64 or FlowValueType.UInt64)
                    {
                        return operand;
                    }
                    if (FlowValueTypeFacts.ContainsExact64(operand))
                    {
                        return FlowValueType.Dynamic;
                    }
                    // Native negation needs both operand and result to fit. In
                    // particular, the operand of -2147483648 must stay wide.
                    if (operand == FlowValueType.Int32 &&
                        TryGetIntegerRange(expression.Expression, out var min, out var max) &&
                        min > int.MinValue && (min > 0 || max < 0 ||
                            expression.Expression is NameExpression name &&
                            _names.TryGetValue(name, out var binding) && binding.IsLocal &&
                            _slotStates[binding.Local.Value].ExcludesZero)) return FlowValueType.Int32;
                    if (expression.Expression is LiteralExpression
                        {
                            Token: NumberToken
                            {
                                Suffix: NumericLiteralSuffix.Int64
                            } number
                        } &&
                        number.TryGetNegatedInt64(out _))
                    {
                        return FlowValueType.Int64;
                    }
                    return FlowValueType.Number;
                }
                return operand;
            }

            private FlowValueType AnalyzeMutation(UnaryExpression expression, FlowValueType operand)
            {
                var op = expression.Operator;
                var known = TryGetIntegerRange(expression.Expression, out var min, out var max);
                var delta = op == Operator.PreIncrement || op == Operator.PostIncrement ? 1 : -1;
                // Round like Number even at the unit-step precision boundary.
                var nextMin = (long)((double)min + delta);
                var nextMax = (long)((double)max + delta);
                var writeType = GetMutationWriteType(expression, operand, known, nextMin, nextMax);
                WriteTarget(expression.Expression, writeType, known, nextMin, nextMax);
                return op == Operator.PostIncrement || op == Operator.PostDecrement
                    ? RecordValue(expression, operand, known, min, max)
                    : RecordValue(expression, writeType, known, nextMin, nextMax);
            }

            private FlowValueType GetMutationWriteType(UnaryExpression expression, FlowValueType operand,
                bool known, long nextMin, long nextMax)
            {
                if (TryGetDeclaredNumericType(expression.Expression, out var declared))
                {
                    return declared;
                }
                if (GetInductionType(expression.Expression) is var induction &&
                    induction != FlowValueType.None)
                {
                    return induction;
                }
                if (operand is FlowValueType.Int64 or FlowValueType.UInt64)
                {
                    return operand;
                }
                if (FlowValueTypeFacts.ContainsExact64(operand))
                {
                    return FlowValueType.Dynamic;
                }
                if (!known || !FlowValueTypeFacts.IsNumberCompatible(operand)) return FlowValueType.Number;
                if (operand is FlowValueType.Int32 or FlowValueType.Number && FitsInt32(nextMin, nextMax))
                {
                    return FlowValueType.Int32;
                }
                if (operand == FlowValueType.UInt32 && FitsUInt32(nextMin, nextMax))
                {
                    return FlowValueType.UInt32;
                }
                return FlowValueType.Number;
            }

            // A back edge, continue or exception can expose an intermediate write.
            private void InvalidateWrittenShapes(AstNode node)
            {
                if (_localShapes == null) return;
                foreach (var slot in _binding.LocalDefinitions.Writes(node))
                    InvalidateShape(slot);
            }

            private void InvalidateShape(int slot)
            {
                if (_localShapes != null) _localShapes[slot] = _entryShapes?[slot] ?? default;
            }

            private void InvalidateLoopWrites(AstNode loop)
            {
                foreach (var slot in _binding.LocalDefinitions.Writes(loop))
                {
                    InvalidateIndex(slot);
                    InvalidateShape(slot);
                    _guardedIntegerRanges?.Remove(slot);
                }
            }

            private FlowValueType GetInductionType(Expression expression) =>
                _activeInduction.IsValid && IsLocalName(expression, _activeInduction)
                    ? FlowValueType.Int32 : FlowValueType.None;

            /// <summary>Collects storage demands from the already bound local uses.</summary>
            private struct LocalCoercionAnalyzer
            {
                private readonly ModulePlan _module;
                private readonly Dictionary<NameExpression, BoundName> _names;
                private readonly Dictionary<VariableDeclaration, LocalSlotId> _declaredSlots;
                private readonly ExpressionFacts _expressions;
                private readonly DirectParameterType[][] _directParameters;
                private readonly LocalState[] _states;
                private List<(int Source, int Target)> _copies;

                public LocalCoercionAnalyzer(FunctionBinding binding,
                    ExpressionFacts expressionTypes,
                    DirectParameterType[][] directParameters, LocalState[] states)
                {
                    _module = binding.Module;
                    _names = binding.Names;
                    _declaredSlots = binding.Declarations;
                    _expressions = expressionTypes;
                    _directParameters = directParameters;
                    var candidates = binding.LocalDefinitions.Candidates;
                    _states = states;
                    for (var i = 0; i < candidates.Length; i++) _states[i].CannotCoerce = !candidates[i];
                }

                public void Analyze()
                {
                    foreach (var (name, binding) in _names)
                        if (binding.IsLocal && !_states[binding.Local.Value].CannotCoerce) RecordUse(name, binding);
                    if (_copies != null) PropagateCopies();
                }

                // Integer truncation is idempotent. Walk copies backwards so a
                // straight chain sees its final use in one pass. A missing demand
                // can still arrive through another copy, even around a cycle.
                private void PropagateCopies()
                {
                    var rejectUnknown = false;
                    while (true)
                    {
                        var changed = false;
                        var pending = false;
                        for (var i = _copies.Count - 1; i >= 0; i--)
                        {
                            var (source, target) = _copies[i];
                            ref var from = ref _states[source];
                            ref var to = ref _states[target];
                            if (from.CannotCoerce) continue;
                            if (!rejectUnknown && !to.CannotCoerce && to.Demand == NativeCoercionKind.None)
                            {
                                pending = true;
                                continue;
                            }
                            if (to.CannotCoerce || to.Demand != NativeCoercionKind.Int32Bitwise ||
                                from.Demand is not (NativeCoercionKind.None or NativeCoercionKind.Int32Bitwise))
                                from.CannotCoerce = true;
                            else if (from.Demand == NativeCoercionKind.None)
                                from.Demand = NativeCoercionKind.Int32Bitwise;
                            else continue;
                            changed = true;
                        }
                        // Each change adds a demand or permanently rejects a slot.
                        if (changed) continue;
                        if (!pending) return;
                        rejectUnknown = true;
                    }
                }

                private bool TryRecordCopy(int source, AstNode current)
                {
                    // Only a direct call can request integer storage here.
                    if (_directParameters == null) return false;
                    var target = -1;
                    if (current.Parent is VariableDeclaration declaration &&
                        ReferenceEquals(declaration.Initializer, current) &&
                        declaration.Pattern == null &&
                        _declaredSlots.TryGetValue(declaration, out var declaredSlot))
                    {
                        target = declaredSlot.Value;
                    }
                    else if (current.Parent is AssignmentExpression assignment &&
                        ReferenceEquals(assignment.Right, current) &&
                        assignment.Parent is ExpressionStatement &&
                        assignment.Left is NameExpression assigned &&
                        _names.TryGetValue(assigned, out var assignedBinding) &&
                        assignedBinding.IsLocal &&
                        (uint)assignedBinding.Local.Value < (uint)_states.Length)
                    {
                        target = assignedBinding.Local.Value;
                    }
                    if (target < 0 || target == source) return false;
                    (_copies ??= new()).Add((source, target));
                    return true;
                }

                private void RecordUse(NameExpression name, BoundName binding)
                {
                    var current = DirectParameterInference.GetUse(name);
                    // A discarded simple assignment can convert at the store.
                    // Any observable assignment result, compound mutation, or
                    // increment/decrement must retain full ScriptDatum semantics.
                    if (current.Parent is AssignmentExpression assignment &&
                        ReferenceEquals(assignment.Left, current))
                    {
                        if (assignment.Parent is ExpressionStatement)
                        {
                            return;
                        }
                        _states[binding.Local.Value].CannotCoerce = true;
                        return;
                    }
                    if (current.Parent is CompoundExpression compound &&
                            ReferenceEquals(compound.Left, current) ||
                        current.Parent is UnaryExpression mutation &&
                            ReferenceEquals(mutation.Expression, current) &&
                            IsMutation(mutation.Operator))
                    {
                        _states[binding.Local.Value].CannotCoerce = true;
                        return;
                    }

                    var demand = GetUseDemand(current);
                    if (demand == NativeCoercionKind.None)
                    {
                        if (!TryRecordCopy(binding.Local.Value, current))
                        {
                            _states[binding.Local.Value].CannotCoerce = true;
                        }
                        return;
                    }
                    var existing = _states[binding.Local.Value].Demand;
                    if (existing == NativeCoercionKind.None)
                    {
                        _states[binding.Local.Value].Demand = demand;
                    }
                    else if (existing != demand)
                    {
                        _states[binding.Local.Value].CannotCoerce = true;
                    }
                }

                private NativeCoercionKind GetUseDemand(AstNode current)
                {
                    if (current.Parent is BinaryExpression binary)
                        return GetBinaryOperandDemand(binary.Operator, current, binary.Left, binary.Right);
                    if (current.Parent is CompoundExpression compound && ReferenceEquals(compound.Right, current))
                        return GetBinaryOperandDemand(compound.Operator.SimplerOperator, current, compound.Left, compound.Right);
                    if (IsNumericIndexDemand(current))
                    {
                        return NativeCoercionKind.ArithmeticNumber;
                    }
                    if (current.Parent is UnaryExpression unary &&
                        ReferenceEquals(unary.Expression, current))
                    {
                        return FlowValueTypeFacts.UnaryDemand(unary.Operator, GetExpressionType(unary.Expression));
                    }
                    if (FlowValueTypeFacts.IsCondition(current))
                    {
                        return NativeCoercionKind.Boolean;
                    }
                    if (_directParameters == null ||
                        !DirectParameterInference.TryGetForwardedArgument(_module, _names, current, out var callee, out var argument) ||
                        (uint)callee >= (uint)_directParameters.Length ||
                        _directParameters[callee] is not { } parameters || argument >= parameters.Length)
                        return NativeCoercionKind.None;

                    var parameter = parameters[argument];
                    // A contract requires a check, never an implicit conversion.
                    // Truncation is safe only for an already proven Number.
                    if (parameter.IsInt32Coercion)
                        return FlowValueTypeFacts.IsNumberCompatible(GetExpressionType(current as Expression))
                            ? NativeCoercionKind.Int32Bitwise : NativeCoercionKind.None;
                    return parameter.Coercion;
                }

                private NativeCoercionKind GetBinaryOperandDemand(Operator op, AstNode operand,
                    Expression left, Expression right)
                {
                    var leftType = GetExpressionType(left);
                    var rightType = GetExpressionType(right);
                    if (FlowValueTypeFacts.MayShareExact64(leftType, rightType) ||
                        FlowValueTypeFacts.MayPromoteInteger(op, leftType, rightType))
                        return NativeCoercionKind.None;
                    if (FlowValueTypeFacts.IsCoercingArithmetic(op))
                    {
                        return NativeCoercionKind.ArithmeticNumber;
                    }

                    // Native storage keeps the arithmetic coercion, which turns
                    // null into zero and parses strings. '+' concatenates when
                    // either side is a string, and comparisons leave null
                    // unordered, so both disagree with it. Only an operand that
                    // is already numeric can be demanded here; a dynamic one
                    // falls back to the ScriptDatum plus numeric shadow, which
                    // reproduces those semantics exactly.
                    if (op == Operator.Add ||
                        op == Operator.Equal ||
                        op == Operator.NotEqual ||
                        op == Operator.LessThan ||
                        op == Operator.LessThanOrEqual ||
                        op == Operator.GreaterThan ||
                        op == Operator.GreaterThanOrEqual)
                    {
                        var operandType = GetExpressionType(operand as Expression);
                        if (FlowValueTypeFacts.IsNumberCompatible(operandType))
                        {
                            return NativeCoercionKind.ArithmeticNumber;
                        }
                    }
                    return NativeCoercionKind.None;
                }

                private bool IsNumericIndexDemand(AstNode current)
                {
                    Expression objectExpression = null;
                    if (current.Parent is GetElementExpression getElement &&
                        ReferenceEquals(getElement.Index, current))
                    {
                        objectExpression = getElement.Object;
                    }
                    else if (current.Parent is SetElementExpression setElement &&
                        ReferenceEquals(setElement.Index, current))
                    {
                        objectExpression = setElement.Object;
                    }
                    if (objectExpression == null)
                    {
                        return false;
                    }
                    var objectType = GetExpressionType(objectExpression);
                    return FlowValueTypeFacts.IsPackedArray(objectType);
                }

                private FlowValueType GetExpressionType(Expression expression)
                {
                    return expression != null &&
                        _expressions.TryGetType(expression, out var type)
                        ? type
                        : FlowValueType.Dynamic;
                }
            }

            private static FlowValueType FromInlineConstant(
                InlineConstant constant)
            {
                return FromDatum(constant.Value, constant.NumericHint);
            }

            private static FlowValueType FromDatum(
                ScriptDatum datum,
                NumericLiteralSuffix numericHint = NumericLiteralSuffix.None)
            {
                return datum.Kind switch
                {
                    ValueKind.Null => FlowValueType.Null,
                    ValueKind.Boolean => FlowValueType.Boolean,
                    ValueKind.Number or ValueKind.Int32 => numericHint switch
                    {
                        NumericLiteralSuffix.Number => FlowValueType.Number,
                        NumericLiteralSuffix.Int32 => FlowValueType.Int32,
                        NumericLiteralSuffix.UInt32 => FlowValueType.UInt32,
                        NumericLiteralSuffix.Int64 => FlowValueType.Number,
                        NumericLiteralSuffix.UInt64 => FlowValueType.Number,
                        _ => TypeCheckOps.IsInt32(datum.Number)
                            ? FlowValueType.Int32
                            : FlowValueType.Number
                    },
                    ValueKind.Int64 => FlowValueType.Int64,
                    ValueKind.UInt64 => FlowValueType.UInt64,
                    ValueKind.String => FlowValueType.String,
                    _ => datum.Reference switch
                    {
                        Runtime.Types.ScriptInt32Array => FlowValueType.Int32Array,
                        Runtime.Types.ScriptInt8Array => FlowValueType.Int8Array,
                        Runtime.Types.ScriptFloat32Array => FlowValueType.Float32Array,
                        Runtime.Types.ScriptFloat64Array => FlowValueType.Float64Array,
                        Runtime.Types.ScriptBooleanArray => FlowValueType.BooleanArray,
                        Runtime.Types.ScriptUInt8Array => FlowValueType.UInt8Array,
                        Runtime.Types.ScriptInt16Array => FlowValueType.Int16Array,
                        Runtime.Types.ScriptUInt16Array => FlowValueType.UInt16Array,
                        Runtime.Types.ScriptUInt32Array => FlowValueType.UInt32Array,
                        Runtime.Types.ScriptInt64Array => FlowValueType.Int64Array,
                        Runtime.Types.ScriptUInt64Array => FlowValueType.UInt64Array,
                        _ => FlowValueType.Object
                    }
                };
            }
        }
    }
}
