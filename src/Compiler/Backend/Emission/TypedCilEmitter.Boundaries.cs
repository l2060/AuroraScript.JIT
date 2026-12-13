using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Analysis;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private void EmitStructuralCheck(TypeDeclaration shape)
        {
            var plan = _session.CompileSession.Structures[shape];
            // Leave the original value on the stack. Only the traversal's
            // receiver changes when a nested field is visited.
            var value = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, value);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, value);
            EmitInt32(plan.Index);
            _il.Emit(OpCodes.Call, GetShapeCheck(plan));
        }

        private MethodInfo GetShapeCheck(StructurePlan plan)
        {
            var key = plan.Group?[0] ?? plan;
            var checks = _session.ShapeChecks;
            if (checks.TryGetValue(key, out var method)) return method;
            var definition = _session.Builder.DefineMethod(_module.Source.FullPath,
                key.Type.Name.Value + "$check" + checks.Count, typeof(void),
                [typeof(ScriptContext), typeof(ScriptDatum), typeof(int)]);
            checks.Add(key, definition.Method);
            var previous = _il;
            _il = definition.IL;
            try { EmitShapeBody(key); }
            finally { _il = previous; }
            return definition.Method;
        }

        private void EmitShapeBody(StructurePlan root)
        {
            var dynamicReads = _il.DeclareLocal(typeof(int));
            var resume = _il.DefineLabel();
            var group = root.Group;
            var entries = group == null ? null : new Label[group.Count];
            LocalBuilder traversal = null, child = null;
            List<Label> returns = null;
            if (group != null)
            {
                traversal = _il.DeclareLocal(typeof(StructureTraversal));
                for (var i = 0; i < entries.Length; i++) entries[i] = _il.DefineLabel();
                if (entries.Length > 1)
                {
                    _il.Emit(OpCodes.Ldarg_2);
                    _il.Emit(OpCodes.Switch, entries);
                }
            }

            for (var index = 0; index < (group?.Count ?? 1); index++)
            {
                _session.CompileSession.CancellationToken.ThrowIfCancellationRequested();
                var plan = group?[index] ?? root;
                var shape = plan.Type;
                if (entries != null) _il.MarkLabel(entries[index]);
                _il.Emit(OpCodes.Ldarg_1);
                _session.Builder.LoadStringConstant(_il, shape.Range.FileName + ":" + shape.Name.Value);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.EnterStructure);
                _il.Emit(OpCodes.Brfalse, resume);
                if (plan.TrackIdentity)
                {
                    _il.Emit(OpCodes.Ldloca, traversal);
                    _il.Emit(OpCodes.Ldarg_1);
                    EmitInt32(index);
                    _il.Emit(OpCodes.Call, typeof(StructureTraversal).GetMethod(nameof(StructureTraversal.Visit)));
                    _il.Emit(OpCodes.Brfalse, resume);
                }

                var scope = shape.Parent as ModuleDeclaration ?? _module.Declaration;
                for (var i = 0; i < shape.Fields.Count; i++)
                {
                    var field = shape.Fields[i];
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, field.Name.Value);
                    _il.Emit(OpCodes.Ldloca, dynamicReads);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReadStructuralField);
                    if (plan.Children?[i] is not { } nested)
                    {
                        EmitNonStructuralBoundary(field.Type, scope, materializeCallable: false);
                        _il.Emit(OpCodes.Pop);
                        continue;
                    }

                    // Descend before reading later fields. A tail edge needs no return frame.
                    if (i + 1 == shape.Fields.Count)
                    {
                        _il.Emit(OpCodes.Starg_S, (byte)1);
                        _il.Emit(OpCodes.Br, entries[nested.Index]);
                        break;
                    }
                    child ??= _il.DeclareLocal(typeof(ScriptDatum));
                    returns ??= new();
                    _il.Emit(OpCodes.Stloc, child);
                    _il.Emit(OpCodes.Ldloca, traversal);
                    _il.Emit(OpCodes.Ldarg_1);
                    EmitInt32(returns.Count);
                    _il.Emit(OpCodes.Call, typeof(StructureTraversal).GetMethod(nameof(StructureTraversal.Push)));
                    _il.Emit(OpCodes.Ldloc, child);
                    _il.Emit(OpCodes.Starg_S, (byte)1);
                    _il.Emit(OpCodes.Br, entries[nested.Index]);
                    var next = _il.DefineLabel();
                    returns.Add(next);
                    _il.MarkLabel(next);
                }
                if (index + 1 < group?.Count && plan.Children?[^1] == null)
                    _il.Emit(OpCodes.Br, resume);
            }
            _il.MarkLabel(resume);
            if (returns != null)
            {
                _il.Emit(OpCodes.Ldloca, traversal);
                _il.Emit(OpCodes.Ldarga_S, (byte)1);
                _il.Emit(OpCodes.Call, typeof(StructureTraversal).GetMethod(nameof(StructureTraversal.Resume)));
                _il.Emit(OpCodes.Switch, returns.ToArray());
            }
            _il.Emit(OpCodes.Ret);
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

        private TypeReference GetBindingContract(BoundName binding) => TypeReferenceFacts.GetBindingContract(_module, _function, binding);

        private FunctionPlan GetKnownFunction(Expression operand)
        {
            while (operand is GroupExpression { Expressions.Count: 1 } group) operand = group.Expression;
            FunctionPlan target = null;
            if (operand is LambdaExpression lambda) _module.TryGetFunction(lambda.Function, out target);
            if (operand is NameExpression name)
            {
                var binding = _code.GetName(name);
                if (binding.DirectFunction.IsValid)
                    target = _module.Functions[_module.GetFunctionIndex(binding.DirectFunction)];
                else if (binding.ModuleSymbol.IsValid)
                    _module.TryGetFunction(_module.Symbols[binding.ModuleSymbol].Declaration, out target);
            }
            return target is { IsReassigned: false } ? target : null;
        }

        private void ValidateCallBoundary(FunctionCallExpression call)
        {
            var target = GetKnownFunction(call.Target);
            if (target == null) _function.ImportedNativeCalls.TryGetValue(call, out target);
            if (target == null || target.IsReassigned || call.HasSpread) return;
            var fixedCount = target.Declaration.Parameters.Count - (target.HasRestParameter ? 1 : 0);
            for (var i = 0; i < Math.Min(call.Arguments.Count, fixedCount); i++)
                ValidateBoundary(call.Arguments[i], target.Declaration.Parameters[i].DeclaredType);
        }

        private void ValidateBoundary(Expression value, TypeReference target)
        {
            if (target == null || value == null) return;
            if (TypeReferenceFacts.TryGetFunctionType(_module.Declaration, target, out var signature) &&
                signature.IsStrong && GetKnownFunction(value) is { } function)
                CallableContractAnalyzer.ValidateCompatibility(value, function, signature);
            if (value is MapExpression map && TypeReferenceFacts.TryGetCustomType(_module.Declaration, target, out var shape))
            {
                // Only the last explicit value can be known, and a spread can replace any preceding field.
                foreach (var field in shape.Fields)
                {
                    if (field.Type.Declaration is not (FunctionTypeDeclaration or TypeDeclaration)) continue;
                    for (var i = map.Entries.Count - 1; i >= 0; i--)
                    {
                        var entry = map.Entries[i];
                        if (entry is SpreadExpression) break;
                        if (GetMapEntryKey(entry) != field.Name.Value) continue;
                        ValidateBoundary(GetMapEntryValue(entry), field.Type);
                        break;
                    }
                }
            }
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
            if (TypeReferenceFacts.TryGetCustomType(scope, target, out var shape))
                EmitStructuralCheck(shape);
            else
                EmitNonStructuralBoundary(target, scope, materializeCallable);
        }

        private void EmitNonStructuralBoundary(TypeReference target, ModuleDeclaration scope, bool materializeCallable)
        {
            if (FlowValueTypeFacts.TryGetCheckedType(target.Name, out var checkedType))
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(checkedType));
                return;
            }
            if (TypeReferenceFacts.TryGetFunctionType(scope, target, out var callable))
            {
                if (callable.IsStrong) EmitCallableView(callable, materializeCallable);
                else _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckCallable)));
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
            throw new InvalidOperationException($"Unresolved type contract '{target.DisplayName}'.");
        }

        private StackValueKind EmitBoundary(Expression value, TypeReference target, bool materializeCallable = true)
        {
            ValidateBoundary(value, target);
            if (FlowValueTypeFacts.TryGetCheckedType(target.Name, out var builtin))
            {
                var type = FlowValueTypeFacts.FromCheckedType(builtin);
                if (value != null && TryEmitProvenCheck(value, type, out var proven)) return proven;
                EmitDatumOrNull(value);
                return EmitBuiltinBoundary(builtin, type);
            }

            // A local with the same declaration is checked on entry and every store.
            // Keep the original target for typed calls and bind a view only on escape.
            if (value is NameExpression name && target.Declaration is FunctionTypeDeclaration { IsStrong: true } &&
                _code.GetName(name) is { IsLocal: true } binding && target.RefersToSameType(GetBindingContract(binding)))
                return EmitName(name, materializeCallable);

            EmitDatumOrNull(value);
            EmitDatumBoundary(target, materializeCallable: materializeCallable);
            return StackValueKind.Datum;
        }

        private StackValueKind EmitDatumBoundaryValue(TypeReference target, bool materializeCallable = true)
        {
            if (FlowValueTypeFacts.TryGetCheckedType(target.Name, out var builtin))
                return EmitBuiltinBoundary(builtin, FlowValueTypeFacts.FromCheckedType(builtin));

            EmitDatumBoundary(target, materializeCallable: materializeCallable);
            return StackValueKind.Datum;
        }

        private StackValueKind EmitBuiltinBoundary(CheckedType builtin, FlowValueType type)
        {
            if (TypedRuntimeMetadata.GetIntegerCheck(type) is { } check)
            {
                _il.Emit(OpCodes.Call, check);
                return GetScalarStackKind(type);
            }
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(builtin));
            return EmitCheckedDatumConversion(type);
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
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetStringValue);
                    }
                    break;
                default:
                    if (!FlowValueTypeFacts.IsPackedArray(_code.GetLocalType(slot)))
                    {
                        ConvertToDatum(kind);
                        if (_locals[slot.Value].LocalType != typeof(ScriptDatum))
                        {
                            _il.Emit(OpCodes.Call, _session.GetNativeExtractor(_locals[slot.Value].LocalType));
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
