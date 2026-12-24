using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission;

internal sealed partial class TypedCilEmitter
{
    // Only a literal consumed immediately by a read or destructuring has no
    // observable identity. Never bypass an already evaluated guard operand.
    private Expression TemporaryLiteral(Expression receiver)
    {
        while (receiver is GroupExpression { Expressions.Count: 1 } group && !_savedOperands.ContainsKey(group))
            receiver = group.Expression;
        if (receiver is not (ArrayLiteralExpression or MapExpression) ||
            _typedDocumentPath != null || _savedOperands.ContainsKey(receiver)) return null;
        if (receiver is ArrayLiteralExpression array)
            return HasSpread(array.Elements) ? null : array;
        var map = (MapExpression)receiver;
        if (map.ConstructedType != null) return null;
        foreach (var child in map.Entries)
        {
            // A dynamic value can install a bound getter or a method. A
            // duplicate readonly key can throw during object construction.
            if (child is not MapKeyValueExpression { ReadOnly: false, Value: { } value }) return null;
            var type = _code.GetExpressionType(value);
            if (!(type is FlowValueType.Null or FlowValueType.Boolean or FlowValueType.String ||
                FlowValueTypeFacts.IsNumeric(type) || FlowValueTypeFacts.IsPackedArray(type))) return null;
        }
        return map;
    }

    private static int FindLiteralField(MapExpression map, string name)
    {
        for (var i = map.Entries.Count - 1; i >= 0; i--)
            if (GetMapEntryKey(map.Entries[i]) == name) return i;
        return -1;
    }

    private bool TryEmitLiteralRead(Expression receiver, string name, Expression index)
    {
        if (TemporaryLiteral(receiver) is not { } literal) return false;
        if (index is LiteralExpression { Token: StringToken key }) name = key.Value;
        if (literal is ArrayLiteralExpression array)
        {
            if (name == "length")
            {
                foreach (var item in array.Elements) EmitExpressionDiscarded(item);
                EmitInt32(array.Elements.Count);
                ConvertToDatum(StackValueKind.Int32);
                return true;
            }
            if (index is not LiteralExpression || !TypedDocumentLiteralConstants.TryGetNumber(index, out var n) ||
                n < 0 || n >= array.Elements.Count || n != (int)n) return false;
            for (var i = 0; i < array.Elements.Count; i++)
                if (i == (int)n) EmitDatumOrNull(array.Elements[i]);
                else EmitExpressionDiscarded(array.Elements[i]);
            return true;
        }
        var map = (MapExpression)literal;
        if (name == null) return false;
        var slot = FindLiteralField(map, name);
        if (slot < 0) return false;
        for (var i = 0; i < map.Entries.Count; i++)
            if (i == slot) EmitDatum(GetMapEntryValue(map.Entries[i]));
            else EmitExpressionDiscarded(GetMapEntryValue(map.Entries[i]));
        return true;
    }

    // Evaluate the entire RHS before writing any local. Only distinct, infallible
    // stores can pop directly from the evaluation stack in reverse order.
    private bool TryEmitLocalArrayAssignment(ArrayDestructuringPattern pattern, IReadOnlyList<Expression> items)
    {
        // Bound IL stack depth and the cost of checking for repeated targets.
        if (pattern.Count > 64 || pattern.Count > items.Count) return false;
        Span<LocalSlotId> slots = stackalloc LocalSlotId[pattern.Count];
        Span<StackValueKind> kinds = stackalloc StackValueKind[pattern.Count];
        var ordered = false;
        for (var i = 0; i < slots.Length; i++)
        {
            if (pattern.TargetAt(i) is not { } name)
            {
                slots[i] = LocalSlotId.Invalid;
                continue;
            }
            var binding = _code.GetName(name);
            var slot = binding.Local;
            if (!binding.IsLocal || TryGetCapturedIndex(slot, out _) || HasNumericCache(slot)) return false;
            var kind = GetLocalStackKind(slot);
            var contract = GetBindingContract(binding);
            if (contract == null)
            {
                if (kind != StackValueKind.Datum) return false;
            }
            else
            {
                // Narrow integers and float32 share storage with wider types.
                // They still need their range or rounding checks on assignment.
                if (kind is not (StackValueKind.Int32 or StackValueKind.UInt32 or StackValueKind.Int64
                    or StackValueKind.UInt64 or StackValueKind.Boolean or StackValueKind.String or StackValueKind.Number) ||
                    contract.Name == "float32" || NarrowIntegerInfo.For(contract.Name) != null) return false;
                var actual = _code.GetExpressionType(items[i]);
                if (actual == FlowValueType.Number && kind is StackValueKind.Int32 or StackValueKind.UInt32)
                {
                    kind = StackValueKind.Number;
                    ordered = true;
                }
                else if (kind != GetScalarStackKind(actual)) return false;
            }
            for (var j = 0; !ordered && j < i; j++)
                ordered = slots[j].Value == slot.Value;
            slots[i] = slot;
            kinds[i] = kind;
        }

        // A potentially failing conversion must wait for the last RHS expression.
        // Keep the first operand on the stack and spill only its successors.
        var saved = ordered ? new LocalBuilder[slots.Length] : null;
        for (var i = 0; i < items.Count; i++)
        {
            if (i >= slots.Length || !slots[i].IsValid)
            {
                EmitExpressionDiscarded(items[i]);
                continue;
            }
            var kind = kinds[i];
            if (kind == StackValueKind.Datum) EmitDatumOrNull(items[i]);
            else if (kind == StackValueKind.Number) EmitNumber(items[i]);
            else ConvertBoundaryToLocal(slots[i], EmitExpression(items[i], kind));
            if (ordered && i > 0)
            {
                saved[i] = DeclareLocal(GetStackClrType(kind));
                _il.Emit(OpCodes.Stloc, saved[i]);
            }
        }
        for (var j = 0; j < slots.Length; j++)
        {
            var i = ordered ? j : slots.Length - 1 - j;
            var slot = slots[i];
            if (!slot.IsValid) continue;
            if (ordered && i > 0) _il.Emit(OpCodes.Ldloc, saved[i]);
            if (kinds[i] == StackValueKind.Number)
            {
                var destination = GetLocalStackKind(slot);
                if (destination == StackValueKind.Int32) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt32Number);
                if (destination == StackValueKind.UInt32) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt32Number);
            }
            EmitStoreLocalFromStack(slot);
        }
        return true;
    }

    private bool TryEmitLiteralDestructuring(Expression initializer, DestructuringPattern pattern)
    {
        if (pattern is ObjectDestructuringPattern { HasRest: true }) return false;
        var literal = TemporaryLiteral(initializer);
        var keys = (pattern as ObjectDestructuringPattern)?.Properties;
        var targets = (pattern as ArrayDestructuringPattern)?.Elements;
        Dictionary<string, int> fields = null;
        if (literal is MapExpression map && keys != null)
        {
            fields = new(map.Entries.Count, StringComparer.Ordinal);
            for (var i = 0; i < map.Entries.Count; i++) fields[GetMapEntryKey(map.Entries[i])] = i;
            foreach (var key in keys)
                if (!fields.ContainsKey(key.Key.Value)) return false;
        }
        else if (literal is not ArrayLiteralExpression arrayLiteral || targets == null || HasSpread(targets)) return false;
        else if (pattern is ArrayDestructuringPattern { Parent: AssignmentExpression } assignment &&
            TryEmitLocalArrayAssignment(assignment, arrayLiteral.Elements))
            return true;

        // Finish the entire RHS before publishing any binding. A later
        // initializer may read a captured binding or throw.
        var items = (literal as ArrayLiteralExpression)?.Elements ?? ((MapExpression)literal).Entries;
        var values = new LocalBuilder[targets == null ? items.Count : Math.Min(targets.Count, items.Count)];
        for (var i = 0; i < items.Count; i++)
        {
            var value = GetMapEntryValue(items[i]);
            if (targets != null && (i >= targets.Count || targets[i] == null))
            {
                EmitExpressionDiscarded(value);
                continue;
            }
            EmitDatumOrNull(value);
            values[i] = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, values[i]);
        }
        for (var i = 0; i < (keys?.Count ?? targets.Count); i++)
        {
            if (targets != null && targets[i] == null) continue;
            var index = keys == null ? i : fields[keys[i].Key.Value];
            if (index < values.Length) _il.Emit(OpCodes.Ldloc, values[index]);
            else EmitNull();
            EmitDestructuringStore(pattern, i);
        }
        return true;
    }
}
