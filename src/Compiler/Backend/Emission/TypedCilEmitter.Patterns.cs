using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission;

internal sealed partial class TypedCilEmitter
{
    // Evaluate once, branch on failure, then store directly in the normal local or closure cell.
    private void EmitTypeMatch(IsExpression test, Label failed)
    {
        EmitDatum(test.Value);
        var value = DeclareLocal(typeof(ScriptDatum));
        _il.Emit(OpCodes.Stloc, value);
        EmitMatchGuard(test.TargetType, value, failed);
        if (test.Binding == null) return;

        var slot = _code.GetDeclarationSlot(test.Binding);
        // Each successful loop test binds a new value for escaping closures.
        if (TryGetCapturedIndex(slot, out var captured)) InitializeCapturedCell(captured);
        var kind = GetLocalStackKind(slot);
        if (kind == StackValueKind.Datum)
            _il.Emit(OpCodes.Ldloc, value);
        else if (_code.GetLocalNativeObjectType(slot) is { } native)
        {
            _il.Emit(OpCodes.Ldloca, value);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumReference);
            _il.Emit(OpCodes.Castclass, native.ClrType);
        }
        else
        {
            var type = _code.GetLocalType(slot);
            if (type is FlowValueType.Int32 or FlowValueType.UInt32)
            {
                _il.Emit(OpCodes.Ldloc, value);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetScalarCheck(type));
            }
            else if (FlowValueTypeFacts.IsNumeric(type) || type == FlowValueType.Boolean)
                EmitScalarDatumGetter(_il, type, value);
            else
            {
                _il.Emit(OpCodes.Ldloc, value);
                EmitCheckedDatumConversion(type, kind);
            }
        }
        EmitStoreLocalFromStack(slot);
    }

    private void EmitMatchGuard(TypeReference target, LocalBuilder value, Label failed)
    {
        var exports = _session.CompileSession.HostExports;
        if (target.Declaration is TypeDeclaration shape)
        {
            _il.Emit(OpCodes.Ldloc, value);
            EmitDescriptor(_session.CompileSession.Structures[shape]);
            _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.Matches)));
        }
        else if (FlowValueTypeFacts.TryGetCheckedType(target.Name, out var builtin))
        {
            var type = FlowValueTypeFacts.FromCheckedType(builtin);
            if (builtin == CheckedType.Number)
            {
                _il.Emit(OpCodes.Ldloca, value);
                _il.Emit(OpCodes.Call, typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.IsNumeric)).GetMethod);
                _il.Emit(OpCodes.Brfalse, failed);
                return;
            }
            if (builtin == CheckedType.Float32)
            {
                _il.Emit(OpCodes.Ldloc, value);
                _il.Emit(OpCodes.Call, typeof(TypeMatchOps).GetMethod(nameof(TypeMatchOps.Float32)));
                _il.Emit(OpCodes.Brfalse, failed);
                return;
            }
            if (type is FlowValueType.Null or FlowValueType.Number or FlowValueType.Boolean or FlowValueType.String)
            {
                EmitTypeGuard(value, type, failed);
                return;
            }
            if (FlowValueTypeFacts.IsPackedArray(type))
            {
                EmitObjectTypeGuard(value, TypedRuntimeMetadata.PackedArray(type).Constructor.DeclaringType, failed);
                return;
            }
            _il.Emit(type is FlowValueType.Int64 or FlowValueType.UInt64 ? OpCodes.Ldloca : OpCodes.Ldloc, value);
            if (NarrowIntegerInfo.For(builtin) is { } narrow)
            {
                EmitInt32(narrow.Min);
                EmitInt32(narrow.Max);
                _il.Emit(OpCodes.Call, typeof(TypeMatchOps).GetMethod(nameof(TypeMatchOps.Narrow)));
            }
            else
            {
                var method = builtin switch
                {
                    CheckedType.Int32 => nameof(TypeMatchOps.Int32),
                    CheckedType.UInt32 => nameof(TypeMatchOps.UInt32),
                    CheckedType.Int64 => nameof(TypeMatchOps.Int64),
                    CheckedType.UInt64 => nameof(TypeMatchOps.UInt64),
                    CheckedType.Array => nameof(TypeMatchOps.Array),
                    CheckedType.Object => nameof(TypeMatchOps.Object),
                    _ => throw new System.NotSupportedException(target.DisplayName)
                };
                _il.Emit(OpCodes.Call, typeof(TypeMatchOps).GetMethod(method));
            }
        }
        else if (TypeReferenceFacts.TryGetNativeObject(exports, target, out var native))
        {
            if (native.Plain == null)
            {
                EmitObjectTypeGuard(value, native.ClrType, failed);
                return;
            }
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, typeof(TypeMatchOps).GetMethod(nameof(TypeMatchOps.Native)).MakeGenericMethod(native.ClrType));
        }
        else if (TypeReferenceFacts.TryGetClrType(exports, target, out var clr))
        {
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Call, typeof(ClrDirectOps).GetMethod(nameof(ClrDirectOps.Matches)).MakeGenericMethod(clr));
        }
        else throw new System.InvalidOperationException($"Unresolved type '{target.DisplayName}'.");
        _il.Emit(OpCodes.Brfalse, failed);
    }
}
