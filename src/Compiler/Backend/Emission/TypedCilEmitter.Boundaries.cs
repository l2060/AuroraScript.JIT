using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using AuroraScript.Runtime.Types;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private readonly Dictionary<TypeDeclaration, MethodInfo> _shapeChecks = new();
        private readonly Dictionary<int, LocalBuilder> _shapeProofs = new();
        private LocalBuilder _lastShapeProof;

        private void EmitStructuralCheck(TypeDeclaration shape)
        {
            _shapeProofs.Clear();
            var value = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, value);
            var pure = DeclareLocal(typeof(bool));
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Stloc, pure);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Ldloca, pure);
            _il.Emit(OpCodes.Call, GetShapeCheck(shape));
            _lastShapeProof = pure;
        }

        private MethodInfo GetShapeCheck(TypeDeclaration shape)
        {
            if (_shapeChecks.TryGetValue(shape, out var method)) return method;
            var visitedType = typeof(HashSet<(ScriptObject, string)>);
            var definition = _session.Builder.DefineMethod(_module.Source.FullPath,
                shape.Name.Value + "$check" + _shapeChecks.Count, typeof(ScriptDatum),
                [typeof(ScriptContext), typeof(ScriptDatum), visitedType, typeof(bool).MakeByRefType()]);
            _shapeChecks.Add(shape, definition.Method);
            var previous = _il;
            _il = definition.IL;
            try
            {
                var done = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_1);
                _session.Builder.LoadStringConstant(_il, shape.Range.FileName + ":" + shape.Name.Value);
                _il.Emit(OpCodes.Ldarga, 2);
                _il.Emit(IsRecursiveShape(shape, new HashSet<TypeDeclaration>()) ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.EnterStructure)));
                _il.Emit(OpCodes.Brfalse, done);
                var scope = shape.Parent as ModuleDeclaration ?? _module.Declaration;
                foreach (var field in shape.Fields)
                {
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, field.Name.Value);
                    _il.Emit(OpCodes.Ldarg_3);
                    _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.ReadStructuralField)));
                    if (TypeReferenceFacts.TryGetCustomType(scope, field.Type, out var nested))
                    {
                        var item = _il.DeclareLocal(typeof(ScriptDatum));
                        _il.Emit(OpCodes.Stloc, item);
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldloc, item);
                        _il.Emit(OpCodes.Ldarg_2);
                        _il.Emit(OpCodes.Ldarg_3);
                        _il.Emit(OpCodes.Call, GetShapeCheck(nested));
                    }
                    else EmitDatumBoundary(field.Type, scope, materializeCallable: false);
                    _il.Emit(OpCodes.Pop);
                }
                _il.MarkLabel(done);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Ret);
            }
            finally { _il = previous; }
            return definition.Method;
        }

        private bool IsRecursiveShape(TypeDeclaration shape, HashSet<TypeDeclaration> path)
        {
            if (!path.Add(shape)) return true;
            var scope = shape.Parent as ModuleDeclaration ?? _module.Declaration;
            foreach (var field in shape.Fields)
                if (TypeReferenceFacts.TryGetCustomType(scope, field.Type, out var nested) &&
                    IsRecursiveShape(nested, path)) return true;
            path.Remove(shape);
            return false;
        }

        private TypeReference GetStructuralFieldType(GetPropertyExpression property)
        {
            return TryGetStaticPropertyName(property.Property, out var name)
                ? GetStructuralFieldType(property.Object, name) : null;
        }

        private TypeReference GetStructuralFieldType(Expression owner, string name) => _code.GetFieldContract(_module, owner, name);

        private void EmitPropertyValue(SetPropertyExpression property)
        {
            var target = TryGetStaticPropertyName(property.Property, out var name)
                ? GetStructuralFieldType(property.Object, name) : null;
            if (target == null) EmitDatum(property.Value);
            else ConvertToDatum(EmitBoundary(property.Value, target));
        }

        private LocalBuilder GetShapeProof(Expression owner)
        {
            while (owner is GroupExpression group && group.Expressions.Count == 1) owner = group.Expression;
            return owner is NameExpression name && _code.GetName(name) is var binding &&
                binding.IsLocal && _shapeProofs.TryGetValue(binding.Local.Value, out var proof) ? proof : null;
        }
        private TypeReference GetBindingContract(BoundName binding) => TypeReferenceFacts.GetBindingContract(_module, _function, binding);

        private void ValidateCallBoundary(FunctionCallExpression call)
        {
            FunctionPlan target = null;
            var operand = call.Target;
            while (operand is GroupExpression { Expressions.Count: 1 } group) operand = group.Expression;
            if (operand is NameExpression name && _code.GetName(name).DirectFunction is var id && id.IsValid)
                target = _module.Functions[_module.GetFunctionIndex(id)];
            else _function.ImportedNativeCalls.TryGetValue(call, out target);
            if (target == null && operand is NameExpression moduleName &&
                _code.GetName(moduleName).ModuleSymbol is var symbol && symbol.IsValid)
                _module.TryGetFunction(_session.CompileSession.Symbols[symbol].Declaration, out target);
            if (target == null || target.IsReassigned || call.HasSpread) return;
            var fixedCount = target.Declaration.Parameters.Count - (target.HasRestParameter ? 1 : 0);
            for (var i = 0; i < Math.Min(call.Arguments.Count, fixedCount); i++)
                ValidateBoundary(call.Arguments[i], target.Declaration.Parameters[i].DeclaredType);
        }

        private void ValidateBoundary(Expression value, TypeReference target)
        {
            if (target == null || value == null) return;
            var expected = TypeReferenceFacts.GetFlowType(_module.Declaration, target, _session.CompileSession.HostExports);
            var actual = _code.GetPossibleValueTypes(value);
            if (actual == FlowValueType.None || expected == FlowValueType.None) return;
            var accepted = expected switch
            {
                FlowValueType.Int32 or FlowValueType.UInt32 or FlowValueType.Number => FlowValueTypeFacts.NumberStorage,
                FlowValueType.Int64 or FlowValueType.UInt64 => FlowValueTypeFacts.NumberStorage | FlowValueType.Int64 | FlowValueType.UInt64,
                FlowValueType.Object => FlowValueType.Object | FlowValueTypeFacts.PackedArrays | FlowValueType.Null,
                _ when (expected & FlowValueTypeFacts.References) != 0 => expected | FlowValueType.Null,
                _ => expected
            };
            if ((accepted & actual) == 0)
                throw new AuroraCompilationException(AuroraCompilationStage.Emission, value,
                    $"Type mismatch: expected {target.DisplayName}, actual {_code.GetExpressionType(value)}.");
            if (TypedDocumentLiteralConstants.TryGetNumber(value, out var number) &&
                (expected == FlowValueType.Int32 && !TypeCheckOps.IsInt32(number) ||
                 expected == FlowValueType.UInt32 && !TypeCheckOps.IsUInt32(number)))
                throw new AuroraCompilationException(AuroraCompilationStage.Emission, value,
                    $"Value does not satisfy {target.DisplayName}.");
        }

        // Consumes and returns a Datum. Used only where native proof was lost.
        private void EmitDatumBoundary(TypeReference target, ModuleDeclaration scope = null, bool materializeCallable = true)
        {
            if (target == null) return;
            scope ??= _module.Declaration;
            if (FlowValueTypeFacts.IsCheckedTypeName(target.Name))
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(FlowValueTypeFacts.GetCheckedType(target.Name)));
                return;
            }
            if (TypeReferenceFacts.TryGetCustomType(scope, target, out var shape))
            {
                EmitStructuralCheck(shape);
                return;
            }
            if (TypeReferenceFacts.TryGetFunctionType(scope, target, out var callable))
            {
                if (callable.IsStrong)
                {
                    if (materializeCallable) EmitCallableView(callable);
                    else _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckCallable)));
                }
                return;
            }
            if (TypeReferenceFacts.TryGetNativeObject(_session.CompileSession.HostExports, target, out var native))
            {
                _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckNativeObject)).MakeGenericMethod(native.ClrType));
                return;
            }
            if (TypeReferenceFacts.TryGetClrType(_session.CompileSession.HostExports, target, out var clr))
            {
                _il.Emit(OpCodes.Call, typeof(ClrDirectOps).GetMethod(nameof(ClrDirectOps.CheckInstance)).MakeGenericMethod(clr));
                return;
            }
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(FlowValueTypeFacts.GetCheckedType(target.Name)));
        }

        private StackValueKind EmitBoundary(Expression value, TypeReference target, bool materializeCallable = true)
        {
            ValidateBoundary(value, target);
            var type = FlowValueTypeFacts.FromCheckedTypeName(target.Name);
            if (value != null && TryEmitProvenCheck(value, type, out var proven)) return proven;
            EmitDatumOrNull(value);
            return EmitDatumBoundaryValue(target, materializeCallable);
        }

        private StackValueKind EmitDatumBoundaryValue(TypeReference target, bool materializeCallable = true)
        {
            var type = FlowValueTypeFacts.FromCheckedTypeName(target.Name);
            if (type is FlowValueType.Int32 or FlowValueType.UInt32 or FlowValueType.Int64 or FlowValueType.UInt64)
            {
                _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod("Check" + type + "Value"));
                return type switch
                {
                    FlowValueType.Int32 => StackValueKind.Int32,
                    FlowValueType.UInt32 => StackValueKind.UInt32,
                    FlowValueType.Int64 => StackValueKind.Int64,
                    _ => StackValueKind.UInt64
                };
            }
            EmitDatumBoundary(target, materializeCallable: materializeCallable);
            return type == FlowValueType.None ? StackValueKind.Datum : EmitCheckedDatumConversion(type);
        }

        // Only the final operation crosses an int32 contract. Do not push checked
        // arithmetic into a Number expression: an intermediate overflow may cancel.
        private void EmitCheckedInt32(Expression value)
        {
            // A compound assignment must perform its own store before this
            // consumer checks the result, even if the check throws.
            while (value is GroupExpression group && group.Expressions.Count == 1) value = group.Expression;
            if (value is BinaryExpression binary &&
                TryEmitCheckedAddSubtract(binary.Operator, binary.Left, binary.Right)) return;
            EmitNumber(value);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt32Number);
        }

        private bool TryEmitCheckedAddSubtract(Operator op, Expression left, Expression right)
        {
            if ((op != Operator.Add && op != Operator.Subtract) ||
                _code.GetExpressionType(left) != FlowValueType.Int32 ||
                _code.GetExpressionType(right) != FlowValueType.Int32) return false;
            EmitInt32Value(left);
            EmitInt32Value(right);
            _il.Emit(op == Operator.Add ? OpCodes.Add_Ovf : OpCodes.Sub_Ovf);
            return true;
        }

        private void ConvertBoundaryToLocal(LocalSlotId slot, StackValueKind kind)
        {
            if (TryGetCapturedIndex(slot, out _))
            {
                ConvertToDatum(kind);
                return;
            }
            switch (_code.GetLocalType(slot))
            {
                case FlowValueType.Int32: ConvertStackToInt32(kind); break;
                case FlowValueType.UInt32: ConvertStackToUInt32(kind); break;
                case FlowValueType.Int64: ConvertStackToInt64(kind); break;
                case FlowValueType.UInt64: ConvertStackToUInt64(kind); break;
                case FlowValueType.Number:
                    if (_code.UsesWideIntegerStorage(slot)) ConvertStackToIntegerNumber(kind);
                    else ConvertStackToNumber(kind);
                    break;
                case FlowValueType.Boolean: ConvertStackToBoolean(kind); break;
                case FlowValueType.String:
                    if (kind != StackValueKind.String)
                    {
                        ConvertToDatum(kind);
                        _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.GetStringValue)));
                    }
                    break;
                default:
                    if (!FlowValueTypeFacts.IsPackedArray(_code.GetLocalType(slot)))
                    {
                        ConvertToDatum(kind);
                        if (_locals[slot.Value].LocalType != typeof(ScriptDatum))
                        {
                            _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.GetNullableNativeObject))
                                .MakeGenericMethod(_locals[slot.Value].LocalType));
                        }
                    }
                    break;
            }
        }

        private bool TryEmitContractCompound(CompoundExpression expression, BoundName binding, out StackValueKind kind)
        {
            kind = StackValueKind.Datum;
            var contract = GetBindingContract(binding);
            if (contract == null) return false;
            ValidateBoundary(expression, contract);
            var expected = FlowValueTypeFacts.FromCheckedTypeName(contract.Name);
            var right = _code.GetExpressionType(expression.Right);
            var direct = binding.IsLocal && _code.GetLocalType(binding.Local) == expected &&
                !TryGetCapturedIndex(binding.Local, out _);
            if (direct && expected is FlowValueType.Int64 or FlowValueType.UInt64 && right == expected)
                return false;
            if ((direct || IsModuleBinding(binding)) && FlowValueTypeFacts.IsNumberCompatible(right) &&
                expected is FlowValueType.Number or FlowValueType.Int32 or FlowValueType.UInt32)
            {
                if (!direct)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, binding.Name);
                }
                if (expected == FlowValueType.Int32 &&
                    TryEmitCheckedAddSubtract(expression.Operator.SimplerOperator, expression.Left, expression.Right))
                    kind = StackValueKind.Int32;
                else
                {
                    EmitNumericBinary(expression.Operator.SimplerOperator, expression.Left, expression.Right);
                    kind = StackValueKind.Number;
                    if (expected == FlowValueType.Int32)
                    {
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt32Number);
                        kind = StackValueKind.Int32;
                    }
                    else if (expected == FlowValueType.UInt32)
                    {
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt32Number);
                        kind = StackValueKind.UInt32;
                    }
                }
                if (direct)
                {
                    _il.Emit(OpCodes.Dup);
                    if (expected == FlowValueType.Number) EmitStoreNumberLocal(binding.Local, kind);
                    else EmitStoreLocalFromStack(binding.Local);
                }
                else
                {
                    ConvertToDatum(kind);
                    EmitScopeAccess(binding, write: true);
                    kind = StackValueKind.Datum;
                }
                return true;
            }
            var result = DeclareLocal(typeof(ScriptDatum));
            EmitDatum(expression.Left);
            EmitDatum(expression.Right);
            _il.Emit(OpCodes.Call, GetDynamicBinary(expression.Operator.SimplerOperator));
            _il.Emit(OpCodes.Stloc, result);
            EmitStoreBoundName(binding, result);
            _il.Emit(OpCodes.Ldloc, result);
            return true;
        }
    }
}
