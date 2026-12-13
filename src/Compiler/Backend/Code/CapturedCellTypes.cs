using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Code
{
    /// <summary>
    /// Recovers the value type held by a closure cell.
    /// <para>
    /// A captured binding lives in a shared <c>Upvalue</c> whose storage is a
    /// <c>ScriptDatum</c>, so a closure body would otherwise read it as
    /// <see cref="FlowValueType.Dynamic"/> and lose every fact the declaring
    /// function proved. That erasure is what turns a captured packed array into
    /// a dynamic property lookup and a dynamic element read inside the hottest
    /// loop of a benchmark body.
    /// </para>
    /// <para>
    /// A cell is only typed when it is written exactly once, by the initializer
    /// of its own declaration, and every closure that captures it is created
    /// after that declaration runs. Anything else keeps the dynamic type.
    /// </para>
    /// </summary>
    internal sealed class CapturedCellTypes
    {
        private readonly Dictionary<FunctionId, (FunctionId Owner, VariableDeclaration Declaration)[]> _cells = new();

        public CapturedCellTypes(
            ModulePlan module,
            TypedFunctionBuilder.FunctionBinding[] bindings)
        {
            if (!HasUpvalues(module)) return;

            // A write through one closure invalidates every sibling or inherited read.
            // Resolve writes first so the outcome does not depend on declaration order.
            HashSet<(FunctionId, LocalSlotId)> written = null;
            foreach (var function in module.Functions)
            {
                var facts = bindings[function.Id.Value].LocalDefinitions;
                for (var i = 0; i < function.UpvalueSlots.Length; i++)
                    if (facts.WritesUpvalue(i) &&
                        TryResolveRoot(function.UpvalueSlots[i], bindings, out var owner, out var local))
                        (written ??= new()).Add((owner.Function.Id, local));
            }

            foreach (var function in module.Functions)
            {
                if (function.UpvalueSlots.Length == 0) continue;
                var cells = new (FunctionId Owner, VariableDeclaration Declaration)[function.UpvalueSlots.Length];
                for (var i = 0; i < cells.Length; i++)
                {
                    if (!TryResolveRoot(function.UpvalueSlots[i], bindings, out var owner, out var local) ||
                        !owner.LocalDefinitions.IsStableCapture(local) ||
                        written?.Contains((owner.Function.Id, local)) == true) continue;
                    if (owner.Function.LocalSlots[local.Value].Declaration is VariableDeclaration { Pattern: null } declaration)
                        cells[i] = (owner.Function.Id, declaration);
                }
                _cells[function.Id] = cells;
            }
        }

        private static bool HasUpvalues(ModulePlan module)
        {
            foreach (var function in module.Functions)
                if (function.UpvalueSlots.Length != 0) return true;
            return false;
        }

        internal bool Update(
            TypedFunctionCode[] functions,
            Dictionary<FunctionId, FlowValueType[]> result,
            ModulePlan module = null,
            Action<FunctionId> onChanged = null)
        {
            var changed = false;
            foreach (var pair in _cells)
            {
                if (!result.TryGetValue(pair.Key, out var types))
                {
                    types = new FlowValueType[pair.Value.Length];
                    result.Add(pair.Key, types);
                }

                var functionChanged = false;
                for (var slot = 0; slot < types.Length; slot++)
                {
                    var (owner, declaration) = pair.Value[slot];
                    var index = module == null ? owner.Value : module.GetFunctionIndex(owner);
                    var type = declaration?.DeclaredType is { } contract
                        ? FlowValueTypeFacts.FromCheckedTypeName(contract.Name)
                        : declaration?.Initializer is { } initializer && (uint)index < (uint)functions.Length &&
                            functions[index] is { } code
                            ? code.GetExpressionType(initializer) : FlowValueType.Dynamic;
                    type = IsStableCellType(type) ? type : FlowValueType.Dynamic;
                    if (types[slot] == type) continue;
                    types[slot] = type;
                    functionChanged = true;
                }

                if (!functionChanged) continue;
                changed = true;
                onChanged?.Invoke(pair.Key);
            }

            return changed;
        }

        /// <summary>
        /// Restricts propagation to types the closure body can act on without
        /// extra structural facts. Object shapes are excluded because their
        /// field layout does not travel with the cell, so typing them would
        /// cost a cast without removing any dynamic lookup.
        /// </summary>
        private static bool IsStableCellType(FlowValueType type)
        {
            return type == FlowValueType.Boolean ||
                type == FlowValueType.String ||
                FlowValueTypeFacts.IsNumeric(type) ||
                FlowValueTypeFacts.IsPackedArray(type);
        }

        internal static bool TryResolveRoot(UpvalueSlot slot, TypedFunctionBuilder.FunctionBinding[] bindings,
            out TypedFunctionBuilder.FunctionBinding owner, out LocalSlotId local)
        {
            // Every hop moves to a lexical parent. The binding count also bounds malformed cycles.
            for (var remaining = bindings.Length; remaining > 0; remaining--)
            {
                if ((uint)slot.SourceFunction.Value >= (uint)bindings.Length ||
                    bindings[slot.SourceFunction.Value] is not { } parent) break;
                if (!slot.IsInherited)
                {
                    owner = parent;
                    local = slot.SourceLocal;
                    return (uint)local.Value < (uint)owner.Function.LocalSlots.Length;
                }
                if ((uint)slot.SourceUpvalue.Value >= (uint)parent.Function.UpvalueSlots.Length) break;
                slot = parent.Function.UpvalueSlots[slot.SourceUpvalue.Value];
            }
            owner = null;
            local = LocalSlotId.Invalid;
            return false;
        }
    }
}
