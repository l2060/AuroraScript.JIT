using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using System;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private bool TryEmitCallableCall(
            FunctionCallExpression call,
            StackValueKind preferred,
            out StackValueKind returnKind)
        {
            var materializeVoid = preferred != StackValueKind.Void;
            returnKind = StackValueKind.Datum;
            var target = call.Target;
            while (target is GroupExpression { Expressions.Count: 1 } group) target = group.Expression;
            if (!_code.TryGetCallableType(_module, target, out var callable, out var scope) || !callable.IsStrong) return false;
            var plan = GetCallablePlan(callable, scope);
            if (!call.HasSpread)
            {
                if (call.Arguments.Count != callable.Parameters.Count)
                    throw new AuroraCompilationException(AuroraCompilationStage.Emission, call,
                        $"Callable '{callable.Name.Value}' requires {callable.Parameters.Count} arguments.");
                for (var i = 0; i < call.Arguments.Count; i++)
                    ValidateBoundary(call.Arguments[i], callable.Parameters[i].DeclaredType);
            }

            if (CanUseCallableThunk(call, plan))
            {
                returnKind = EmitCallableThunkCall(call, plan, materializeVoid);
            }
            else
            {
                // Reuse the ordinary entry for wide calls, spread and arguments
                // that cannot safely round trip before the native target probe.
                EmitCall(call, contract: callable);
                if (preferred == StackValueKind.Datum && callable.ReturnType != null && !TypeReferenceFacts.IsVoid(callable.ReturnType))
                    EmitDatumBoundary(callable.ReturnType, scope);
                else
                    returnKind = EmitCallableResult(_il, callable, plan.ReturnType, materializeVoid);
            }
            return true;
        }

        // Only contract facts are cached. Operand facts can differ between call
        // sites and guarded emission, so they are checked separately below.
        private CallablePlan GetCallablePlan(
            FunctionTypeDeclaration callable,
            ModuleDeclaration callableModule)
        {
            var plan = _session.GetCallable(callable);
            if (plan.ParameterTypes != null) return plan;

            var returnFlow = TypeReferenceFacts.GetFlowType(
                callableModule, callable.ReturnType, _session.CompileSession.HostExports, out var nativeReturn);
            var returnType = new DirectParameterType(returnFlow, nativeObject: nativeReturn);
            var returnsVoid = TypeReferenceFacts.IsVoid(callable.ReturnType);
            var canUseThunk = callable.Parameters.Count < TypedRuntimeMetadata.Invoke.Length &&
                (callable.ReturnType == null || returnFlow != FlowValueType.Object || nativeReturn != null) &&
                (returnsVoid || CanRoundTripThroughDatum(returnType));
            var parameterTypes = new DirectParameterType[callable.Parameters.Count];
            for (var i = 0; i < callable.Parameters.Count; i++)
            {
                var parameter = callable.Parameters[i];
                var declared = parameter.DeclaredType;
                var flow = TypeReferenceFacts.GetFlowType(
                    callableModule, declared, _session.CompileSession.HostExports, out var native);
                if (declared == null) flow = FlowValueType.Dynamic;
                var type = new DirectParameterType(flow, nativeObject: native);
                parameterTypes[i] = type;
                canUseThunk &= parameter.Initializer == null && !parameter.IsSpreadOperator &&
                    (flow != FlowValueType.Object || native != null) &&
                    CanRoundTripThroughDatum(type);
            }
            Type[] delegateSignature = null;
            if (canUseThunk)
            {
                delegateSignature = new Type[parameterTypes.Length + 2];
                delegateSignature[0] = typeof(ScriptContext);
                for (var i = 0; i < parameterTypes.Length; i++)
                    delegateSignature[i + 1] = GetDeclaredNumericType(callable.Parameters[i].DeclaredType?.Name)
                        ?? GetNativeParameterType(parameterTypes[i]);
                delegateSignature[^1] = returnsVoid ? typeof(void) :
                    GetDeclaredNumericType(callable.ReturnType?.Name) ?? GetNativeParameterType(returnType);
            }
            plan.SetNativeSignature(parameterTypes, delegateSignature, returnType);
            return plan;
        }

        private bool CanUseCallableThunk(FunctionCallExpression call, CallablePlan plan)
        {
            if (plan.DelegateType == null || call.HasSpread ||
                plan.ParameterTypes.Length != call.Arguments.Count)
                return false;
            for (var i = 0; i < plan.ParameterTypes.Length; i++)
            {
                if (plan.Callable.Parameters[i].DeclaredType is { Name: "float32" } single &&
                    !HasCheckedContract(call.Arguments[i], single)) return false;
                if (NarrowIntegerInfo.For(plan.Callable.Parameters[i].DeclaredType?.Name) is { } narrow &&
                    !FitsNarrowInteger(call.Arguments[i], narrow)) return false;
                var type = plan.ParameterTypes[i];
                var flow = type.Type;
                var actual = _code.GetExpressionType(call.Arguments[i]);
                // Native argument compatibility permits narrowing and changes of
                // script kind. A thunk's fallback must instead recover the original
                // datum, without introducing a conversion failure before its probe.
                if (!(flow == FlowValueType.Dynamic || flow == actual ||
                        flow == FlowValueType.Numeric && FlowValueTypeFacts.IsKnownNumeric(actual) ||
                        flow == FlowValueType.Number &&
                            actual is FlowValueType.Int32 or FlowValueType.UInt32) ||
                    type.NativeObject != null && !ReferenceEquals(
                        _code.GetNativeObjectType(call.Arguments[i]), type.NativeObject))
                    return false;
            }
            return true;
        }

        // Both the shared thunk and ordinary dynamic calls use this return boundary.
        private StackValueKind EmitCallableResult(
            ILGenerator il,
            FunctionTypeDeclaration callable,
            DirectParameterType returnType,
            bool materializeVoid)
        {
            if (callable.ReturnType == null) return StackValueKind.Datum;
            if (TypeReferenceFacts.IsVoid(callable.ReturnType))
            {
                il.Emit(OpCodes.Pop);
                if (!materializeVoid)
                    return StackValueKind.Void;
                il.Emit(OpCodes.Ldsfld, TypedRuntimeMetadata.DatumNull);
                return StackValueKind.Datum;
            }
            return EmitCheckedNativeValue(il, callable.ReturnType, returnType,
                callable.Parent as ModuleDeclaration, keepPackedDatum: true);
        }
    }

    // One plan per declaration in this compilation. Checking a value does not
    // require a delegate, and a direct call need not materialize a checked view.
    internal sealed class CallablePlan
    {
        public CallablePlan(FunctionTypeDeclaration callable, int id)
        {
            Callable = callable;
            Id = id;
            var signature = callable.Signature;
            for (var i = 0; i <= signature.Parameters.Count; i++)
            {
                if (signature.GetSlot(i)?.Declaration is not TypeDeclaration) continue;
                HasStructuralChecks = true;
                break;
            }
        }

        public FunctionTypeDeclaration Callable { get; }
        public int Id { get; }
        public bool HasStructuralChecks { get; }
        public bool ReturnsVoid => TypeReferenceFacts.IsVoid(Callable.ReturnType);

        private string _types;
        public string Types => _types ??= TypeReferenceFacts.SignatureTypes(Callable.Signature, out _);
        public (FieldInfo Field, int DelegateId) View { get; set; }
        public DirectParameterType[] ParameterTypes { get; private set; }
        public DirectParameterType ReturnType { get; private set; }
        public Type[] DelegateSignature { get; private set; }
        public Type DelegateType { get; private set; }
        public MethodInfo Thunk { get; set; }

        public void SetNativeSignature(DirectParameterType[] parameters, Type[] signature, DirectParameterType result)
        {
            ParameterTypes = parameters;
            ReturnType = result;
            DelegateSignature = signature;
            DelegateType = signature == null ? null : System.Linq.Expressions.Expression.GetDelegateType(signature);
        }
    }
}
