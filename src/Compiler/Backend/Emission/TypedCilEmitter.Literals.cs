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

    private bool TryEmitLiteralDestructuring(VariableDeclaration declaration, Expression pattern)
    {
        var literal = TemporaryLiteral(declaration.Initializer);
        var keys = (pattern as ObjectDestructuringPattern)?.Properties;
        var targets = (pattern as ArrayDestructuringPattern)?.Elements;
        Dictionary<string, int> fields = null;
        if (literal is MapExpression map && keys != null)
        {
            fields = new(map.Entries.Count, StringComparer.Ordinal);
            for (var i = 0; i < map.Entries.Count; i++) fields[GetMapEntryKey(map.Entries[i])] = i;
            foreach (var key in keys)
                if (!fields.ContainsKey(key.Value)) return false;
        }
        else if (literal is not ArrayLiteralExpression || targets == null || HasSpread(targets)) return false;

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
            var name = keys == null ? ((NameExpression)targets[i]).Identifier.Value : keys[i].Value;
            var index = keys == null ? i : fields[name];
            if (index < values.Length) _il.Emit(OpCodes.Ldloc, values[index]);
            else EmitNull();
            EmitStoreLocalFromStack(FindLocal(name, declaration));
        }
        return true;
    }
}
