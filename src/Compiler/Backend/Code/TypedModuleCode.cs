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
        [Flags]
        private enum Work : byte { None = 0, Generic = 1, Direct = 2, Arguments = 4 }

        private readonly ModulePlan _module;
        private readonly TypedFunctionCode[] _generic;
        private readonly TypedFunctionCode[] _direct;
        private readonly DirectParameterType[][] _directParameters;

        private TypedModuleCode(
            ModulePlan module,
            TypedFunctionCode[] generic,
            TypedFunctionCode[] direct,
            DirectParameterType[][] directParameters,
            TypedFunctionCode initializer,
            IReadOnlyDictionary<FunctionId, FlowValueType> universalReturns)
        {
            for (var i = 0; i < generic.Length; i++)
                generic[i] ??= direct[i].ForDatumEntry(universalReturns[module.Functions[i].Id]);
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

        internal void ApplyPredictions(TypedFunctionCode[] predictions, TypedFunctionCode initializer)
        {
            if (initializer != null)
                Initializer.Prediction = initializer.GetPredictionDifferences(Initializer, null);
            for (var i = 0; i < _module.Functions.Count; i++)
            {
                var function = _module.Functions[i];
                var generic = _generic[i];
                var direct = ReferenceEquals(_direct[i], generic) ? null : _direct[i];
                var predicted = predictions?[function.Id.Value];
                var facts = predicted != null && !ReferenceEquals(predicted, generic)
                    ? predicted.GetPredictionDifferences(generic, direct)
                    : new TypedFunctionCode.PredictionFacts(generic.ReturnType, null, null);
                facts = generic.WithBindingPredictions(facts, _module, Initializer);
                generic.Prediction = facts;
                if (direct != null) direct.Prediction = facts;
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
            var universalReturns = new Dictionary<FunctionId, FlowValueType>(size);
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var function = module.Functions[i];
                var binding = bindings[function.Id.Value];
                // None is the bottom value for the direct specialization lattice.
                // Starting at Dynamic would permanently poison recursive return
                // inference (Number | Dynamic == Dynamic), preventing an otherwise
                // pure numeric recursive graph from ever reaching the double ABI.
                if (function.IsDirectCallCandidate) returns[function.Id] = FlowValueType.None;
                // Native datum entries only check arguments and forward to the
                // direct body. Its declared return is available before inference.
                // Captures and scalar lambdas still need the initial generic facts.
                if (function.IsNativeDeclared && function.IsDirectCallCandidate &&
                    function.CapturedLocalSlots.Length == 0 && function.DirectLambdaCalls == null)
                {
                    var contract = TypeReferenceFacts.GetFlowType(module.Declaration, function.Declaration.ReturnType, hostExports);
                    if (contract != FlowValueType.None)
                    {
                        universalReturns[function.Id] = contract;
                        continue;
                    }
                }
                generic[function.ModuleIndex] = TypedFunctionBuilder.Analyze(
                    binding,
                    hostExports,
                    directReturnTypes: returns,
                    directParameterTypes: directParameters);
                universalReturns[function.Id] = generic[function.ModuleIndex].ReturnType;
            }

            var capturedCells = callableReturns.GetCapturedCells(module);
            var upvalueTypes = new Dictionary<FunctionId, FlowValueType[]>();
            capturedCells.Update(generic, upvalueTypes, module);
            var initializer = TypedFunctionBuilder.Analyze(
                initializerBinding, hostExports, directReturnTypes: returns,
                directParameterTypes: directParameters, universalReturnTypes: universalReturns);
            if (!initializerBinding.HasDirectFunctionReference && CanAnalyzeIndependently(module, bindings))
            {
                AnalyzeIndependentFunctions(
                    module,
                    hostExports,
                    bindings,
                    direct,
                    directParameters,
                    universalReturns,
                    upvalueTypes);
                return new TypedModuleCode(module, generic, direct, directParameters, initializer, universalReturns);
            }

            // Return and signature changes flow to callers. Lambda argument evidence
            // flows in the other direction, even if the caller's return did not change.
            // The module initializer occupies the last slot and has no direct entry.
            var callers = new List<int>[size];
            List<int>[] observers = null;
            ParameterEvidence[] evidence = null;
            var queue = new Queue<int>(size + 1);
            var pending = new Work[size + 1];
            var proposals = new DirectParameterType[size][];

            void Schedule(int index, Work work)
            {
                if (pending[index] == Work.None) queue.Enqueue(index);
                pending[index] |= work;
            }

            for (var index = 0; index <= size; index++)
            {
                var binding = index == size ? initializerBinding : bindings[module.Functions[index].Id.Value];
                if (!binding.HasDirectFunctionReference) continue;
                for (var i = 0; i < binding.Calls.Count; i++)
                {
                    var call = binding.Calls[i];
                    if (!binding.TryGetCallee(call, out var id, out _)) continue;
                    var target = bindings[id.Value];
                    var callee = target.Function.ModuleIndex;
                    var dependents = callers[callee] ??= new();
                    if (dependents.Count == 0 || dependents[^1] != index) dependents.Add(index);
                    // Spread can use a universal return but gives no positional evidence.
                    if (call.HasSpread || i < binding.BodyCallStart || target.Parameters?.NeedsEvidence != true) continue;
                    evidence ??= new ParameterEvidence[size];
                    observers ??= new List<int>[size + 1];
                    var observed = evidence[callee] ??= new ParameterEvidence(target);
                    if (observed.AddSite(index, call)) (observers[index] ??= new()).Add(callee);
                }
            }

            for (var index = size - 1; index >= 0; index--)
            {
                var function = module.Functions[index];
                if (function.IsDirectCallCandidate) Schedule(index, Work.Direct);
                if (bindings[function.Id.Value].HasUpvalueReference) Schedule(index, Work.Generic);
            }

            void InvalidateClosure(FunctionId id) =>
                Schedule(module.GetFunctionIndex(id), Work.Generic | Work.Direct);

            // Bound total work for oscillating recursive graphs, not the depth of a call chain.
            var remaining = 32L * (size + 1);
            Action<FunctionId> onCellChanged = InvalidateClosure;
            do
            {
                while (queue.TryDequeue(out var index))
                {
                    if (--remaining < 0) break;
                    var work = pending[index];
                    pending[index] = Work.None;
                    var binding = index == size ? initializerBinding : bindings[module.Functions[index].Id.Value];
                    var function = binding.Function;
                    var changed = false;
                    if (index < size && function.IsDirectCallCandidate && (work & (Work.Direct | Work.Arguments)) != 0)
                    {
                        var observed = evidence?[index];
                        observed?.Refresh(generic, direct, initializer);
                        var proposal = NormalizeParameterTypes(binding, observed, directParameters, proposals[index]);
                        if ((work & Work.Direct) == 0 && ReferenceEquals(proposal, proposals[index])) continue;
                        proposals[index] = proposal;
                        var previous = directParameters[index];
                        directParameters[index] = proposal;
                        direct[index] = AnalyzeDirect(binding, hostExports, directParameters, returns, universalReturns, upvalueTypes);
                        var result = direct[index].ReturnType;
                        changed = !SameTypes(previous, directParameters[index]) || returns[function.Id] != result;
                        returns[function.Id] = result;
                    }
                    if ((work & Work.Generic) != 0 && (index == size || generic[index] != null))
                    {
                        var code = TypedFunctionBuilder.Analyze(binding, hostExports,
                            directReturnTypes: returns, directParameterTypes: directParameters,
                            universalReturnTypes: universalReturns, upvalueTypes: upvalueTypes);
                        if (index == size) initializer = code;
                        else
                        {
                            generic[index] = code;
                            changed |= universalReturns[function.Id] != code.ReturnType;
                            universalReturns[function.Id] = code.ReturnType;
                        }
                    }
                    if (changed && callers[index] is { } dependents)
                        foreach (var caller in dependents) Schedule(caller, Work.Generic | Work.Direct);
                    if (observers?[index] is { } targets)
                        foreach (var target in targets) Schedule(target, Work.Arguments);
                }
            }
            while (remaining >= 0 && capturedCells.Update(generic, upvalueTypes, module, onCellChanged));

            if (remaining < 0)
            {
                // An unstable signature cannot justify a conversion, including in a caller.
                // Discard all inferred contracts and keep only the declared boundaries.
                for (var i = 0; i < size; i++)
                {
                    var function = module.Functions[i];
                    if (!function.IsDirectCallCandidate) continue;
                    var binding = bindings[function.Id.Value];
                    var parameters = new DirectParameterType[function.ParameterCount];
                    for (var j = 0; j < parameters.Length; j++)
                    {
                        var type = binding.Parameters.DeclaredType(j);
                        parameters[j] = new DirectParameterType(type == FlowValueType.None ? FlowValueType.Dynamic : type);
                    }
                    directParameters[i] = parameters;
                }
                initializer = TypedFunctionBuilder.Analyze(initializerBinding, hostExports);
                for (var i = 0; i < size; i++)
                {
                    var binding = bindings[module.Functions[i].Id.Value];
                    generic[i] = TypedFunctionBuilder.Analyze(binding, hostExports);
                    if (binding.Function.IsDirectCallCandidate)
                        direct[i] = TypedFunctionBuilder.Analyze(binding, hostExports, directParameters[i]);
                }
            }

            return new TypedModuleCode(module, generic, direct, directParameters, initializer, universalReturns);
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
                    demand == NativeCoercionKind.Int32Bitwise
                        ? DirectParameterType.FromCoercion(demand)
                        : new DirectParameterType(checkedType);
            }
            if (function.CallableType != null) return new DirectParameterType(FlowValueType.Dynamic);
            // The datum shell must accept unseen values. A sampled argument cannot
            // justify a native ABI, especially for bitwise operators with null,
            // non-number or exact 64-bit semantics.
            if (function.IsNativeDeclared)
                return demand is NativeCoercionKind.ArithmeticNumber or NativeCoercionKind.Boolean
                    ? DirectParameterType.FromCoercion(demand)
                    : new DirectParameterType(FlowValueType.Dynamic);
            var type = observed != null
                ? observed.Types[parameterIndex]
                : FlowValueType.None;
            var sawNonNative = observed != null &&
                observed.SawNonNative[parameterIndex];
            var exact = new DirectParameterType(type);
            if ((!FlowValueTypeFacts.IsNativeDirectParameter(exact) || sawNonNative) &&
                demand is NativeCoercionKind.ArithmeticNumber or NativeCoercionKind.Boolean)
            {
                return DirectParameterType.FromCoercion(demand);
            }
            if (FlowValueTypeFacts.IsNumberCompatible(type) &&
                demand == NativeCoercionKind.Int32Bitwise)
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
            private readonly List<(int Caller, FunctionCallExpression Call)> _sites = new();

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

            public bool AddSite(int caller, FunctionCallExpression call)
            {
                var first = _sites.Count == 0 || _sites[^1].Caller != caller;
                _sites.Add((caller, call));
                return first;
            }

            public void Refresh(TypedFunctionCode[] generic, TypedFunctionCode[] direct, TypedFunctionCode initializer)
            {
                Array.Clear(Types);
                Array.Clear(NativeConflict);
                Array.Clear(SawNonNative);
                foreach (var (caller, call) in _sites)
                {
                    if (caller == generic.Length) AddEvidence(call, initializer);
                    else
                    {
                        if (generic[caller] != null) AddEvidence(call, generic[caller]);
                        if (direct[caller] is { } entry && !ReferenceEquals(entry, generic[caller]))
                            AddEvidence(call, entry);
                    }
                }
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
