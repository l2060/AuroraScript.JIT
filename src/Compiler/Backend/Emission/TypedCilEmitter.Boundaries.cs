using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Analysis;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Types;
using AuroraScript.Tokens;
using System;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private void EmitStructuralCheck(TypeDeclaration shape)
        {
            EmitDescriptor(_session.CompileSession.Structures[shape]);
            _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.Check)));
        }

        private TypeReference GetStructuralFieldType(GetPropertyExpression property)
        {
            return TryGetStaticPropertyName(property.Property, out var name)
                ? GetStructuralFieldType(property.Object, name) : null;
        }

        private TypeReference GetStructuralFieldType(Expression owner, string name) => _code.GetFieldContract(_module, owner, name);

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
            if (operand is GetPropertyExpression) return _code.GetImportedFunction(_module, operand);
            return target is { IsReassigned: false } ? target : null;
        }

        private void ValidateCallBoundary(FunctionCallExpression call)
        {
            var target = GetKnownFunction(call.Target);
            if (target == null || call.HasSpread) return;
            var fixedCount = target.Declaration.Parameters.Count - (target.HasRestParameter ? 1 : 0);
            for (var i = 0; i < Math.Min(call.Arguments.Count, fixedCount); i++)
                ValidateBoundary(call.Arguments[i], target.Declaration.Parameters[i].DeclaredType);
        }

        private FlowValueType GetDocumentInputType(Expression value)
        {
            // A generic call site can lose the return representation. Its declared
            // contract still rules out incompatible field initializers.
            var contract = value switch
            {
                FunctionCallExpression call => GetKnownFunction(call.Target)?.Declaration.ReturnType,
                NameExpression name => GetBindingContract(_code.GetName(name)),
                GetPropertyExpression property => GetStructuralFieldType(property),
                _ => null
            };
            var declared = TypeReferenceFacts.GetFlowType(_module.Declaration, contract, _session.CompileSession.HostExports);
            return declared == FlowValueType.None ? _code.GetExpressionType(value) : declared;
        }

        private void ValidateBoundary(Expression value, TypeReference target)
        {
            if (target == null || value == null) return;
            if (TypeReferenceFacts.TryGetFunctionType(_module.Declaration, target, out var signature) &&
                signature.IsStrong && GetKnownFunction(value) is { } function)
                CallableContractAnalyzer.ValidateCompatibility(value, function, signature);
            if (target.Declaration is TypeDeclaration shape)
                ValidateScriptValue(value, shape, assertion: false);
            var expected = TypeReferenceFacts.GetFlowType(_module.Declaration, target, _session.CompileSession.HostExports, out var native);
            var actual = _typedDocumentPath != null ? GetDocumentInputType(value) : _code.GetPossibleValueTypes(value);
            if (_typedDocumentPath != null && native != null)
            {
                var source = _code.GetNativeObjectType(value);
                if (value is MapExpression || _code.GetStructuralType(value) != null ||
                    source != null && !native.ClrType.IsAssignableFrom(source.ClrType) &&
                    !source.ClrType.IsAssignableFrom(native.ClrType))
                    throw new AuroraCompilationException(AuroraCompilationStage.Emission, value,
                        $"TDoc type mismatch at {_typedDocumentPath}: expected {target.DisplayName}, actual {source?.TypeName ?? "Object"}.", "AS2108");
            }
            if (actual == FlowValueType.None || expected == FlowValueType.None) return;
            if (!FlowValueTypeFacts.CanAssign(expected, actual))
                throw new AuroraCompilationException(AuroraCompilationStage.Emission, value,
                    (_typedDocumentPath == null ? "Type mismatch" : $"TDoc type mismatch at {_typedDocumentPath}") +
                    $": expected {target.DisplayName}, actual {(_typedDocumentPath == null ? _code.GetExpressionType(value) : actual)}.", "AS2108");
            if (TypedDocumentLiteralConstants.TryGetNumber(value, out var number) &&
                (target.Name == "float32" && double.IsFinite(number) && !float.IsFinite((float)number) ||
                 NarrowIntegerInfo.For(target.Name) is { } narrow && !narrow.Accepts(number) ||
                 expected == FlowValueType.Int32 && !TypeCheckOps.IsInt32(number) ||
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
                if (native.Plain != null)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckNativeReference),
                        BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(native.ClrType));
                }
                else _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckNativeObject)).MakeGenericMethod(native.ClrType));
                return;
            }
            if (TypeReferenceFacts.TryGetClrType(_session.CompileSession.HostExports, target, out var clr))
            {
                _il.Emit(OpCodes.Call, typeof(ClrDirectOps).GetMethod(nameof(ClrDirectOps.CheckInstance)).MakeGenericMethod(clr));
                return;
            }
            throw new InvalidOperationException($"Unresolved type contract '{target.DisplayName}'.");
        }

        private StackValueKind EmitBoundary(Expression value, TypeReference target, StackValueKind preferred,
            bool materializeCallable = true, bool assertion = false)
        {
            if (target.Declaration is TypeDeclaration shape && value != null)
            {
                bool proven = ValidateScriptValue(value, shape, assertion);
                EmitDatum(value);
                if (!proven) EmitStructuralCheck(shape);
                else if (assertion) _observer?.Site(_function, EmissionSite.ProvenAssertion, value, target.DisplayName);
                return StackValueKind.Datum;
            }
            ValidateBoundary(value, target);
            if (FlowValueTypeFacts.TryGetCheckedType(target.Name, out var builtin))
            {
                var type = FlowValueTypeFacts.FromCheckedType(builtin);
                if (builtin == CheckedType.Number && value != null &&
                    (FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(value)) || HasCheckedContract(value, target)))
                    return EmitExpression(value, preferred);
                if (value != null && builtin == CheckedType.Float32)
                {
                    if (HasCheckedContract(value, target)) return EmitExpression(value, preferred);
                    var (source, check) = Float32ArgumentCheck(value);
                    EmitUncheckedArgument(value, source);
                    if (source == typeof(ScriptDatum) && preferred == StackValueKind.Datum)
                        return EmitBuiltinBoundary(builtin, type, preferred);
                    _il.Emit(OpCodes.Call, check);
                    return StackValueKind.Number;
                }
                if (value != null && NarrowIntegerInfo.For(builtin) is { } narrow)
                {
                    if (preferred != StackValueKind.Datum || FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(value)))
                        return EmitNarrowInteger(value, narrow);
                    EmitDatum(value);
                    _il.Emit(OpCodes.Call, narrow.Check);
                    return StackValueKind.Datum;
                }
                if (value != null)
                {
                    if (preferred == StackValueKind.Object && builtin == CheckedType.Array &&
                        TypeReferenceFacts.TryGetNativeObject(_session.CompileSession.HostExports, target, out var array))
                    {
                        EmitNativeObjectReference(value, array);
                        return StackValueKind.Object;
                    }
                    if ((preferred == StackValueKind.Datum || type == FlowValueType.Object) &&
                        CanForwardDatum(value, target, type))
                    {
                        EmitDatum(value);
                        return StackValueKind.Datum;
                    }
                    if (FlowValueTypeFacts.IsPackedArray(type))
                    {
                        if (preferred != StackValueKind.Datum)
                            return EmitPackedBoundary(value, type, PackedDestination(type, preferred));

                        var kind = EmitExpression(value, StackValueKind.Datum);
                        ConvertToDatum(kind);
                        if (!IsPackedStackKind(kind) || TypedRuntimeMetadata.PackedArray(kind).Type != type)
                            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(builtin));
                        return StackValueKind.Datum;
                    }
                    if (builtin == CheckedType.Float64 && preferred != StackValueKind.Int32 &&
                        _code.GetExpressionType(value) == FlowValueType.Int32)
                    {
                        EmitNumber(value);
                        return StackValueKind.Number;
                    }
                    if (TryEmitProvenCheck(value, type, out var proven)) return proven;
                }
                EmitDatumOrNull(value);
                return EmitBuiltinBoundary(builtin, type, preferred);
            }

            if (value != null && TypeReferenceFacts.TryGetNativeObject(_session.CompileSession.HostExports, target, out var native))
            {
                if (preferred == NativeReferenceKind(native))
                {
                    EmitNativeObjectReference(value, native);
                    return preferred;
                }
                var kind = EmitExpression(value, StackValueKind.Datum);
                ConvertToDatum(kind);
                if (!(kind == NativeReferenceKind(native) && IsNativeAssignable(value, native)) &&
                    !HasCheckedContract(value, target))
                    EmitDatumBoundary(target);
                return StackValueKind.Datum;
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

        private bool FitsNarrowInteger(Expression value, NarrowIntegerInfo narrow) =>
            _code.TryGetIntegerRange(value, out var range) && range.Min >= narrow.Min && range.Max <= narrow.Max;

        private StackValueKind EmitNarrowInteger(Expression value, NarrowIntegerInfo narrow)
        {
            if (FitsNarrowInteger(value, narrow)) EmitInt32Value(value);
            else
            {
                var (source, check) = NarrowArgumentCheck(value, narrow);
                EmitUncheckedArgument(value, source);
                _il.Emit(OpCodes.Call, check);
            }
            return StackValueKind.Int32;
        }

        private bool CanForwardDatum(Expression value, TypeReference target, FlowValueType type)
        {
            var actual = _code.GetExpressionType(value);
            // Only uint32 shares the float64 tag. int32 needs a tag change.
            if (actual == type && (FlowValueTypeFacts.IsNumeric(type) ||
                type is FlowValueType.Boolean or FlowValueType.String)) return true;
            if (type == FlowValueType.Number && actual == FlowValueType.UInt32) return true;
            return HasCheckedContract(value, target);
        }

        // Only persistent contracts and explicit checks can prove a forwarded
        // datum. A flow prediction or a mutable untyped binding cannot.
        private bool HasCheckedContract(Expression value, TypeReference target)
        {
            while (value is GroupExpression { Expressions.Count: > 0 } group) value = group.Expressions[^1];
            var source = value switch
            {
                CheckExpression check when check is not NumericCastExpression => check.AssertedType,
                NameExpression name => GetBindingContract(_code.GetName(name)),
                FunctionCallExpression call when TryGetNativeCall(call, out var callee, out _) =>
                    callee.Declaration.ReturnType,
                FunctionCallExpression call when _code.TryGetCallableType(_module, call.Target, out var signature, out _) &&
                    signature.IsStrong => signature.ReturnType,
                GetPropertyExpression field => GetStructuralFieldType(field),
                GetElementExpression { Index: LiteralExpression { Token: StringToken key } } field =>
                    GetStructuralFieldType(field.Object, key.Value),
                _ => null
            };
            return target.RefersToSameType(source);
        }

        private void EmitLocalBoundary(LocalSlotId slot, Expression value, TypeReference contract, bool materializeCallable)
        {
            var destination = GetLocalStackKind(slot);
            var kind = EmitBoundary(value, contract, destination, materializeCallable);
            ConvertBoundaryToLocal(slot, kind);
        }

        private StackValueKind EmitDatumBoundaryValue(TypeReference target, StackValueKind preferred,
            bool materializeCallable = true)
        {
            if (FlowValueTypeFacts.TryGetCheckedType(target.Name, out var builtin))
                return EmitBuiltinBoundary(builtin, FlowValueTypeFacts.FromCheckedType(builtin), preferred);

            if (preferred is StackValueKind.Object or StackValueKind.NativeObject &&
                TypeReferenceFacts.TryGetNativeObject(_session.CompileSession.HostExports, target, out var native))
            {
                EmitArgumentCheck(_il, _session.GetNativeExtractor(native.ClrType));
                return NativeReferenceKind(native);
            }
            EmitDatumBoundary(target, materializeCallable: materializeCallable);
            return StackValueKind.Datum;
        }

        private StackValueKind EmitBuiltinBoundary(CheckedType builtin, FlowValueType type, StackValueKind preferred)
        {
            if (preferred == StackValueKind.Datum || builtin == CheckedType.Number)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(builtin));
                return StackValueKind.Datum;
            }
            if (builtin == CheckedType.Float32)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckFloat32Value);
                return StackValueKind.Number;
            }
            if (NarrowIntegerInfo.For(builtin) is { } narrow)
            {
                _il.Emit(OpCodes.Call, narrow.Read);
                return StackValueKind.Int32;
            }
            if (preferred == StackValueKind.Object && builtin == CheckedType.Array)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckArrayValue);
                return StackValueKind.Object;
            }
            // Both packed extractors perform the exact nullable type check.
            if (FlowValueTypeFacts.IsPackedArray(type)) return EmitCheckedDatumConversion(type, preferred);
            if (TypedRuntimeMetadata.GetScalarCheck(type) is { } check)
            {
                _il.Emit(OpCodes.Call, check);
                return GetScalarStackKind(type);
            }
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(builtin));
            return EmitCheckedDatumConversion(type);
        }

        private StackValueKind PackedDestination(FlowValueType type, StackValueKind preferred) =>
            IsPackedStackKind(preferred) && TypedRuntimeMetadata.PackedArray(preferred).Type == type
                ? preferred : GetPackedLocalStackKind(type);

        // ldlen, ldelem and stelem never publish the buffer. Only an escaping
        // native reference needs the wrapper identity table.
        private FieldInfo EmitPackedReceiver(Expression receiver, FlowValueType type)
        {
            var packed = TypedRuntimeMetadata.PackedArray(type);
            var kind = EmitExpression(receiver, receiver is NewExpression ? packed.BufferKind : packed.WrapperKind);
            if (kind == packed.BufferKind) return null;
            if (kind != packed.WrapperKind)
            {
                ConvertToDatum(kind);
                _il.Emit(OpCodes.Call, GetPackedToWrapperMethod(type, typeof(ScriptDatum)));
            }
            // Defer a nullable wrapper's ldfld until the index and any RHS
            // have run. The CLR faults on dereference without a per-access branch.
            if (!_code.Expressions.IsNonNull(receiver)) return packed.Items;
            _il.Emit(OpCodes.Ldfld, packed.Items);
            return null;
        }

        private void EmitDeferredPackedStorage(FieldInfo items)
        {
            if (items == null) return;
            var index = DeclareLocal(typeof(int));
            _il.Emit(OpCodes.Stloc, index);
            _il.Emit(OpCodes.Ldfld, items);
            _il.Emit(OpCodes.Ldloc, index);
        }

        private StackValueKind EmitPackedBoundary(Expression value, FlowValueType type, StackValueKind destination)
        {
            if (_code.GetExpressionType(value) == FlowValueType.Null)
            {
                EmitKnownNullEffects(value);
                _il.Emit(OpCodes.Ldnull);
                return destination;
            }
            var kind = EmitExpression(value, destination);
            if (kind == destination) return kind;
            var packed = TypedRuntimeMetadata.PackedArray(type);
            if (kind == packed.WrapperKind)
                _il.Emit(OpCodes.Call, GetPackedToStorageMethod(type, packed.Items.DeclaringType));
            else if (kind == StackValueKind.Object && destination == packed.WrapperKind)
                _il.Emit(OpCodes.Call, GetPackedToWrapperMethod(type, typeof(ScriptObject)));
            else
            {
                ConvertToDatum(kind);
                return EmitCheckedDatumConversion(type, destination);
            }
            return destination;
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
            var destination = GetLocalStackKind(slot);
            if (kind == destination) return;
            if (destination == StackValueKind.Datum)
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
                            EmitArgumentCheck(_il, _session.GetNativeExtractor(_locals[slot.Value].LocalType));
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
                if (contract.Name == "float32")
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.RoundFloat32);
                if (NarrowIntegerInfo.For(contract.Name) is { } narrow)
                    _il.Emit(OpCodes.Call, narrow.FromInt32);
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
