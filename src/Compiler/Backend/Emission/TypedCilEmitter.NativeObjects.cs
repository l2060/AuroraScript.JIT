using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    /// <summary>
    /// Direct CIL for host native instances. Once the typed analyzer proves a receiver
    /// holds a generated <c>IAuroraNativeInstance</c>, member access bypasses the dynamic
    /// property protocol and binds straight to the CLR field, method, or constructor.
    /// </summary>
    internal sealed partial class TypedCilEmitter
    {
        private bool TryGetNativeIndexer(Expression receiver, Expression index, out HostNativeObjectDescriptor owner)
        {
            owner = _code.GetNativeObjectType(receiver);
            return owner?.IndexGetter != null && owner.IndexSetter != null &&
                FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(index));
        }

        private StackValueKind EmitNativeIndexRead(Expression receiver, Expression index, HostNativeObjectDescriptor owner)
        {
            if (_code.Expressions.IsNonNull(receiver))
            {
                EmitNativeReceiver(receiver, owner);
                EmitArrayIndex(index);
            }
            else
            {
                EmitNativeIndexTarget(receiver, index, owner, out var instance, out var offset);
                EmitNativeIndexCheck(instance, offset, write: false);
                _il.Emit(OpCodes.Ldloc, instance);
                _il.Emit(OpCodes.Ldloc, offset);
            }
            _il.Emit(OpCodes.Callvirt, owner.IndexGetter);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckVisible);
            return StackValueKind.Datum;
        }

        private void EmitNativeIndexTarget(Expression receiverExpression, Expression indexExpression,
            HostNativeObjectDescriptor owner, out LocalBuilder receiver, out LocalBuilder index)
        {
            receiver = DeclareLocal(owner.ClrType);
            index = DeclareLocal(typeof(int));
            EmitNativeReceiver(receiverExpression, owner);
            _il.Emit(OpCodes.Stloc, receiver);
            EmitArrayIndex(indexExpression);
            _il.Emit(OpCodes.Stloc, index);
        }

        private StackValueKind EmitNativeIndexWrite(
            SetElementExpression expression,
            HostNativeObjectDescriptor owner,
            bool materializeValue)
        {
            if (owner.ClrType == typeof(ScriptArray) && _code.Expressions.IsNonNull(expression.Object) && !materializeValue &&
                CanEmitDirectStackOperand(expression.Object) &&
                IsNativeIndex(expression.Index) && CanEmitDirectStackOperand(expression.Index) &&
                CanEmitDirectStackOperand(expression.Value))
            {
                EmitNativeReceiver(expression.Object, owner);
                EmitArrayIndex(expression.Index);
                EmitDirectDatumOperand(expression.Value);
                _il.Emit(OpCodes.Callvirt, owner.IndexSetter);
                return StackValueKind.Void;
            }

            var receiver = DeclareLocal(owner.ClrType);
            EmitNativeReceiver(expression.Object, owner);
            _il.Emit(OpCodes.Stloc, receiver);
            var raw = SaveIndex(expression.Index, out var kind);
            var value = DeclareLocal(typeof(Runtime.ScriptDatum));
            EmitDatum(expression.Value);
            _il.Emit(OpCodes.Stloc, value);
            var index = DeclareLocal(typeof(int));
            _il.Emit(OpCodes.Ldloc, raw);
            EmitIndexConversion(kind);
            _il.Emit(OpCodes.Stloc, index);
            EmitNativeIndexStore(owner, receiver, index, value, _code.Expressions.IsNonNull(expression.Object));
            _il.Emit(OpCodes.Ldloc, value);
            return StackValueKind.Datum;
        }

        private bool CanEmitDirectStackOperand(Expression expression)
        {
            switch (expression)
            {
                case NameExpression name:
                    return _code.GetName(name).IsLocal;
                case LiteralExpression:
                    return true;
                case UnaryExpression unary when unary.Operator == Operator.Negate:
                    return CanEmitDirectStackOperand(unary.Expression);
                case GetElementExpression element:
                    if (!CanEmitDirectStackOperand(element.Object) ||
                        !CanEmitDirectStackOperand(element.Index))
                    {
                        return false;
                    }
                    if (TryGetNativeIndexer(element.Object, element.Index, out _))
                    {
                        return true;
                    }
                    var type = _code.GetExpressionType(element.Object);
                    return FlowValueTypeFacts.IsPackedArray(type) &&
                        FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(element.Index));
                default:
                    return false;
            }
        }

        private void EmitDirectDatumOperand(Expression expression)
        {
            if (expression is GetElementExpression element)
            {
                if (TryGetNativeIndexer(element.Object, element.Index, out var nativeOwner))
                {
                    EmitNativeIndexRead(element.Object, element.Index, nativeOwner);
                    return;
                }
                var type = _code.GetExpressionType(element.Object);
                if (FlowValueTypeFacts.IsPackedArray(type) &&
                    FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(element.Index)))
                {
                    var kind = EmitPackedGetElement(element.Object, element.Index, type);
                    ConvertToDatum(kind);
                    return;
                }
            }
            EmitDatum(expression);
        }

        private void EmitNativeIndexCheck(LocalBuilder receiver, LocalBuilder index, bool write)
        {
            _il.Emit(OpCodes.Ldloc, receiver);
            _il.Emit(OpCodes.Ldloc, index);
            if (!typeof(ScriptObject).IsAssignableFrom(receiver.LocalType))
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckPlainIndex);
                return;
            }
            EmitInt32(write ? 1 : 0);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckNativeIndex);
        }

        private void EmitNativeIndexStore(HostNativeObjectDescriptor owner,
            LocalBuilder receiver, LocalBuilder index, LocalBuilder value, bool nonNull)
        {
            if (!nonNull) EmitNativeIndexCheck(receiver, index, write: true);
            _il.Emit(OpCodes.Ldloc, receiver);
            if (nonNull && owner.Plain == null && receiver.LocalType != typeof(ScriptArray)) EmitWritableCheck();
            _il.Emit(OpCodes.Ldloc, index);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Callvirt, owner.IndexSetter);
        }

        private StackValueKind EmitNativeIndexCompound(CompoundExpression expression,
            GetElementExpression element, Operator op, HostNativeObjectDescriptor owner)
        {
            EmitNativeIndexTarget(element.Object, element.Index, owner, out var receiver, out var index);
            if (!_code.Expressions.IsNonNull(element.Object)) EmitNativeIndexCheck(receiver, index, write: false);
            _il.Emit(OpCodes.Ldloc, receiver);
            _il.Emit(OpCodes.Ldloc, index);
            _il.Emit(OpCodes.Callvirt, owner.IndexGetter);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckVisible);
            EmitDatum(expression.Right);
            _il.Emit(OpCodes.Call, GetDynamicBinary(op));
            var value = DeclareLocal(typeof(Runtime.ScriptDatum));
            _il.Emit(OpCodes.Stloc, value);
            EmitNativeIndexStore(owner, receiver, index, value, nonNull: true);
            _il.Emit(OpCodes.Ldloc, value);
            return StackValueKind.Datum;
        }

        private bool TryGetNativeField(
            Expression receiver,
            string memberName,
            out HostNativeObjectDescriptor owner,
            out HostNativeFieldDescriptor field)
        {
            owner = _code.GetNativeObjectType(receiver);
            if (owner == null || !owner.TryGetField(memberName, out field))
            {
                field = null;
                return false;
            }
            return IsDirectFieldKind(field.Kind);
        }

        private static bool IsDirectFieldKind(AuroraExportValueKind kind)
        {
            return kind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject or AuroraExportValueKind.Number or AuroraExportValueKind.Float32 or
                AuroraExportValueKind.Int8 or AuroraExportValueKind.UInt8 or
                AuroraExportValueKind.Int16 or AuroraExportValueKind.UInt16 or
                AuroraExportValueKind.UInt32 or AuroraExportValueKind.Int32 or
                AuroraExportValueKind.Boolean or
                AuroraExportValueKind.String;
        }

        private bool TryGetNativeMethodCall(
            FunctionCallExpression call,
            Expression receiver,
            string memberName,
            out HostNativeObjectDescriptor owner,
            out HostNativeMethodDescriptor method)
        {
            method = null;
            owner = _code.GetNativeObjectType(receiver);
            if (owner == null) return false;
            if (!_code.TryGetNativeCall(call, out method))
            {
                if (owner.TryGetMethod(memberName, out var candidate))
                    method = HostExportArgumentFacts.SelectNativeOverload(
                        candidate, call.Arguments, _code.HostArgumentType, _code.HostArgumentClrType);
                _code.SetNativeCall(call, method);
            }
            return method != null;
        }

        private bool TryGetNativeGetter(
            Expression receiver,
            string memberName,
            out HostNativeObjectDescriptor owner,
            out HostNativeMethodDescriptor getter)
        {
            owner = _code.GetNativeObjectType(receiver);
            if (owner == null || !owner.TryGetGetter(memberName, out getter))
            {
                getter = null;
                return false;
            }
            return true;
        }

        private bool TryGetNativeSetter(
            SetPropertyExpression expression,
            string memberName,
            out HostNativeObjectDescriptor owner,
            out HostNativeMethodDescriptor setter)
        {
            owner = _code.GetNativeObjectType(expression.Object);
            if (owner == null || !owner.TryGetSetter(memberName, out setter) ||
                setter.ParameterKinds.Length != 1 ||
                !CanStoreNative(expression.Value, setter.ParameterKinds[0], setter.GetScriptParameterType(0), owner))
            {
                setter = null;
                return false;
            }
            return true;
        }

        private void EmitNativeReceiver(
            Expression expression,
            HostNativeObjectDescriptor descriptor)
        {
            if (expression is NameExpression name && !_savedOperands.ContainsKey(expression))
            {
                var binding = _code.GetName(name);
                if (binding.IsLocal && GetLocalStackKind(binding.Local) == NativeReferenceKind(descriptor) &&
                    ReferenceEquals(
                        _code.GetLocalNativeObjectType(binding.Local),
                        descriptor))
                {
                    EmitLoadLocal(binding.Local);
                    return;
                }
            }

            EmitNativeObjectReference(expression, descriptor);
        }

        private static StackValueKind NativeReferenceKind(HostNativeObjectDescriptor descriptor) =>
            descriptor.Plain == null ? StackValueKind.Object : StackValueKind.NativeObject;

        private bool IsNativeAssignable(Expression expression, HostNativeObjectDescriptor target) =>
            _code.GetNativeObjectType(expression) is { } source &&
            (ReferenceEquals(source, target) || target.Plain != null && target.ClrType.IsAssignableFrom(source.ClrType));

        private void EmitNativeObjectReference(
            Expression expression,
            HostNativeObjectDescriptor descriptor)
        {
            var preferred = NativeReferenceKind(descriptor);
            var kind = EmitExpression(expression, preferred);
            if (kind == preferred && IsNativeAssignable(expression, descriptor))
            {
                return;
            }
            ConvertToDatum(kind);
            EmitArgumentCheck(_il, _session.GetNativeExtractor(descriptor.ClrType));
        }

        // A host may return an unselected annotated subclass even in a direct chain
        // that never passes through a Datum. Exact registered sealed results are free.
        private StackValueKind EmitNativeResult(AuroraExportValueKind kind, Type type)
        {
            if (kind == AuroraExportValueKind.NativeObject &&
                (!type.IsSealed || !_session.CompileSession.HostExports.TryGetNativeObject(type, out _)))
            {
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckPlainResult);
            }
            else if (kind == AuroraExportValueKind.Datum)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckVisible);
            }
            if (kind == AuroraExportValueKind.Float32) _il.Emit(OpCodes.Conv_R8);
            return GetNativeStackKind(kind);
        }

        // Keep the typed receiver on the stack for ldfld/stfld/callvirt.
        private void EmitWritableCheck()
        {
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.EnsureWritable);
        }

        private void CheckNativeMember(Expression receiver, string name, bool write = false)
        {
            var plain = _code.GetNativeObjectType(receiver)?.Plain != null;
            if (_code.Expressions.IsNonNull(receiver))
            {
                if (write && !plain) EmitWritableCheck();
                return;
            }
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldstr, name);
            _il.Emit(OpCodes.Call, plain ? TypedRuntimeMetadata.CheckPlainReceiver :
                write ? TypedRuntimeMetadata.CheckNativeWrite : TypedRuntimeMetadata.CheckNativeReceiver);
        }

        private StackValueKind EmitNativeFieldRead(
            Expression receiver,
            HostNativeObjectDescriptor owner,
            HostNativeFieldDescriptor field)
        {
            EmitNativeReceiver(receiver, owner);
            CheckNativeMember(receiver, field.MemberName);
            _il.Emit(OpCodes.Ldfld, field.Field);
            return EmitNativeResult(field.Kind, field.Field.FieldType);
        }

        private StackValueKind EmitNativeGetter(
            Expression receiver,
            HostNativeObjectDescriptor owner,
            HostNativeMethodDescriptor getter)
        {
            EmitNativeReceiver(receiver, owner);
            CheckNativeMember(receiver, getter.MemberName);
            if (getter.TakesContext)
            {
                _il.Emit(OpCodes.Ldarg_0);
            }
            _il.Emit(OpCodes.Callvirt, getter.Method);
            return EmitNativeResult(getter.ReturnKind, getter.Method.ReturnType);
        }

        private bool TryEmitNativeSetterWrite(
            SetPropertyExpression expression,
            string memberName,
            out StackValueKind kind)
        {
            kind = StackValueKind.Datum;
            if (!TryGetNativeSetter(expression, memberName, out var owner, out var setter))
            {
                return false;
            }

            var receiver = DeclareLocal(owner.ClrType);
            EmitNativeReceiver(expression.Object, owner);
            _il.Emit(OpCodes.Stloc, receiver);

            var parameterType = setter.GetScriptParameterType(0);
            var value = DeclareLocal(parameterType);
            EmitNativeStoreValue(expression.Value, setter.ParameterKinds[0], parameterType);
            _il.Emit(OpCodes.Stloc, value);

            _il.Emit(OpCodes.Ldloc, receiver);
            CheckNativeMember(expression.Object, setter.MemberName, write: true);
            if (setter.TakesContext)
            {
                _il.Emit(OpCodes.Ldarg_0);
            }
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Callvirt, setter.Method);
            _il.Emit(OpCodes.Ldloc, value);
            kind = GetNativeStackKind(setter.ParameterKinds[0]);
            return true;
        }

        private bool CanStoreNative(Expression value, AuroraExportValueKind kind, Type type, HostNativeObjectDescriptor owner)
        {
            var flow = _code.GetExpressionType(value);
            // Plain setters and fields use exact int32 checks even for a Number expression.
            return owner.Plain != null && kind == AuroraExportValueKind.Int32 && FlowValueTypeFacts.IsNumberCompatible(flow) ||
                HostExportArgumentFacts.CanPass(kind, type, flow, _code.GetNativeObjectType(value)?.ClrType);
        }

        private void EmitNativeStoreValue(Expression value, AuroraExportValueKind kind, Type type)
        {
            if (kind == AuroraExportValueKind.Int32 && _code.GetExpressionType(value) != FlowValueType.Int32)
                EmitCheckedInt32(value);
            else
                EmitHostExportArgument(value, kind, type);
        }

        /// <summary>
        /// Checks the value before storing it in a CLR field, including narrow integers.
        /// </summary>
        private bool TryEmitNativeFieldWrite(
            SetPropertyExpression expression,
            string memberName,
            out StackValueKind kind)
        {
            kind = StackValueKind.Datum;
            if (!TryGetNativeField(expression.Object, memberName, out var owner, out var field) ||
                field.IsReadOnly)
            {
                return false;
            }
            if (!CanStoreNative(expression.Value, field.Kind, field.Field.FieldType, owner))
            {
                return false;
            }

            var receiverLocal = DeclareLocal(owner.ClrType);
            EmitNativeReceiver(expression.Object, owner);
            _il.Emit(OpCodes.Stloc, receiverLocal);

            var valueLocal = DeclareLocal(field.Field.FieldType);
            EmitNativeStoreValue(expression.Value, field.Kind, field.Field.FieldType);
            _il.Emit(OpCodes.Stloc, valueLocal);

            _il.Emit(OpCodes.Ldloc, receiverLocal);
            CheckNativeMember(expression.Object, field.MemberName, write: true);
            _il.Emit(OpCodes.Ldloc, valueLocal);
            _il.Emit(OpCodes.Stfld, field.Field);
            _il.Emit(OpCodes.Ldloc, valueLocal);
            kind = GetNativeStackKind(field.Kind);
            return true;
        }

        private bool TryEmitNativeFieldCompoundWrite(
            CompoundExpression expression,
            GetPropertyExpression property,
            string memberName,
            out StackValueKind kind)
        {
            kind = StackValueKind.Datum;
            var op = expression.Operator.SimplerOperator;
            if (!TryGetNativeField(property.Object, memberName, out var owner, out var field) ||
                field.IsReadOnly ||
                !IsNumericField(field.Kind) ||
                !FlowValueTypeFacts.IsArithmetic(op) && field.Kind != AuroraExportValueKind.Int32 ||
                field.Kind == AuroraExportValueKind.Int32 && (op == Operator.Divide || op == Operator.Modulo) ||
                !CanStoreNative(expression, field.Kind, field.Field.FieldType, owner))
            {
                return false;
            }

            var receiver = DeclareLocal(owner.ClrType);
            EmitNativeReceiver(property.Object, owner);
            _il.Emit(OpCodes.Stloc, receiver);

            var result = DeclareLocal(field.Field.FieldType);
            _il.Emit(OpCodes.Ldloc, receiver);
            CheckNativeMember(property.Object, field.MemberName);
            _il.Emit(OpCodes.Ldfld, field.Field);
            if (FlowValueTypeFacts.IsArithmetic(op))
            {
                ConvertStackToNumber(GetNativeStackKind(field.Kind));
                EmitNumericBinaryRight(op, expression.Right);
                EmitNumericFieldCheck(field);
            }
            else
            {
                EmitInt32Value(expression.Right);
                EmitInt32ArithmeticOperator(op);
            }
            _il.Emit(OpCodes.Stloc, result);

            _il.Emit(OpCodes.Ldloc, receiver);
            if (owner.Plain == null) EmitWritableCheck();
            _il.Emit(OpCodes.Ldloc, result);
            _il.Emit(OpCodes.Stfld, field.Field);
            _il.Emit(OpCodes.Ldloc, result);
            kind = GetNativeStackKind(field.Kind);
            return true;
        }

        private static bool IsNumericField(AuroraExportValueKind kind) =>
            GetNativeStackKind(kind) is StackValueKind.Int32 or StackValueKind.UInt32 or StackValueKind.Number;

        private void EmitNumericFieldCheck(HostNativeFieldDescriptor field)
        {
            if (field.Kind == AuroraExportValueKind.Number) return;
            _il.Emit(OpCodes.Call, field.Kind switch
            {
                AuroraExportValueKind.Float32 => TypedRuntimeMetadata.RoundFloat32,
                AuroraExportValueKind.Int32 => TypedRuntimeMetadata.CheckInt32Number,
                AuroraExportValueKind.UInt32 => TypedRuntimeMetadata.CheckUInt32Number,
                _ => NarrowIntegerInfo.For(field.Field.FieldType).FromNumber
            });
        }

        private StackValueKind? TryEmitNativeFieldMutation(
            UnaryExpression unary,
            GetPropertyExpression property)
        {
            if (!TryGetStaticPropertyName(property.Property, out var memberName) ||
                !TryGetNativeField(property.Object, memberName, out var owner, out var field) ||
                field.IsReadOnly ||
                !IsNumericField(field.Kind))
            {
                return null;
            }

            var receiver = DeclareLocal(owner.ClrType);
            EmitNativeReceiver(property.Object, owner);
            _il.Emit(OpCodes.Stloc, receiver);

            var previous = DeclareLocal(field.Field.FieldType);
            _il.Emit(OpCodes.Ldloc, receiver);
            CheckNativeMember(property.Object, field.MemberName);
            _il.Emit(OpCodes.Ldfld, field.Field);
            _il.Emit(OpCodes.Stloc, previous);

            var current = DeclareLocal(field.Field.FieldType);
            _il.Emit(OpCodes.Ldloc, previous);
            ConvertStackToNumber(GetNativeStackKind(field.Kind));
            _il.Emit(OpCodes.Ldc_R8, 1d);
            _il.Emit(
                unary.Operator == Operator.PreIncrement ||
                    unary.Operator == Operator.PostIncrement
                    ? OpCodes.Add
                    : OpCodes.Sub);
            EmitNumericFieldCheck(field);
            _il.Emit(OpCodes.Stloc, current);

            _il.Emit(OpCodes.Ldloc, receiver);
            if (owner.Plain == null) EmitWritableCheck();
            _il.Emit(OpCodes.Ldloc, current);
            _il.Emit(OpCodes.Stfld, field.Field);

            var postfix = unary.Operator == Operator.PostIncrement ||
                unary.Operator == Operator.PostDecrement;
            _il.Emit(OpCodes.Ldloc, postfix ? previous : current);
            return GetNativeStackKind(field.Kind);
        }

        private StackValueKind EmitNativeMethodCall(
            FunctionCallExpression call,
            Expression receiver,
            HostNativeObjectDescriptor owner,
            HostNativeMethodDescriptor method,
            bool materializeVoid = true)
        {
            EmitNativeReceiver(receiver, owner);
            // Arguments can have side effects even if the receiver is null.
            LocalBuilder saved = null;
            if (call.Arguments.Count == 0)
                CheckNativeMember(receiver, method.MemberName);
            else if (!_code.Expressions.IsNonNull(receiver))
            {
                saved = DeclareLocal(owner.ClrType);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, saved);
            }
            if (method.TakesContext)
            {
                _il.Emit(OpCodes.Ldarg_0);
            }

            EmitNativeArguments(
                call,
                method.ParameterKinds,
                method.Parameters,
                method.TakesContext ? 1 : 0);
            if (saved != null)
            {
                _il.Emit(OpCodes.Ldloc, saved);
                _il.Emit(OpCodes.Ldstr, method.MemberName);
                _il.Emit(OpCodes.Call, owner.Plain == null ? TypedRuntimeMetadata.CheckNativeReceiver : TypedRuntimeMetadata.CheckPlainReceiver);
            }
            _il.Emit(OpCodes.Callvirt, method.Method);

            if (method.ReturnKind == AuroraExportValueKind.Void)
            {
                if (!materializeVoid) return StackValueKind.Void;
                EmitNull();
                return StackValueKind.Datum;
            }
            return EmitNativeResult(method.ReturnKind, method.Method.ReturnType);
        }

        private StackValueKind EmitNativeConstruction(
            NewExpression expression,
            HostNativeObjectDescriptor descriptor)
        {
            var call = expression.Expression;
            EmitNativeArguments(
                call,
                descriptor.ConstructorParameterKinds,
                descriptor.ConstructorParameters,
                prefix: 0);
            _il.Emit(OpCodes.Newobj, descriptor.Constructor);
            return NativeReferenceKind(descriptor);
        }

        private void EmitNativeArguments(
            FunctionCallExpression call,
            AuroraExportValueKind[] parameterKinds,
            System.Reflection.ParameterInfo[] clrParameters,
            int prefix)
        {
            var hasParams = HostExportArgumentFacts.HasParams(parameterKinds);
            var fixedCount = parameterKinds.Length - (hasParams ? 1 : 0);
            ArgumentChecks checks = default;
            for (var i = 0; i < fixedCount; i++)
            {
                var parameter = clrParameters[prefix + i];
                if (i < call.Arguments.Count)
                    EmitCheckedHostArgument(call.Arguments[i], parameterKinds[i], parameter.ParameterType,
                        i, parameterKinds.Length, ref checks);
                else
                {
                    EmitHostExportDefault(parameter);
                    if (checks.Pending) checks.Record(this, i, parameterKinds.Length, parameter.ParameterType, null);
                }
            }

            if (hasParams)
            {
                var elementType = clrParameters[prefix + fixedCount].ParameterType.GetElementType();
                var elementKind = HostExportArgumentFacts.ParamsElementKind(parameterKinds[fixedCount]);
                var count = Math.Max(0, call.Arguments.Count - fixedCount);
                if (count == 0)
                    _il.Emit(OpCodes.Call, typeof(Array).GetMethod(nameof(Array.Empty)).MakeGenericMethod(elementType));
                else
                {
                    EmitInt32(count);
                    _il.Emit(OpCodes.Newarr, elementType);
                    for (var i = 0; i < count; i++)
                    {
                        _il.Emit(OpCodes.Dup);
                        EmitInt32(i);
                        EmitHostExportArgument(call.Arguments[fixedCount + i], elementKind, elementType);
                        _il.Emit(OpCodes.Stelem, elementType);
                    }
                }
                if (checks.Pending)
                {
                    checks.Record(this, fixedCount, parameterKinds.Length, clrParameters[prefix + fixedCount].ParameterType, null);
                    checks.Apply(_il);
                }
                return;
            }

            // Script calls evaluate surplus arguments before invoking the target.
            for (var i = parameterKinds.Length; i < call.Arguments.Count; i++)
            {
                EmitExpressionDiscarded(call.Arguments[i]);
            }
            checks.Apply(_il);
        }

        private static StackValueKind GetNativeStackKind(AuroraExportValueKind kind)
        {
            return kind switch
            {
                AuroraExportValueKind.Float32 or AuroraExportValueKind.Number => StackValueKind.Number,
                AuroraExportValueKind.UInt32 => StackValueKind.UInt32,
                AuroraExportValueKind.Int8 or AuroraExportValueKind.UInt8 or
                AuroraExportValueKind.Int16 or AuroraExportValueKind.UInt16 or AuroraExportValueKind.Int32 => StackValueKind.Int32,
                AuroraExportValueKind.Int64 => StackValueKind.Int64,
                AuroraExportValueKind.UInt64 => StackValueKind.UInt64,
                AuroraExportValueKind.Boolean => StackValueKind.Boolean,
                AuroraExportValueKind.String => StackValueKind.String,
                AuroraExportValueKind.Object => StackValueKind.Object,
                AuroraExportValueKind.NativeObject => StackValueKind.NativeObject,
                AuroraExportValueKind.Datum or AuroraExportValueKind.Void => StackValueKind.Datum,
                _ => throw new NotSupportedException($"Unsupported native value kind {kind}.")
            };
        }
    }
}
