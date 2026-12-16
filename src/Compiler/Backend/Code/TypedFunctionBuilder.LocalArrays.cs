using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime.Types;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Code
{
    internal static partial class TypedFunctionBuilder
    {
        private sealed partial class TypeAnalyzer
        {
            private Dictionary<int, FlowValueType> _numericArrays;
            private HashSet<GetElementExpression> _boundedArrayReads;

            private bool TryGetArraySlot(Expression value, out int slot)
            {
                slot = -1;
                if (value is not NameExpression name || !_names.TryGetValue(name, out var binding) ||
                    !binding.IsLocal || !_definitionCandidates[binding.Local.Value] ||
                    FunctionWritesLocal(binding.Local) ||
                    _nativeObjectTypes?.GetValueOrDefault(value)?.ClrType != typeof(ScriptArray)) return false;
                slot = binding.Local.Value;
                return true;
            }

            private bool IsBoundedArrayRead(GetElementExpression element, int slot)
            {
                if (_indexBounds == null || element.Index is not NameExpression index ||
                    GetExpressionType(index) != FlowValueType.Int32 ||
                    !TryGetIntegerRange(index, out var min, out _) || min < 0 ||
                    !_names.TryGetValue(index, out var binding) || !binding.IsLocal) return false;
                foreach (var bound in _indexBounds)
                    if (bound.Receiver == slot && bound.Index == binding.Local.Value && bound.Offset == 0)
                        return true;
                return false;
            }

            // A length guard remains valid across appends only if no use can
            // shrink, replace, publish or inspect the identity of the array.
            // Classify all bound references, including those outside the loop.
            public Dictionary<int, FlowValueType> FindNumericArrays()
            {
                if (_boundedArrayReads is not { Count: > 0 } || _function.IsModuleInitializer) return null;
                Dictionary<int, FlowValueType> candidates = null;
                foreach (var read in _boundedArrayReads)
                {
                    if (!TryGetArraySlot(read.Object, out var slot) || candidates?.ContainsKey(slot) == true ||
                        _function.LocalSlots[slot].Declaration is not VariableDeclaration { Initializer: { } source } variable ||
                        variable.DeclaredType != null &&
                        (!TypeReferenceFacts.TryGetNativeObject(_hostExports, variable.DeclaredType, out var contract) ||
                         contract.ClrType != typeof(ScriptArray))) continue;
                    var item = FlowValueType.None;
                    if (source is ArrayLiteralExpression literal)
                    {
                        var numeric = true;
                        foreach (var value in literal.Elements)
                            if (value == null || value is SpreadExpression || !MergeItem(value, ref item))
                            {
                                numeric = false;
                                break;
                            }
                        if (!numeric) continue;
                    }
                    else if (source is not FunctionCallExpression { Arguments.Count: 1, HasSpread: false } factory ||
                        _hostCalls?.GetValueOrDefault(factory)?.Method is not { } method ||
                        method.DeclaringType != typeof(ScriptArray) ||
                        method.Name != nameof(ScriptArray.CreateEmptyWithCapacity)) continue;
                    (candidates ??= new()).Add(slot, item);
                }
                if (candidates == null) return null;
                foreach (var (name, binding) in _names)
                {
                    if (!binding.IsLocal || !candidates.TryGetValue(binding.Local.Value, out var item)) continue;
                    if (!_expressions.IsNonNull(name) || !IsNumericArrayUse(name, ref item))
                        candidates.Remove(binding.Local.Value);
                    else candidates[binding.Local.Value] = item;
                }
                foreach (var read in _boundedArrayReads)
                    if (TryGetArraySlot(read.Object, out var slot) &&
                        candidates.TryGetValue(slot, out var type) && type == FlowValueType.None)
                        candidates.Remove(slot);
                return candidates.Count == 0 ? null : candidates;
            }

            private bool IsNumericArrayUse(NameExpression name, ref FlowValueType item)
            {
                if (name.Parent is GetElementExpression read && read.Object == name)
                    return _boundedArrayReads.Contains(read) && IsPlainRead(read);
                if (name.Parent is not GetPropertyExpression property || property.Object != name) return false;
                if (IsStaticProperty(property.Property, "length")) return IsPlainRead(property);
                if (property.Parent is not FunctionCallExpression { Arguments.Count: 1, HasSpread: false } call ||
                    call.Target != property || _nativeCalls?.GetValueOrDefault(call)?.Method is not { } method ||
                    method.DeclaringType != typeof(ScriptArray) || method.Name != nameof(ScriptArray.PushCore))
                    return false;
                return MergeItem(call.Arguments[0], ref item);
            }

            private bool MergeItem(Expression value, ref FlowValueType item)
            {
                var type = GetExpressionType(value);
                if (!FlowValueTypeFacts.IsNumberCompatible(type)) return false;
                item = type == FlowValueType.Int32 && item != FlowValueType.Number
                    ? FlowValueType.Int32 : FlowValueType.Number;
                return true;
            }

            private static bool IsPlainRead(Expression expression)
            {
                while (expression.Parent is GroupExpression group) expression = group;
                return IsValueRead(expression) && WriteTargetOf(expression.Parent) != expression;
            }
        }
    }
}
