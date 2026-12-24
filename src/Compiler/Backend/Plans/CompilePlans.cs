using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Binding;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Emission;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace AuroraScript.Compiler.Backend.Plans
{
    internal enum FunctionVisibility
    {
        Exported,
        ModuleVisible,
        InternalOnly
    }

    internal enum FunctionCallConvention
    {
        Span,
        Fast0,
        Fast1,
        Fast2,
        Fast3,
        Fast4,
        Fast5,
        Fast6,
        Fast7
    }

    internal readonly struct InlineConstant
    {
        public InlineConstant(
            ScriptDatum value,
            NumericLiteralSuffix numericHint = NumericLiteralSuffix.None)
        {
            Value = value;
            NumericHint = value.IsNumberStorage
                ? numericHint
                : NumericLiteralSuffix.None;
        }

        public ScriptDatum Value { get; }
        public NumericLiteralSuffix NumericHint { get; }
    }

    internal readonly struct ContextualParameterType :
        IEquatable<ContextualParameterType>
    {
        public ContextualParameterType(
            FlowValueType type,
            HostNativeObjectDescriptor nativeObject = null)
        {
            Type = type;
            NativeObject = nativeObject;
        }

        public FlowValueType Type { get; }
        public HostNativeObjectDescriptor NativeObject { get; }

        public bool Equals(ContextualParameterType other) =>
            Type == other.Type &&
            NativeObject?.ClrType == other.NativeObject?.ClrType;

        public override bool Equals(object obj) =>
            obj is ContextualParameterType other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Type, NativeObject?.ClrType);
    }

    internal readonly struct LocalSlot
    {
        public LocalSlot(
            LocalSlotId id,
            int scopeId,
            string name,
            BackendSymbolKind kind,
            BackendSymbolFlags flags,
            MemberAccess access,
            AstNode declaration,
            Type type,
            bool isParameter)
        {
            Id = id;
            ScopeId = scopeId;
            Name = name;
            Kind = kind;
            Flags = flags;
            Access = access;
            Declaration = declaration;
            Type = type;
            IsParameter = isParameter;
        }

        public LocalSlotId Id { get; }
        public int ScopeId { get; }
        public string Name { get; }
        public BackendSymbolKind Kind { get; }
        public BackendSymbolFlags Flags { get; }
        public MemberAccess Access { get; }
        public AstNode Declaration { get; }
        public Type Type { get; }
        public bool IsParameter { get; }
    }

    internal readonly struct LocalScope
    {
        public LocalScope(int id, int parentId, AstNode owner)
        {
            Id = id;
            ParentId = parentId;
            Owner = owner;
        }

        public int Id { get; }
        public int ParentId { get; }
        public AstNode Owner { get; }
    }

    internal readonly struct UpvalueSlot
    {
        public UpvalueSlot(
            UpvalueSlotId id,
            string name,
            FunctionId sourceFunction,
            LocalSlotId sourceLocal,
            UpvalueSlotId sourceUpvalue,
            bool isInherited)
        {
            Id = id;
            Name = name;
            SourceFunction = sourceFunction;
            SourceLocal = sourceLocal;
            SourceUpvalue = sourceUpvalue;
            IsInherited = isInherited;
        }

        public UpvalueSlotId Id { get; }
        public string Name { get; }
        public FunctionId SourceFunction { get; }
        public LocalSlotId SourceLocal { get; }
        public UpvalueSlotId SourceUpvalue { get; }
        public bool IsInherited { get; }
    }

    // A try/finally without a catch consumes script exceptions. Its exceptional
    // exit can therefore reach the implicit null return even if every normal
    // path explicitly returns. Keep that boundary check in the emitted body.
    internal sealed class SwitchPlan
    {
        public readonly List<(ScriptDatum Value, int Arm)> Cases = new();
        public bool HasBreak;
    }

    internal enum Fallthrough { Never, AfterImplicitCatch, Normal }

    internal sealed class FunctionPlan
    {
        public FunctionPlan(
            FunctionId id,
            ModuleId module,
            ScopeId scope,
            FunctionDeclaration declaration,
            FunctionVisibility visibility,
            bool isModuleFunction)
        {
            Id = id;
            Module = module;
            Scope = scope;
            Declaration = declaration;
            Visibility = visibility;
            IsModuleFunction = isModuleFunction;
            Name = declaration?.Name?.Value;
            CallConvention = FunctionCallConvention.Span;
            LocalSlots = Array.Empty<LocalSlot>();
            LocalScopes = Array.Empty<LocalScope>();
            UpvalueSlots = Array.Empty<UpvalueSlot>();
            CapturedLocalSlots = Array.Empty<UpvalueSlot>();
            NestedFunctions = Array.Empty<FunctionId>();
            ParentLocalScopeId = -1;
            ImportedNativeCalls =
                new Dictionary<FunctionCallExpression, FunctionPlan>(
                    ReferenceEqualityComparer.Instance);
        }

        public FunctionId Id { get; }
        public int ModuleIndex { get; internal set; } = -1;
        public ModuleId Module { get; }
        public ScopeId Scope { get; }
        public FunctionDeclaration Declaration { get; }
        public string Name { get; }
        public bool IsModuleFunction { get; }
        public bool IsModuleInitializer { get; init; }
        public FunctionVisibility Visibility { get; set; }
        public FunctionCallConvention CallConvention { get; set; }
        public MethodInfo Method { get; set; }
        public int DynamicDelegateId { get; set; }
        public LocalSlot[] LocalSlots { get; set; }
        public Dictionary<(int Scope, string Name), LocalSlotId> LocalSlotsByName { get; set; }

        internal Dictionary<string, List<(IsExpression.BindingScope Scope, LocalSlotId Slot)>> PatternLocals;

        public LocalSlotId ResolveLocal(string name, int scope, AstNode use = null)
        {
            if (use != null && PatternLocals != null && PatternLocals.TryGetValue(name, out var patterns))
            {
                foreach (var pattern in patterns)
                    if (pattern.Scope.Contains(use.Range.Offset)) return pattern.Slot;
            }
            if (LocalSlotsByName == null) return LocalSlotId.Invalid;
            while (scope >= 0)
            {
                if (LocalSlotsByName.TryGetValue((scope, name), out var slot)) return slot;
                scope = (uint)scope < (uint)LocalScopes.Length ? LocalScopes[scope].ParentId : -1;
            }
            return LocalSlotId.Invalid;
        }

        public UpvalueSlotId ResolveUpvalue(string name)
        {
            foreach (var slot in UpvalueSlots)
                if (StringComparer.Ordinal.Equals(slot.Name, name)) return slot.Id;
            return UpvalueSlotId.Invalid;
        }

        // The binder allocates all parameter slots together, after a named lambda's self binding.
        public int FirstParameterSlot { get; set; }
        internal int NameReferenceCount { get; set; }
        public int ParameterCount { get; set; }
        public LocalScope[] LocalScopes { get; set; }
        public Dictionary<AstNode, int> LocalScopeByNode { get; set; }
        public UpvalueSlot[] UpvalueSlots { get; set; }
        public UpvalueSlot[] CapturedLocalSlots { get; set; }
        public FunctionId[] NestedFunctions { get; set; }
        public bool IsDirectCallCandidate { get; set; }
        // Populated only for a local initialized to a lambda whose every read is a dominated invocation.
        public List<FunctionCallExpression> LocalInvocationSites { get; set; }
        public Dictionary<FunctionCallExpression, FunctionPlan> DirectLambdaCalls { get; set; }
        public bool HasDefaultParameters { get; set; }
        public bool HasRestParameter => Declaration.Signature.HasRest;
        public bool IsReassigned { get; set; }
        public bool HasFixedModuleCall { get; set; }
        public Fallthrough BodyFallthrough { get; set; }
        public bool HasProtectedRegion { get; set; }
        public bool HasReturnInFinally { get; set; }
        public HashSet<Statement> LoopsWithFinallyTransfer { get; set; }
        public Dictionary<SwitchStatement, SwitchPlan> Switches { get; set; }
        public bool RequiresClosureObject { get; set; } = true;
        public bool CanCacheClosureObject { get; set; }
        public int ParentLocalScopeId { get; set; }
        public Dictionary<FunctionCallExpression, FunctionPlan>
            ImportedNativeCalls { get; }
        private Dictionary<GetPropertyExpression, InlineConstant> _constantProperties;
        public void SetConstantProperty(GetPropertyExpression property, InlineConstant value) =>
            (_constantProperties ??= new(ReferenceEqualityComparer.Instance))[property] = value;

        public bool TryGetConstantProperty(GetPropertyExpression property, out InlineConstant value)
        {
            value = default;
            return _constantProperties != null && _constantProperties.TryGetValue(property, out value);
        }

        public bool IsLambda => Declaration?.Flags == FunctionFlags.Lambda;
        public bool IsNativeDeclared => Declaration?.IsNative == true;
        public NativeEntry NativeEntry { get; set; }
        public MethodInfo NativeEntryMethod => NativeEntry?.Method;
        /// <summary>
        /// True when the native entry reads or writes the active module of the
        /// context it receives. Such an entry observes the caller module when it
        /// is invoked directly, so only its own module may call it that way.
        /// </summary>
        public bool NativeEntryUsesModuleState { get; set; }
        /// <summary>
        /// True once the native entry body has been emitted and its module usage
        /// is final. Before that the entry must be treated as module dependent.
        /// </summary>
        public bool NativeEntryModuleStateResolved { get; set; }
        public FunctionTypeDeclaration CallableType { get; set; }
        public ModuleDeclaration CallableTypeModule { get; set; }
        public bool HasCallableTypeConflict { get; set; }

    }

    internal sealed class ModulePlan
    {
        private readonly List<FunctionPlan> _functions;
        private readonly Dictionary<FunctionId, int> _functionIndices = new();
        private readonly Dictionary<string, SymbolId> _symbolsByName;
        private Dictionary<SymbolId, InlineConstant> _inlineConstants;
        private HashSet<string> _declaredOnlyNames;
        private Dictionary<FunctionId, Dictionary<int, ContextualParameterType?>>
            _contextualParameters;

        private Dictionary<SymbolId, ModulePlan> _importedModules;
        public SymbolTable Symbols { get; }

        public ModulePlan(CompileSession session, ModuleId id, ModuleDeclaration declaration)
        {
            Symbols = session.Symbols;
            Id = id;
            Declaration = declaration ?? throw new ArgumentNullException(nameof(declaration));
            _functions = new List<FunctionPlan>(Math.Max(4, declaration.Functions.Count));
            _symbolsByName = new Dictionary<string, SymbolId>(
                Math.Max(4, declaration.Imports.Count + declaration.Statements.Count + declaration.Functions.Count),
                StringComparer.Ordinal);
            Name = declaration.ModuleName;
            Source = declaration.Source;
            PathHash = Source.FullPath.GetHashCode();
            ModuleScope = ScopeId.Invalid;
            var initializer = new FunctionDeclaration(
                MemberAccess.Internal, null, null,
                BlockStatement.CreateView(declaration.Statements), FunctionFlags.General)
            {
                Parent = declaration
            };
            InitializerFunction = new FunctionPlan(
                FunctionId.Invalid, id, ScopeId.Invalid, initializer,
                FunctionVisibility.InternalOnly, isModuleFunction: false)
            {
                IsModuleInitializer = true
            };
        }

        public ModuleId Id { get; }
        public ModuleDeclaration Declaration { get; }
        internal ScriptModule LoadedModule { get; set; }
        public string Name { get; }
        public ScriptSourceReference Source { get; }
        public int PathHash { get; }
        public ScopeId ModuleScope { get; set; }
        public MethodInfo Initializer { get; set; }
        public FunctionPlan InitializerFunction { get; }
        public List<FunctionPlan> Functions => _functions;
        internal FunctionPlan CaptureOwner(FunctionId id) =>
            id.IsValid ? Functions[GetFunctionIndex(id)] : InitializerFunction;

        public int GetFunctionIndex(FunctionId function) =>
            _functionIndices.TryGetValue(function, out var index) ? index : -1;

        public void LinkImports(Dictionary<ModuleDeclaration, ModulePlan> modules)
        {
            foreach (var import in Declaration.Imports)
            {
                if (!import.Include && import.Name != null && import.Module != null &&
                    TryGetSymbol(import.Name.Value, out var symbol) && ReferenceEquals(Symbols[symbol].Declaration, import) &&
                    modules.TryGetValue(import.Module, out var imported))
                    (_importedModules ??= new())[symbol] = imported;
            }
        }

        public bool TryGetImportedModule(SymbolId alias, out ModulePlan imported)
        {
            imported = null;
            return _importedModules != null && _importedModules.TryGetValue(alias, out imported);
        }

        public bool TryGetExportedFunction(string name, out FunctionPlan function)
        {
            if (TryGetSymbol(name, out var symbol) && TryGetFunction(Symbols[symbol].Declaration, out var target) &&
                target.IsModuleFunction && target.Visibility == FunctionVisibility.Exported)
            {
                function = target;
                return true;
            }
            function = null;
            return false;
        }

        public void RecordContextualParameter(
            FunctionId function,
            int parameterIndex,
            ContextualParameterType parameterType)
        {
            if (!function.IsValid ||
                parameterIndex < 0 ||
                parameterType.Type == FlowValueType.None)
            {
                return;
            }
            _contextualParameters ??=
                new Dictionary<FunctionId,
                    Dictionary<int, ContextualParameterType?>>();
            if (!_contextualParameters.TryGetValue(
                    function,
                    out var parameters))
            {
                parameters =
                    new Dictionary<int, ContextualParameterType?>();
                _contextualParameters.Add(function, parameters);
            }
            if (!parameters.TryGetValue(parameterIndex, out var existing) ||
                existing.HasValue &&
                existing.Value.Equals(parameterType))
            {
                parameters[parameterIndex] = parameterType;
            }
            else
            {
                // Conflicting callback contracts cannot be specialized safely.
                parameters[parameterIndex] = null;
            }
        }

        public IReadOnlyDictionary<int, ContextualParameterType?>
            GetContextualParameters(FunctionId function)
        {
            return _contextualParameters != null &&
                _contextualParameters.TryGetValue(function, out var parameters)
                    ? parameters
                    : null;
        }
        public bool HasInlineConstants => _inlineConstants != null && _inlineConstants.Count != 0;

        public bool TryDeclareSymbol(string name, SymbolId symbol)
        {
            return _symbolsByName.TryAdd(name, symbol);
        }

        public bool TryGetSymbol(string name, out SymbolId symbol)
        {
            return _symbolsByName.TryGetValue(name, out symbol);
        }

        public void MarkDeclaredOnly(string name)
        {
            _declaredOnlyNames ??= new HashSet<string>(StringComparer.Ordinal);
            _declaredOnlyNames.Add(name);
        }

        public bool IsDeclaredOnly(string name)
        {
            return !string.IsNullOrEmpty(name) &&
                _declaredOnlyNames != null &&
                _declaredOnlyNames.Contains(name);
        }

        public void SetInlineConstant(
            SymbolId symbol,
            ScriptDatum value,
            NumericLiteralSuffix numericHint = NumericLiteralSuffix.None)
        {
            _inlineConstants ??= new Dictionary<SymbolId, InlineConstant>();
            _inlineConstants[symbol] = new InlineConstant(value, numericHint);
        }

        public bool TryGetInlineConstant(SymbolId symbol, out ScriptDatum value)
        {
            if (TryGetInlineConstantInfo(symbol, out var constant))
            {
                value = constant.Value;
                return true;
            }

            value = default;
            return false;
        }

        public bool TryGetInlineConstantInfo(
            SymbolId symbol,
            out InlineConstant constant)
        {
            if (_inlineConstants != null)
            {
                return _inlineConstants.TryGetValue(symbol, out constant);
            }

            constant = default;
            return false;
        }

        private readonly Dictionary<FunctionDeclaration, FunctionPlan> _functionsByDeclaration = new(ReferenceEqualityComparer.Instance);

        public bool TryGetFunction(AstNode declaration, out FunctionPlan function)
        {
            if (declaration is FunctionDeclaration declared)
                return _functionsByDeclaration.TryGetValue(declared, out function);
            function = null;
            return false;
        }

        public void AddFunction(FunctionPlan function)
        {
            if (!function.Module.Equals(Id))
            {
                throw new ArgumentException("Function belongs to a different module.", nameof(function));
            }
            _functionIndices.Add(function.Id, _functions.Count);
            function.ModuleIndex = _functions.Count;
            _functions.Add(function);
            if (function.Declaration != null) _functionsByDeclaration.Add(function.Declaration, function);
        }
    }

    internal sealed class CompileBlockPlan
    {
        public CompileBlockPlan(BlockStatement body, IReadOnlyList<string> parameters, string sourceName)
        {
            Body = body ?? throw new ArgumentNullException(nameof(body));
            Parameters = parameters ?? Array.Empty<string>();
            SourceName = sourceName;
        }

        public BlockStatement Body { get; }
        public IReadOnlyList<string> Parameters { get; }
        public string SourceName { get; }
        public CompileSession Session { get; set; }
        public ModulePlan Module { get; set; }
        public FunctionPlan Function { get; set; }
    }
}
