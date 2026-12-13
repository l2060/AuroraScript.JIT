using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Code
{
    internal readonly record struct CallableReturnPrediction(FlowValueType Type,
        HostNativeObjectDescriptor NativeObject = null, TypeDeclaration StructuralType = null);

    /// <summary>
    /// Return summaries for dynamic callables, independent of native ABI eligibility.
    /// These facts describe the declared/initial callable, not an immutable binding.
    /// Consumers must guard actual values before using the resulting predictions.
    /// </summary>
    internal sealed class CallableReturnPredictions
    {
        private readonly TypedFunctionBuilder.FunctionBinding[] _bindings;
        private readonly Dictionary<ModulePlan, TypedFunctionBuilder.FunctionBinding> _initializers = new();
        private readonly Dictionary<ModulePlan, CapturedCellTypes> _capturedCells = new();
        private readonly Dictionary<ModulePlan, TypedModuleCode> _moduleCodes = new();
        private readonly Dictionary<Expression, FunctionPlan> _resolvedCallables = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<AstNode> _resolveVisited = new(ReferenceEqualityComparer.Instance);
        private readonly List<int>[] _dependents;
        private readonly bool[] _requiresPrediction;
        private readonly HashSet<ModulePlan> _predictedInitializers = new();
        private CallableReturnPrediction[] _returns;

        internal TypedFunctionBuilder.FunctionBinding[] Bindings => _bindings;
        internal TypedFunctionBuilder.FunctionBinding GetInitializerBinding(ModulePlan module) => _initializers[module];
        internal CapturedCellTypes GetCapturedCells(ModulePlan module) => _capturedCells[module];
        internal TypedModuleCode GetModuleCode(ModulePlan module) => _moduleCodes[module];

        private CallableReturnPredictions(IReadOnlyList<ModulePlan> modules)
        {
            var maxId = -1;
            foreach (var module in modules)
                foreach (var function in module.Functions) maxId = Math.Max(maxId, function.Id.Value);
            _bindings = new TypedFunctionBuilder.FunctionBinding[maxId + 1];
            foreach (var module in modules)
            {
                _initializers[module] = TypedFunctionBuilder.BindModule(module, _bindings);
                _capturedCells[module] = new CapturedCellTypes(module, _bindings);
            }

            _dependents = new List<int>[maxId + 1];
            _requiresPrediction = new bool[maxId + 1];
            for (var i = 0; i < _bindings.Length; i++)
                if (_bindings[i] is { } binding)
                    _requiresPrediction[i] = IndexDependencies(binding, i);
            foreach (var module in modules)
                if (IndexDependencies(_initializers[module], -1)) _predictedInitializers.Add(module);
        }

        public static CallableReturnPredictions Build(IReadOnlyList<ModulePlan> modules, HostExportCatalog hostExports)
        {
            var analysis = new CallableReturnPredictions(modules);
            foreach (var module in modules)
                analysis._moduleCodes[module] = TypedModuleCode.Analyze(module, hostExports, analysis);
            // Direct calls already have proven summaries. Build a speculative graph only
            // when a callable crossed a dynamic boundary or a closure reads a cell.
            TypedFunctionCode[] predictions = null;
            if (analysis._predictedInitializers.Count != 0 || analysis._requiresPrediction.AsSpan().Contains(true))
            {
                predictions = analysis.Predict(hostExports);
                if (predictions == null) return analysis;
            }
            foreach (var module in modules)
            {
                TypedFunctionCode initializer = null;
                if (analysis._predictedInitializers.Contains(module))
                {
                    var binding = analysis._initializers[module];
                    initializer = TypedFunctionBuilder.Analyze(binding, hostExports,
                        callableReturnPrediction: target => analysis.GetReturn(binding, target));
                }
                analysis._moduleCodes[module].ApplyPredictions(predictions, initializer);
            }
            return analysis;
        }

        private TypedFunctionCode[] Predict(HostExportCatalog hostExports)
        {
            var predictions = new TypedFunctionCode[_bindings.Length];
            _returns = new CallableReturnPrediction[_bindings.Length];
            var upvalues = new Dictionary<FunctionId, FlowValueType[]>();
            var queue = new Queue<int>();
            var queued = new bool[_bindings.Length];
            var iterations = new byte[_bindings.Length];
            for (var i = 0; i < _bindings.Length; i++)
            {
                if (_bindings[i] is not { } binding) continue;
                var generic = _moduleCodes[binding.Module].GetGeneric(binding.Function.Id);
                predictions[i] = generic;
                if (_requiresPrediction[i]) Enqueue(i, queue, queued);
                else _returns[i] = CreateSummary(binding, generic, hostExports);
            }

            Action<FunctionId> enqueue = id => Enqueue(id.Value, queue, queued);
            do
            {
                // Discard all speculative results if the graph does not stabilize.
                if (!DrainWorklist(hostExports, predictions, upvalues, queue, queued, iterations)) return null;
                foreach (var cells in _capturedCells.Values)
                    cells.Update(predictions, upvalues, onChanged: enqueue);
            }
            while (queue.Count > 0);
            return predictions;
        }

        private bool IndexDependencies(TypedFunctionBuilder.FunctionBinding binding, int caller)
        {
            var required = binding.HasUpvalueReference;
            for (var i = 0; i < binding.Calls.Count; i++)
            {
                var expression = binding.Calls[i].Target;
                if (!NeedsCallablePrediction(binding, expression) || ResolveCallable(binding, expression) is not { } target)
                    continue;
                if (caller < 0) return true;
                required = true;
                var dependents = _dependents[target.Id.Value] ??= new();
                if (dependents.Count == 0 || dependents[^1] != caller) dependents.Add(caller);
            }
            return required;
        }

        private static bool NeedsCallablePrediction(
            TypedFunctionBuilder.FunctionBinding binding,
            Expression target)
        {
            // A direct name call is already typed by TypedModuleCode's direct and
            // universal return lattices. The separate callable graph is only
            // needed once the target has crossed a dynamic value boundary.
            return target is not NameExpression name ||
                !binding.Names.TryGetValue(name, out var value) ||
                !value.DirectFunction.IsValid;
        }

        private void Enqueue(int functionId, Queue<int> queue, bool[] queued)
        {
            if ((uint)functionId >= (uint)_requiresPrediction.Length ||
                !_requiresPrediction[functionId] || queued[functionId])
            {
                return;
            }

            queued[functionId] = true;
            queue.Enqueue(functionId);
        }

        private bool DrainWorklist(
            HostExportCatalog hostExports,
            TypedFunctionCode[] predictions,
            Dictionary<FunctionId, FlowValueType[]> upvalues,
            Queue<int> queue,
            bool[] queued,
            byte[] iterations)
        {
            while (queue.Count != 0)
            {
                var functionId = queue.Dequeue();
                queued[functionId] = false;
                if (++iterations[functionId] > 32)
                {
                    return false;
                }

                var binding = _bindings[functionId];
                var prediction = TypedFunctionBuilder.Analyze(
                    binding,
                    hostExports,
                    upvalueTypes: upvalues,
                    callableReturnPrediction: target => GetReturn(binding, target));
                predictions[functionId] = prediction;
                var summary = CreateSummary(binding, prediction, hostExports);
                if (_returns[functionId] == summary)
                {
                    continue;
                }

                _returns[functionId] = summary;
                var dependents = _dependents[functionId];
                if (dependents == null)
                {
                    continue;
                }

                for (var i = 0; i < dependents.Count; i++)
                {
                    Enqueue(dependents[i], queue, queued);
                }
            }

            return true;
        }

        private CallableReturnPrediction CreateSummary(
            TypedFunctionBuilder.FunctionBinding binding,
            TypedFunctionCode prediction,
            HostExportCatalog hostExports)
        {
            // Int32/UInt32 storage refinements are erased at the ordinary datum
            // ABI. Guessing integer arithmetic from them could change overflow
            // behavior; preserve the runtime Number kind instead.
            var returnType = prediction.ReturnType is FlowValueType.Int32 or FlowValueType.UInt32
                ? FlowValueType.Number : prediction.ReturnType;
            TypeReferenceFacts.TryGetNativeObject(hostExports, binding.Function.Declaration.ReturnType, out var native);
            native ??= GetNativeReturn(binding, prediction);
            TypeReferenceFacts.TryGetCustomType(binding.Module.Declaration, binding.Function.Declaration.ReturnType, out var structural);
            return new CallableReturnPrediction(returnType, native, structural);
        }

        private CallableReturnPrediction? GetReturn(TypedFunctionBuilder.FunctionBinding binding, Expression target)
        {
            var function = ResolveCallable(binding, target);
            return function != null ? _returns[function.Id.Value] : null;
        }

        private FunctionPlan ResolveCallable(
            TypedFunctionBuilder.FunctionBinding binding,
            Expression target)
        {
            if (_resolvedCallables.TryGetValue(target, out var function))
            {
                return function;
            }

            _resolveVisited.Clear();
            function = Resolve(binding, target, _resolveVisited);
            _resolvedCallables[target] = function;
            return function;
        }

        private static HostNativeObjectDescriptor GetNativeReturn(
            TypedFunctionBuilder.FunctionBinding binding, TypedFunctionCode code)
        {
            HostNativeObjectDescriptor result = null;
            var sawValue = false;
            foreach (var returned in binding.Returns)
            {
                if (returned.Expression == null || code.GetExpressionType(returned.Expression) == FlowValueType.Null) continue;
                var native = code.GetNativeObjectType(returned.Expression);
                if (sawValue && !ReferenceEquals(result, native)) return null;
                result = native;
                sawValue = true;
            }
            return result;
        }

        private FunctionPlan Resolve(TypedFunctionBuilder.FunctionBinding binding, AstNode node,
            HashSet<AstNode> visited)
        {
            if (node == null || !visited.Add(node)) return null;
            switch (node)
            {
                case FunctionDeclaration function:
                    return binding.Module.TryGetFunction(function, out var plan) ? plan : null;
                case LambdaExpression lambda:
                    return Resolve(binding, lambda.Function, visited);
                case GroupExpression group when group.Expressions.Count > 0:
                    return Resolve(binding, group.Expressions[^1], visited);
                case VariableDeclaration variable:
                    return Resolve(binding, variable.Initializer, visited);
                case NameExpression name when binding.Names.TryGetValue(name, out var value):
                    if (value.IsLocal)
                        return Resolve(binding, binding.Function.LocalSlots[value.Local.Value].Declaration, visited);
                    if (value.Upvalue.IsValid && CapturedCellTypes.TryResolveRoot(
                        binding.Function.UpvalueSlots[value.Upvalue.Value], _bindings, out var parent, out var local))
                        return Resolve(parent, parent.Function.LocalSlots[local.Value].Declaration, visited);
                    if (value.ModuleSymbol.IsValid)
                        return Resolve(_initializers[binding.Module], binding.Module.Symbols[value.ModuleSymbol].Declaration, visited);
                    return null;
                case GetPropertyExpression { Object: NameExpression ownerName, Property: NameExpression member }
                    when binding.Names.TryGetValue(ownerName, out var ownerBinding) &&
                        ownerBinding.ModuleSymbol.IsValid &&
                        binding.Module.TryGetImportedModule(ownerBinding.ModuleSymbol, out var imported) &&
                        _initializers.ContainsKey(imported):
                    return imported.TryGetExportedFunction(member.Identifier.Value, out var exported) ? exported : null;
                default:
                    return null;
            }
        }
    }
}
