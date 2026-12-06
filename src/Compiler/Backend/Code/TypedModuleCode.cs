using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Code
{
    internal sealed class TypedModuleCode
    {
        private readonly ModulePlan _module;
        private readonly TypedFunctionCode[] _generic;
        private readonly TypedFunctionCode[] _direct;
        private readonly DirectParameterType[][] _directParameters;

        private TypedModuleCode(
            ModulePlan module,
            TypedFunctionCode[] generic,
            TypedFunctionCode[] direct,
            DirectParameterType[][] directParameters,
            TypedFunctionCode initializer)
        {
            _module = module;
            Initializer = initializer;
            _generic = generic;
            _direct = direct;
            _directParameters = directParameters;
        }

        public TypedFunctionCode Initializer { get; }

        public static TypedModuleCode Build(ModulePlan module)
        {
            return Build(
                module,
                new HostExportCatalog(Array.Empty<Type>()));
        }

        public static TypedModuleCode Build(
            ModulePlan module,
            HostExportCatalog hostExports,
            CallableReturnPredictions callableReturns = null)
        {
            ArgumentNullException.ThrowIfNull(module);
            ArgumentNullException.ThrowIfNull(hostExports);
            return (callableReturns ?? CallableReturnPredictions.Build(new[] { module }, hostExports)).GetModuleCode(module);
        }

        internal void ApplyPredictions(CallableReturnPredictions predictions)
        {
            predictions.Apply(_module, _generic, _direct, Initializer);
            for (var i = 0; i < _module.Functions.Count; i++)
            {
                var function = _module.Functions[i];
                var parameters = _module.GetContextualParameters(function.Id);
                if (parameters == null)
                {
                    continue;
                }
                _generic[function.ModuleIndex]
                    .ApplyContextualParameterPredictions(parameters);
                _direct[function.ModuleIndex]?
                    .ApplyContextualParameterPredictions(parameters);
            }
        }

        internal static TypedModuleCode Analyze(
            ModulePlan module, HostExportCatalog hostExports, CallableReturnPredictions callableReturns)
        {
            ArgumentNullException.ThrowIfNull(module);
            ArgumentNullException.ThrowIfNull(hostExports);
            var size = module.Functions.Count;
            var generic = new TypedFunctionCode[size];
            var direct = new TypedFunctionCode[size];
            var directParameters = new DirectParameterType[size][];
            var bindings = callableReturns.Bindings;
            var initializerBinding = callableReturns.GetInitializerBinding(module);
            var returns = new Dictionary<FunctionId, FlowValueType>();
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                var binding = bindings[function.Id.Value];
                // None is the bottom value for the direct specialization lattice.
                // Starting at Dynamic would permanently poison recursive return
                // inference (Number | Dynamic == Dynamic), preventing an otherwise
                // pure numeric recursive graph from ever reaching the double ABI.
                if (function.IsDirectCallCandidate) returns[function.Id] = FlowValueType.None;
                generic[function.ModuleIndex] = TypedFunctionBuilder.Analyze(
                    binding,
                    hostExports,
                    directReturnTypes: returns,
                    directParameterTypes: directParameters);
            }
            var universalReturns = new Dictionary<FunctionId, FlowValueType>();
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                universalReturns[function.Id] = generic[function.ModuleIndex].ReturnType;
            }

            var capturedCells = callableReturns.GetCapturedCells(module);
            var upvalueTypes = capturedCells.Analyze(generic, module);
            var initializer = TypedFunctionBuilder.Analyze(
                initializerBinding, hostExports, directReturnTypes: returns,
                directParameterTypes: directParameters, universalReturnTypes: universalReturns);
            if (!initializerBinding.HasDirectFunctionReference && CanAnalyzeIndependently(module, bindings))
            {
                AnalyzeIndependentFunctions(
                    module,
                    hostExports,
                    bindings,
                    generic,
                    direct,
                    directParameters,
                    universalReturns,
                    upvalueTypes);
                return new TypedModuleCode(module, generic, direct, directParameters, initializer);
            }

            var converged = false;
            var passLimit = Math.Min(64, Math.Max(6, module.Functions.Count + 2));
            var evidence = IndexEvidenceSites(module, bindings, initializerBinding);
            var previousParameters = new DirectParameterType[size][];
            var proposals = new DirectParameterType[size][];
            var callers = new List<int>[size];
            var genericDirty = new bool[size + 1];
            var directDirty = new bool[size + 1];
            for (var index = 0; index <= size; index++)
            {
                var binding = index == size ? initializerBinding : bindings[module.Functions[index].Id.Value];
                genericDirty[index] = binding.HasDirectFunctionReference || binding.HasUpvalueReference;
                foreach (var name in binding.Names.Values)
                {
                    if (!name.DirectFunction.IsValid) continue;
                    var callee = module.GetFunctionIndex(name.DirectFunction);
                    if (callee >= 0) AddCaller(callee, index);
                }
                if (binding.Function.DirectLambdaCalls is { } lambdaCalls)
                    foreach (var lambda in lambdaCalls.Values) AddCaller(lambda.ModuleIndex, index);
            }

            void AddCaller(int callee, int index)
            {
                var dependents = callers[callee] ??= new();
                if (dependents.Count == 0 || dependents[^1] != index) dependents.Add(index);
            }

            for (var pass = 0; pass < passLimit; pass++)
            {
                // Read the previous round's parameter contracts even when the callee occurs first.
                foreach (var observed in evidence) observed?.Refresh(generic, direct, initializer);
                Array.Copy(directParameters, previousParameters, size);
                var nextReturns = new Dictionary<FunctionId, FlowValueType>(returns.Count);
                var changed = false;

                foreach (var function in module.Functions)
                {
                    if (!function.IsDirectCallCandidate) continue;
                    var index = function.ModuleIndex;
                    var binding = bindings[function.Id.Value];
                    var proposal = NormalizeParameterTypes(binding, evidence[index], previousParameters, proposals[index]);
                    var code = direct[index];
                    if (code == null || directDirty[index] || !ReferenceEquals(proposal, proposals[index]))
                    {
                        proposals[index] = proposal;
                        directParameters[index] = proposal;
                        code = direct[index] = AnalyzeDirect(binding, hostExports,
                            directParameters, returns, universalReturns, upvalueTypes);
                        if (!SameTypes(previousParameters[index], directParameters[index]))
                        {
                            InvalidateCallers(index, callers, genericDirty, directDirty);
                            changed = true;
                        }
                        directDirty[index] = false;
                    }
                    nextReturns[function.Id] = code.ReturnType;
                    if (!returns.TryGetValue(function.Id, out var oldReturn) || oldReturn != code.ReturnType)
                    {
                        changed = true;
                    }
                }

                foreach (var pair in nextReturns)
                    if (!returns.TryGetValue(pair.Key, out var previous) || previous != pair.Value)
                        InvalidateCallers(module.GetFunctionIndex(pair.Key), callers, genericDirty, directDirty);
                returns = nextReturns;
                var nextUniversalReturns =
                    new Dictionary<FunctionId, FlowValueType>(universalReturns.Count);
                for (var i = 0; i < module.Functions.Count; i++)
                {
                    var function = module.Functions[i];
                    if (genericDirty[function.ModuleIndex])
                    {
                        generic[function.ModuleIndex] = TypedFunctionBuilder.Analyze(
                            bindings[function.Id.Value],
                            hostExports,
                            directReturnTypes: returns,
                            directParameterTypes: directParameters,
                            universalReturnTypes: universalReturns,
                            upvalueTypes: upvalueTypes);
                        genericDirty[function.ModuleIndex] = false;
                    }
                    var universalReturn = generic[function.ModuleIndex].ReturnType;
                    nextUniversalReturns[function.Id] = universalReturn;
                    if (!universalReturns.TryGetValue(function.Id, out var oldUniversal) ||
                        oldUniversal != universalReturn)
                    {
                        changed = true;
                    }
                }
                foreach (var pair in nextUniversalReturns)
                    if (!universalReturns.TryGetValue(pair.Key, out var previous) || previous != pair.Value)
                        InvalidateCallers(module.GetFunctionIndex(pair.Key), callers, genericDirty, directDirty);
                universalReturns = nextUniversalReturns;
                if (genericDirty[size])
                {
                    initializer = TypedFunctionBuilder.Analyze(
                        initializerBinding, hostExports, directReturnTypes: returns,
                        directParameterTypes: directParameters, universalReturnTypes: universalReturns);
                    genericDirty[size] = false;
                }

                // A closure cell is typed from the declaring function's freshly
                // rebuilt code, so the fact only reaches the closure body on the
                // next pass.
                var nextUpvalueTypes = capturedCells.Analyze(generic, module);
                if (!CapturedCellTypes.SameTypes(upvalueTypes, nextUpvalueTypes))
                {
                    changed = true;
                    foreach (var pair in nextUpvalueTypes)
                    {
                        upvalueTypes.TryGetValue(pair.Key, out var previous);
                        if (!CapturedCellTypes.SameTypes(previous, pair.Value))
                        {
                            var index = module.GetFunctionIndex(pair.Key);
                            genericDirty[index] = directDirty[index] = true;
                        }
                    }
                }
                upvalueTypes = nextUpvalueTypes;

                if (!changed && pass > 0)
                {
                    // A rebuilt caller can change an argument without changing its own return type.
                    // Check those last observations against the proposals consumed by this pass.
                    foreach (var function in module.Functions)
                    {
                        var index = function.ModuleIndex;
                        if (evidence[index]?.Refresh(generic, direct, initializer) != true) continue;
                        var next = NormalizeParameterTypes(bindings[function.Id.Value], evidence[index], directParameters, proposals[index]);
                        if (!ReferenceEquals(next, proposals[index])) changed = true;
                    }
                    if (!changed)
                    {
                        converged = true;
                        break;
                    }
                }
            }

            if (!converged)
            {
                // Never let an optimistic bottom value escape into emission. A very
                // deep or unstable graph may lose native specialization here, but its
                // generic code remains semantically correct.
                var conservativeReturns = new Dictionary<FunctionId, FlowValueType>(returns.Count);
                for (var i = 0; i < module.Functions.Count; i++)
                {
                    conservativeReturns[module.Functions[i].Id] = FlowValueType.Dynamic;
                }

                initializer = TypedFunctionBuilder.Analyze(
                    initializerBinding, hostExports, directReturnTypes: conservativeReturns,
                    directParameterTypes: directParameters, universalReturnTypes: universalReturns);
                for (var i = 0; i < module.Functions.Count; i++)
                {
                    var function = module.Functions[i];
                    direct[function.ModuleIndex] = function.IsDirectCallCandidate ? TypedFunctionBuilder.Analyze(
                        bindings[function.Id.Value],
                        hostExports,
                        directParameters[function.ModuleIndex],
                        conservativeReturns,
                        directParameters,
                        universalReturns,
                        upvalueTypes) : null;
                    generic[function.ModuleIndex] = TypedFunctionBuilder.Analyze(
                        bindings[function.Id.Value],
                        hostExports,
                        directReturnTypes: conservativeReturns,
                        directParameterTypes: directParameters,
                        universalReturnTypes: universalReturns,
                        upvalueTypes: upvalueTypes);
                }
            }

            return new TypedModuleCode(module, generic, direct, directParameters, initializer);
        }

        private static void InvalidateCallers(int callee, List<int>[] callers, bool[] genericDirty, bool[] directDirty)
        {
            if (callers[callee] == null) return;
            foreach (var caller in callers[callee]) genericDirty[caller] = directDirty[caller] = true;
        }

        private static bool CanAnalyzeIndependently(
            ModulePlan module,
            TypedFunctionBuilder.FunctionBinding[] bindings)
        {
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var binding = bindings[module.Functions[i].Id.Value];
                if (binding.HasDirectFunctionReference ||
                    binding.HasUpvalueReference)
                {
                    return false;
                }
            }
            return true;
        }

        private static void AnalyzeIndependentFunctions(
            ModulePlan module,
            HostExportCatalog hostExports,
            TypedFunctionBuilder.FunctionBinding[] bindings,
            TypedFunctionCode[] generic,
            TypedFunctionCode[] direct,
            DirectParameterType[][] directParameters,
            IReadOnlyDictionary<FunctionId, FlowValueType> universalReturns,
            IReadOnlyDictionary<FunctionId, FlowValueType[]> upvalueTypes)
        {
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                if (!function.IsDirectCallCandidate) continue;
                var parameterTypes = NormalizeParameterTypes(
                    bindings[function.Id.Value], null, directParameters);
                directParameters[function.ModuleIndex] = parameterTypes;
                direct[function.ModuleIndex] = AnalyzeDirect(bindings[function.Id.Value], hostExports,
                    directParameters, universalReturns, universalReturns, upvalueTypes);
            }
        }

        private static TypedFunctionCode AnalyzeDirect(TypedFunctionBuilder.FunctionBinding binding,
            HostExportCatalog hostExports, DirectParameterType[][] directParameters,
            IReadOnlyDictionary<FunctionId, FlowValueType> returns,
            IReadOnlyDictionary<FunctionId, FlowValueType> universalReturns,
            IReadOnlyDictionary<FunctionId, FlowValueType[]> upvalueTypes)
        {
            var index = binding.Function.ModuleIndex;
            var parameters = directParameters[index];
            var code = TypedFunctionBuilder.Analyze(binding, hostExports, parameters,
                returns, directParameters, universalReturns, upvalueTypes);
            var validated = ValidateParameterTypes(binding.Function, code, parameters);
            if (SameTypes(parameters, validated)) return code;
            directParameters[index] = validated;
            return TypedFunctionBuilder.Analyze(binding, hostExports, validated,
                returns, directParameters, universalReturns, upvalueTypes);
        }

        private static bool SameTypes(
            DirectParameterType[] left,
            DirectParameterType[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length) return false;
            for (var i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
        }

        public TypedFunctionCode GetGeneric(FunctionId function) =>
            _module.GetFunctionIndex(function) is var index && index >= 0 ? _generic[index] : null;

        public TypedFunctionCode GetDirect(FunctionId function) =>
            _module.GetFunctionIndex(function) is var index && index >= 0 ? _direct[index] : null;

        public DirectParameterType[] GetDirectParameters(FunctionId function) =>
            _module.GetFunctionIndex(function) is var index && index >= 0 ? _directParameters[index] : null;

        private static ParameterEvidence[] IndexEvidenceSites(ModulePlan module,
            TypedFunctionBuilder.FunctionBinding[] bindings, TypedFunctionBuilder.FunctionBinding initializer)
        {
            var result = new ParameterEvidence[module.Functions.Count];
            for (var caller = 0; caller <= module.Functions.Count; caller++)
            {
                var binding = caller == module.Functions.Count ? initializer : bindings[module.Functions[caller].Id.Value];
                if (!binding.HasDirectFunctionReference) continue;
                for (var i = binding.BodyCallStart; i < binding.Calls.Count; i++)
                {
                    var call = binding.Calls[i];
                    if (!binding.TryGetDirectCallee(call, out var id, out _)) continue;
                    var callee = bindings[id.Value];
                    if (callee.Parameters?.NeedsEvidence != true) continue;
                    var observed = result[callee.Function.ModuleIndex] ??= new ParameterEvidence(callee);
                    observed.AddSite(caller, call);
                }
            }
            return result;
        }

        private static DirectParameterType[] NormalizeParameterTypes(
            TypedFunctionBuilder.FunctionBinding binding, ParameterEvidence observed,
            DirectParameterType[][] previousParameters, DirectParameterType[] previousProposal = null)
        {
            var function = binding.Function;
            if (function.ParameterCount == 0) return Array.Empty<DirectParameterType>();
            var parameters = binding.Parameters;
            var demands = parameters.GetDemands(previousParameters);
            var result = previousProposal ?? new DirectParameterType[function.ParameterCount];
            for (var parameterIndex = 0; parameterIndex < result.Length; parameterIndex++)
            {
                var demand = demands?[parameterIndex] ?? NativeCoercionKind.None;
                var parameter = NormalizeParameter(function, parameters.DeclaredType(parameterIndex), demand, observed, parameterIndex);
                if (result[parameterIndex] == parameter) continue;
                if (ReferenceEquals(result, previousProposal)) result = (DirectParameterType[])previousProposal.Clone();
                result[parameterIndex] = parameter;
            }
            return result;
        }

        private static DirectParameterType NormalizeParameter(FunctionPlan function, FlowValueType checkedType,
            NativeCoercionKind demand, ParameterEvidence observed, int parameterIndex)
        {
            if (checkedType != FlowValueType.None)
            {
                return function.CallableType == null &&
                    checkedType == FlowValueType.Number &&
                    demand is NativeCoercionKind.Int32Bitwise or NativeCoercionKind.Int32Shift
                        ? DirectParameterType.FromCoercion(demand)
                        : new DirectParameterType(checkedType);
            }
            if (function.CallableType != null) return new DirectParameterType(FlowValueType.Dynamic);
            var type = observed != null
                ? observed.Types[parameterIndex]
                : FlowValueType.None;
            // A native declaration exposes its datum shell to unobserved callers.
            // Call-site samples cannot turn an unannotated parameter into a contract.
            if (function.IsNativeDeclared && demand == NativeCoercionKind.None)
                type = FlowValueType.Dynamic;
            var sawNonNative = observed != null &&
                observed.SawNonNative[parameterIndex];
            var exact = new DirectParameterType(type);
            if ((!FlowValueTypeFacts.IsNativeDirectParameter(exact) || sawNonNative) &&
                demand is NativeCoercionKind.ArithmeticNumber or NativeCoercionKind.Boolean)
            {
                return DirectParameterType.FromCoercion(demand);
            }
            if (FlowValueTypeFacts.IsNumberCompatible(type) &&
                demand is NativeCoercionKind.Int32Bitwise or NativeCoercionKind.Int32Shift)
            {
                return DirectParameterType.FromCoercion(demand);
            }
            return FlowValueTypeFacts.IsNativeDirectParameter(exact)
                ? exact
                : new DirectParameterType(FlowValueType.Dynamic);
        }

        private static DirectParameterType[] ValidateParameterTypes(
            FunctionPlan function,
            TypedFunctionCode code,
            DirectParameterType[] parameterTypes)
        {
            if (parameterTypes == null || parameterTypes.Length == 0 || code == null)
            {
                return parameterTypes ?? Array.Empty<DirectParameterType>();
            }

            DirectParameterType[] result = null;
            for (var parameterIndex = 0; parameterIndex < function.ParameterCount; parameterIndex++)
            {
                var i = function.FirstParameterSlot + parameterIndex;
                var parameterType = parameterTypes[parameterIndex];
                if (FlowValueTypeFacts.IsNativeDirectParameter(parameterType) &&
                    code.LocalTypes[i] != FlowValueTypeFacts.GetDirectLocalType(parameterType))
                {
                    result ??= (DirectParameterType[])parameterTypes.Clone();
                    result[parameterIndex] =
                        code.LocalTypes[i] == FlowValueType.Number &&
                        (parameterType.IsInt32Coercion ||
                            FlowValueTypeFacts.IsNumberCompatible(parameterType.Type))
                            ? new DirectParameterType(FlowValueType.Number)
                            : new DirectParameterType(FlowValueType.Dynamic);
                }
            }
            return result ?? parameterTypes;
        }

        private sealed class ParameterEvidence
        {
            private readonly DirectParameterInference _parameters;
            private readonly List<CallerSites> _callers = new();

            private sealed class CallerSites(int index)
            {
                public readonly int Index = index;
                public readonly List<FunctionCallExpression> Calls = new();
                public TypedFunctionCode Generic, Direct;
            }

            public ParameterEvidence(TypedFunctionBuilder.FunctionBinding binding)
            {
                _parameters = binding.Parameters;
                var count = binding.Function.ParameterCount;
                Types = new FlowValueType[count];
                NativeConflict = new bool[count];
                SawNonNative = new bool[count];
            }

            public FlowValueType[] Types { get; }
            public bool[] NativeConflict { get; }
            public bool[] SawNonNative { get; }

            public void AddSite(int caller, FunctionCallExpression call)
            {
                if (_callers.Count == 0 || _callers[^1].Index != caller)
                    _callers.Add(new CallerSites(caller));
                _callers[^1].Calls.Add(call);
            }

            public bool Refresh(TypedFunctionCode[] generic, TypedFunctionCode[] direct, TypedFunctionCode initializer)
            {
                var changed = false;
                foreach (var caller in _callers)
                {
                    var isInitializer = caller.Index == generic.Length;
                    var genericCode = isInitializer ? initializer : generic[caller.Index];
                    var directCode = isInitializer ? null : direct[caller.Index];
                    changed |= !ReferenceEquals(caller.Generic, genericCode) || !ReferenceEquals(caller.Direct, directCode);
                    caller.Generic = genericCode;
                    caller.Direct = directCode;
                }
                if (!changed) return false;

                // Replace all evidence for this callee, preserving caller and generic/direct order.
                Array.Clear(Types);
                Array.Clear(NativeConflict);
                Array.Clear(SawNonNative);
                foreach (var caller in _callers)
                {
                    foreach (var call in caller.Calls) AddEvidence(call, caller.Generic);
                    if (caller.Direct != null && !ReferenceEquals(caller.Direct, caller.Generic))
                        foreach (var call in caller.Calls) AddEvidence(call, caller.Direct);
                }
                return true;
            }

            private void AddEvidence(FunctionCallExpression call, TypedFunctionCode code)
            {
                for (var i = 0; i < Types.Length; i++)
                {
                    if (_parameters.DeclaredType(i) != FlowValueType.None) continue;
                    var argumentType = i < call.Arguments.Count
                        ? code.GetExpressionType(call.Arguments[i])
                        : FlowValueType.Null;
                    // Native parameters are optional specializations; incompatible
                    // call sites continue through the generic adapter. Exact evidence
                    // is therefore allowed to replace an earlier dynamic graph pass.
                    // Two different exact native kinds, however, disable specialization
                    // deterministically instead of depending on visitation order.
                    if (FlowValueTypeFacts.IsNativeDirectParameter(
                        new DirectParameterType(argumentType)))
                    {
                        if (NativeConflict[i]) continue;
                        var current = Types[i];
                        if (FlowValueTypeFacts.IsNativeDirectParameter(
                                new DirectParameterType(current)) &&
                            current != argumentType)
                        {
                            if (FlowValueTypeFacts.IsNumberCompatible(current) &&
                                FlowValueTypeFacts.IsNumberCompatible(argumentType))
                            {
                                Types[i] = FlowValueTypeFacts.Merge(
                                    current,
                                    argumentType);
                            }
                            else
                            {
                                NativeConflict[i] = true;
                                Types[i] = FlowValueType.Dynamic;
                            }
                        }
                        else
                        {
                            Types[i] = argumentType;
                        }
                    }
                    else if (!FlowValueTypeFacts.IsNativeDirectParameter(
                            new DirectParameterType(Types[i])) &&
                        !NativeConflict[i])
                    {
                        SawNonNative[i] = true;
                        Types[i] |= argumentType;
                    }
                    else
                    {
                        SawNonNative[i] = true;
                    }
                }
            }
        }
    }
}
