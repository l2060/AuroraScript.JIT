using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Binding
{
    internal static class ClosurePlanner
    {
        public static void BindCaptures(ModulePlan modulePlan)
        {
            ArgumentNullException.ThrowIfNull(modulePlan);

            var initializer = modulePlan.InitializerFunction;
            var hasInitializerClosures = initializer.NestedFunctions.Length != 0;
            if (!hasInitializerClosures && !HasNestedFunctions(modulePlan)) return;

            var parentByIndex = new int[modulePlan.Functions.Count];
            Array.Fill(parentByIndex, -1);
            var maxFunctionId = -1;
            for (var i = 0; i < modulePlan.Functions.Count; i++)
            {
                var id = modulePlan.Functions[i].Id.Value;
                if (id > maxFunctionId)
                {
                    maxFunctionId = id;
                }
            }

            var indexById = maxFunctionId >= 0 ? new int[maxFunctionId + 1] : Array.Empty<int>();
            Array.Fill(indexById, -1);
            for (var i = 0; i < modulePlan.Functions.Count; i++)
            {
                indexById[modulePlan.Functions[i].Id.Value] = i;
            }

            // The initializer can own block locals but has no script-callable function ID.
            var ownerCount = modulePlan.Functions.Count + (hasInitializerClosures ? 1 : 0);
            for (var i = 0; i < ownerCount; i++)
            {
                var parent = i == modulePlan.Functions.Count ? initializer : modulePlan.Functions[i];
                for (var childIndex = 0; childIndex < parent.NestedFunctions.Length; childIndex++)
                {
                    var child = parent.NestedFunctions[childIndex];
                    if (child.IsValid &&
                        (uint)child.Value < (uint)indexById.Length)
                    {
                        var nestedIndex = indexById[child.Value];
                        if (nestedIndex >= 0)
                        {
                            parentByIndex[nestedIndex] = i;
                        }
                    }
                }
            }

            var freeNames = CollectFreeNames(modulePlan);
            var builders = CreateLayoutBuilders(ownerCount);
            var resolver = new CaptureResolver(modulePlan, parentByIndex, builders);

            for (var i = 0; i < modulePlan.Functions.Count; i++)
            {
                for (var nameIndex = 0; nameIndex < freeNames[i].Count; nameIndex++)
                {
                    resolver.EnsureUpvalue(i, freeNames[i][nameIndex]);
                }
            }

            for (var i = 0; i < modulePlan.Functions.Count; i++)
            {
                var function = modulePlan.Functions[i];
                function.UpvalueSlots = builders.Upvalues[i]?.ToArray() ?? Array.Empty<UpvalueSlot>();
                function.CapturedLocalSlots = builders.CapturedLocals[i]?.ToArray() ?? Array.Empty<UpvalueSlot>();
            }
            if (hasInitializerClosures)
                initializer.CapturedLocalSlots = builders.CapturedLocals[^1]?.ToArray() ?? Array.Empty<UpvalueSlot>();
        }

        public static void PlanEntries(ModulePlan module)
        {
            foreach (var function in module.Functions) PlanEntry(function);
        }

        private static void PlanEntry(FunctionPlan function)
        {
            if (function.IsDirectCallCandidate && !CanBindModuleDirectCall(function))
            {
                function.IsDirectCallCandidate = false;
                if (function.IsModuleFunction && function.Visibility == FunctionVisibility.InternalOnly)
                {
                    function.Visibility = FunctionVisibility.ModuleVisible;
                }
            }
            else
            {
                PreserveWideCallFallback(function);
            }

            function.RequiresClosureObject = RequiresClosureObject(function);
            function.CanCacheClosureObject = function.RequiresClosureObject &&
                function.UpvalueSlots.Length == 0 &&
                !function.IsModuleFunction &&
                function.IsLambda;
        }

        private static bool HasNestedFunctions(ModulePlan modulePlan)
        {
            for (var i = 0; i < modulePlan.Functions.Count; i++)
            {
                if (modulePlan.Functions[i].NestedFunctions.Length != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool CanBindModuleDirectCall(FunctionPlan function)
        {
            return (function.IsModuleFunction || function.IsLambda ||
                    function.CallableType != null) &&
                !function.HasRestParameter &&
                (!function.HasDefaultParameters || function.IsNativeDeclared) &&
                function.UpvalueSlots.Length == 0 &&
                function.CapturedLocalSlots.Length == 0;
        }

        private static void PreserveWideCallFallback(FunctionPlan function)
        {
            if (!function.IsDirectCallCandidate ||
                function.ParameterCount <= 7)
            {
                return;
            }

            // A wide call has no fixed-arity generic direct adapter. Keep the ordinary
            // module closure so emission can fall back safely if the body cannot use a
            // fully native signature; proven numeric kernels still call $native directly.
            if (function.IsModuleFunction && function.Visibility == FunctionVisibility.InternalOnly)
            {
                function.Visibility = FunctionVisibility.ModuleVisible;
            }
        }

        private static bool RequiresClosureObject(FunctionPlan function)
        {
            return function.IsLambda || function.CallableType != null ||
                function.Visibility != FunctionVisibility.InternalOnly ||
                !function.IsDirectCallCandidate;
        }

        private static List<NameExpression>[] CollectFreeNames(ModulePlan modulePlan)
        {
            var result = new List<NameExpression>[modulePlan.Functions.Count];
            for (var i = 0; i < modulePlan.Functions.Count; i++)
            {
                var function = modulePlan.Functions[i];
                var collector = new FreeNameCollector(function);
                foreach (var parameter in function.Declaration.Parameters) collector.Visit(parameter.Initializer);
                collector.Visit(function.Declaration.Body);
                result[i] = collector.Names;
            }
            return result;
        }

        private static LayoutBuilders CreateLayoutBuilders(int count)
        {
            return new LayoutBuilders(
                new List<UpvalueSlot>[count],
                new Dictionary<string, UpvalueSlotId>[count],
                new List<UpvalueSlot>[count]);
        }

        private sealed class CaptureResolver
        {
            private readonly ModulePlan _modulePlan;
            private readonly int[] _parentByIndex;
            private readonly LayoutBuilders _builders;

            public CaptureResolver(
                ModulePlan modulePlan,
                int[] parentByIndex,
                LayoutBuilders builders)
            {
                _modulePlan = modulePlan;
                _parentByIndex = parentByIndex;
                _builders = builders;
            }

            public UpvalueSlotId EnsureUpvalue(int functionIndex, NameExpression use)
            {
                var name = use.Identifier.Value;
                var map = GetUpvalueMap(functionIndex);
                if (map.TryGetValue(name, out var existing))
                {
                    return existing;
                }

                var parentIndex = _parentByIndex[functionIndex];
                if (parentIndex < 0)
                {
                    return UpvalueSlotId.Invalid;
                }

                var parent = parentIndex == _modulePlan.Functions.Count
                    ? _modulePlan.InitializerFunction : _modulePlan.Functions[parentIndex];
                var child = _modulePlan.Functions[functionIndex];
                // Named functions are created at block entry. Lambdas capture at their expression.
                var site = child.Declaration.Flags == FunctionFlags.Lambda ? child.Declaration : child.Declaration.Parent;
                var parentLocal = parent.ResolveLocal(name, Math.Max(0, child.ParentLocalScopeId), site);
                // A module member is read from the module on every access. Its
                // temporary initializer slot cannot become a captured cell.
                if (parent.IsModuleInitializer && (!parentLocal.IsValid ||
                    parent.LocalSlots[parentLocal.Value].Declaration.Parent is ModuleDeclaration))
                    return UpvalueSlotId.Invalid;
                if (parentLocal.IsValid)
                {
                    var upvalue = AddUpvalue(functionIndex,
                        name,
                        parent.Id,
                        parentLocal,
                        UpvalueSlotId.Invalid,
                        isInherited: false);
                    AddCapturedLocal(parentIndex, upvalue);
                    return upvalue.Id;
                }

                var parentUpvalue = EnsureUpvalue(parentIndex, use);
                if (!parentUpvalue.IsValid)
                {
                    if (parent.PatternLocals?.ContainsKey(name) == true && !_modulePlan.TryGetSymbol(name, out _))
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, use,
                            IsExpression.Unassigned(name), "AS2203");
                    return UpvalueSlotId.Invalid;
                }

                return AddUpvalue(functionIndex,
                    name,
                    parent.Id,
                    LocalSlotId.Invalid,
                    parentUpvalue,
                    isInherited: true).Id;
            }

            private UpvalueSlot AddUpvalue(
                int functionIndex,
                string name,
                FunctionId sourceFunction,
                LocalSlotId sourceLocal,
                UpvalueSlotId sourceUpvalue,
                bool isInherited)
            {
                var map = GetUpvalueMap(functionIndex);
                if (map.TryGetValue(name, out var existing))
                {
                    return _builders.Upvalues[functionIndex][existing.Value];
                }

                var upvalues = _builders.Upvalues[functionIndex] ??= new List<UpvalueSlot>();
                var id = new UpvalueSlotId(upvalues.Count);
                var upvalue = new UpvalueSlot(id, name, sourceFunction, sourceLocal, sourceUpvalue, isInherited);
                map.Add(name, id);
                upvalues.Add(upvalue);
                return upvalue;
            }

            private Dictionary<string, UpvalueSlotId> GetUpvalueMap(int functionIndex)
            {
                return _builders.UpvalueMaps[functionIndex] ??= new Dictionary<string, UpvalueSlotId>(StringComparer.Ordinal);
            }

            private void AddCapturedLocal(int functionIndex, UpvalueSlot childUpvalue)
            {
                var captured = _builders.CapturedLocals[functionIndex] ??= new List<UpvalueSlot>();
                for (var i = 0; i < captured.Count; i++)
                {
                    if (captured[i].Name == childUpvalue.Name && captured[i].SourceLocal.Equals(childUpvalue.SourceLocal))
                    {
                        return;
                    }
                }

                var id = new UpvalueSlotId(captured.Count);
                captured.Add(new UpvalueSlot(
                    id,
                    childUpvalue.Name,
                    childUpvalue.SourceFunction,
                    childUpvalue.SourceLocal,
                    UpvalueSlotId.Invalid,
                    isInherited: false));
            }
        }

        private sealed class FreeNameCollector
        {
            private readonly FunctionPlan _function;
            private readonly Stack<int> _scopeStack = new();

            public FreeNameCollector(FunctionPlan function)
            {
                _function = function;
                Names = new List<NameExpression>();
                _nameSet = new HashSet<string>(StringComparer.Ordinal);
                _scopeStack.Push(GetScopeId(function.Declaration?.Body ?? function.Declaration, 0));
            }

            private readonly HashSet<string> _nameSet;
            public List<NameExpression> Names { get; }

            public void Visit(AstNode node)
            {
                if (node == null)
                {
                    return;
                }

                switch (node)
                {
                    case FunctionDeclaration nested when !ReferenceEquals(nested, _function.Declaration):
                        return;
                    case LambdaExpression:
                        return;
                    case BlockStatement block:
                        VisitBlock(block);
                        return;
                    case ForInStatement { Initializer.IsConst: true } loop:
                        // The target declares a binding, not a read from the enclosing function.
                        Visit(loop.Iterator.Right);
                        Visit(loop.Body);
                        return;
                    case VariableDeclaration variable:
                        Visit(variable.Initializer);
                        return;
                    case TypedDocumentExpression tdoc:
                        Visit(tdoc.Value);
                        return;
                    case CheckExpression check:
                        Visit(check.Value);
                        return;
                    case NameExpression name:
                        AddName(name);
                        return;
                    case GetPropertyExpression getProperty:
                        Visit(getProperty.Object);
                        return;
                    case SetPropertyExpression setProperty:
                        Visit(setProperty.Object);
                        Visit(setProperty.Value);
                        return;
                    case MapKeyValueExpression mapEntry:
                        Visit(mapEntry.Value);
                        return;
                }

                var visitor = new ChildVisitor(this);
                AstTraversal.VisitChildren(node, ref visitor);
            }

            private void AddName(NameExpression name)
            {
                if (name.Identifier == null)
                {
                    return;
                }

                var value = name.Identifier.Value;
                if (!_function.ResolveLocal(value, CurrentScopeId, name).IsValid && _nameSet.Add(value))
                {
                    Names.Add(name);
                }
            }

            private void VisitBlock(BlockStatement block)
            {
                WithNodeScope(block, () =>
                {
                    for (var i = 0; i < block.Statements.Count; i++)
                    {
                        Visit(block.Statements[i]);
                    }
                    for (var i = 0; i < block.Functions.Count; i++)
                    {
                        Visit(block.Functions[i]);
                    }
                });
            }

            private int CurrentScopeId => _scopeStack.Count == 0 ? 0 : _scopeStack.Peek();

            private int GetScopeId(AstNode node, int fallback)
            {
                return node != null &&
                    _function.LocalScopeByNode != null &&
                    _function.LocalScopeByNode.TryGetValue(node, out var scopeId)
                    ? scopeId
                    : fallback;
            }

            private void WithNodeScope(AstNode node, Action action)
            {
                var scopeId = GetScopeId(node, CurrentScopeId);
                if (scopeId == CurrentScopeId)
                {
                    action();
                    return;
                }

                _scopeStack.Push(scopeId);
                try
                {
                    action();
                }
                finally
                {
                    _scopeStack.Pop();
                }
            }
        }

        private readonly struct LayoutBuilders
        {
            public LayoutBuilders(
                List<UpvalueSlot>[] upvalues,
                Dictionary<string, UpvalueSlotId>[] upvalueMaps,
                List<UpvalueSlot>[] capturedLocals)
            {
                Upvalues = upvalues;
                UpvalueMaps = upvalueMaps;
                CapturedLocals = capturedLocals;
            }

            public List<UpvalueSlot>[] Upvalues { get; }
            public Dictionary<string, UpvalueSlotId>[] UpvalueMaps { get; }
            public List<UpvalueSlot>[] CapturedLocals { get; }
        }

        private readonly struct ChildVisitor : IAstChildVisitor
        {
            private readonly FreeNameCollector _collector;

            public ChildVisitor(FreeNameCollector collector)
            {
                _collector = collector;
            }

            public void Visit(AstNode node)
            {
                _collector.Visit(node);
            }
        }
    }
}
