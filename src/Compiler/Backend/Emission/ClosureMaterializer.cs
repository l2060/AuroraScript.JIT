using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Ast;
using System.Text;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Tokens;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal static class ClosureMaterializer
    {
        // A single literal shared by all closures of the same signature. Unannotated
        // slots are wildcards. Nominal references use the defining module, not a local alias.
        internal static string SignatureTypes(CallableSignature signature, out int arity)
        {
            arity = signature.Arity;
            var fixedCount = arity < 0 ? ~arity : arity;
            if (fixedCount > short.MaxValue)
                throw new AuroraCompilationException(AuroraCompilationStage.Emission, signature.Parameters[short.MaxValue],
                    "Callable signature exceeds the supported parameter count.");
            StringBuilder types = null;
            for (var i = 0; i <= fixedCount; i++)
            {
                var type = signature.GetSlot(i);
                if (types != null && i != 0) types.Append('\0');
                if (type == null) continue;
                types ??= new StringBuilder().Append('\0', i);
                if (type.Declaration != null) types.Append(type.Declaration.Range.FileName).Append('#');
                types.Append(type.Name);
            }
            return types?.ToString();
        }

        public static bool CanMaterialize(FunctionPlan function, bool requireName)
        {
            return function != null &&
                function.RequiresClosureObject &&
                function.Method != null &&
                (!requireName || !string.IsNullOrEmpty(function.Name));
        }

        public static void EmitClosure(
            EmissionSession session,
            ILGenerator il,
            FunctionPlan function,
            Action<UpvalueSlot> emitUpvalue = null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.ContextDomain);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.ContextModule);
            EmitDelegate(session, il, function.Method, function.CallConvention, function);
            EmitUpvalues(il, function, emitUpvalue);
            if (string.IsNullOrEmpty(function.Name))
            {
                il.Emit(OpCodes.Ldnull);
            }
            else
            {
                session.Builder.LoadStringConstant(il, function.Name);
            }
            il.Emit(OpCodes.Newobj, GetClosureConstructor(function.CallConvention));
            var types = SignatureTypes(function.Declaration.Signature, out var arity);
            if (types != null || function.CallConvention == FunctionCallConvention.Span)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, arity);
                session.Builder.LoadNullableStringConstant(il, types);
                il.Emit(OpCodes.Call, typeof(ClosureFunction).GetMethod(nameof(ClosureFunction.SetSignature),
                    BindingFlags.Instance | BindingFlags.NonPublic));
            }
            if (function.NativeEntryMethod != null)
            {
                il.Emit(OpCodes.Dup);
                var delegateType = function.NativeEntry.CallableDelegateType;
                if (function.Method is DynamicMethod dynamicMethod)
                {
                    il.Emit(OpCodes.Ldc_I4, session.GetDynamicDelegateId(function, dynamicMethod));
                    il.Emit(OpCodes.Call, typeof(DynamicMethodRegistry).GetMethod(delegateType != null ? nameof(DynamicMethodRegistry.ResolveNativeTarget) : nameof(DynamicMethodRegistry.ResolveNativeEntry)));
                }
                else if (delegateType != null)
                {
                    il.Emit(OpCodes.Ldsfld, session.Builder.DefineCachedDelegate((MethodBuilder)function.NativeEntryMethod, delegateType));
                }
                else
                {
                    il.Emit(OpCodes.Ldtoken, function.NativeEntryMethod);
                    il.Emit(OpCodes.Call, typeof(MethodBase).GetMethod(nameof(MethodBase.GetMethodFromHandle), [typeof(RuntimeMethodHandle)]));
                    il.Emit(OpCodes.Castclass, typeof(MethodInfo));
                }
                var parameters = function.Declaration.Parameters;
                var required = 0;
                while (required < parameters.Count && parameters[required].Initializer == null) required++;
                if (required == parameters.Count)
                    il.Emit(OpCodes.Call, typeof(Array).GetMethod(nameof(Array.Empty)).MakeGenericMethod(typeof(ScriptDatum)));
                else
                {
                    il.Emit(OpCodes.Ldc_I4, parameters.Count - required);
                    il.Emit(OpCodes.Newarr, typeof(ScriptDatum));
                }
                for (var i = required; i < parameters.Count; i++)
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldc_I4, i - required);
                    EmitNativeDefaultDatum(session, il, parameters[i].Initializer);
                    il.Emit(OpCodes.Stelem, typeof(ScriptDatum));
                }
                // CLR-erased checked contracts must keep using the checked datum shell.
                var declaringModule =
                    function.CallableTypeModule ??
                        function.Declaration.Parent as Compiler.Ast.ModuleDeclaration;
                var complete = true;
                foreach (var parameter in parameters)
                {
                    if (parameter.DeclaredType == null) continue;
                    var type = TypeReferenceFacts.GetFlowType(declaringModule, parameter.DeclaredType,
                        session.CompileSession.HostExports, out var native);
                    if (native != null || type is FlowValueType.Int32 or FlowValueType.UInt32 or
                        FlowValueType.Int64 or FlowValueType.UInt64 or FlowValueType.Number or
                        FlowValueType.Boolean or FlowValueType.String) continue;
                    // A callable is already a checked datum forwarded by the shell.
                    if (TypeReferenceFacts.TryGetFunctionType(declaringModule, parameter.DeclaredType, out _)) continue;
                    complete = false;
                    break;
                }
                il.Emit(complete ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(
                    OpCodes.Call,
                    typeof(ClosureFunction).GetMethod(
                        delegateType != null
                            ? nameof(ClosureFunction.SetCachedNativeCallableEntry)
                            : nameof(ClosureFunction.SetNativeEntry),
                        BindingFlags.Instance |
                        BindingFlags.NonPublic));
            }
        }

        internal static void EmitNativeDefaultDatum(
            EmissionSession session, ILGenerator il,
            Expression expression)
        {
            if (expression is not LiteralExpression literal)
            {
                throw new NotSupportedException(
                    "Native defaults must be folded compiler constants.");
            }

            switch (literal.Token)
            {
                case NullToken:
                    var datum = il.DeclareLocal(typeof(ScriptDatum));
                    il.Emit(OpCodes.Ldloca, datum);
                    il.Emit(OpCodes.Initobj, typeof(ScriptDatum));
                    il.Emit(OpCodes.Ldloc, datum);
                    return;
                case BooleanToken boolean:
                    il.Emit(
                        boolean.BoolValue
                            ? OpCodes.Ldc_I4_1
                            : OpCodes.Ldc_I4_0);
                    il.Emit(
                        OpCodes.Call,
                        TypedRuntimeMetadata.DatumFromBoolean);
                    return;
                case NumberToken number:
                    if (number.Suffix == NumericLiteralSuffix.Int64 &&
                        number.TryGetInt64(out var int64))
                    {
                        il.Emit(OpCodes.Ldc_I8, int64);
                        il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromInt64);
                    }
                    else if (number.Suffix == NumericLiteralSuffix.UInt64 &&
                        number.TryGetUInt64(out var uint64))
                    {
                        il.Emit(OpCodes.Ldc_I8, unchecked((long)uint64));
                        il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromUInt64);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldc_R8, number.NumberValue);
                        il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNumber);
                    }
                    return;
                case StringToken text:
                    session.Builder.LoadStringConstant(il, text.Value);
                    il.Emit(
                        OpCodes.Call,
                        TypedRuntimeMetadata.DatumFromString);
                    return;
                default:
                    throw new NotSupportedException(
                        "Unsupported native default constant.");
            }
        }

        private static void EmitUpvalues(ILGenerator il, FunctionPlan function, Action<UpvalueSlot> emitUpvalue)
        {
            if (function.UpvalueSlots.Length == 0)
            {
                il.Emit(OpCodes.Call, TypedRuntimeMetadata.EmptyUpvalues);
                return;
            }

            if (emitUpvalue == null)
            {
                throw new NotSupportedException("Closure requires lexical upvalues.");
            }

            il.Emit(OpCodes.Ldc_I4, function.UpvalueSlots.Length);
            il.Emit(OpCodes.Newarr, typeof(Upvalue));
            for (var i = 0; i < function.UpvalueSlots.Length; i++)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, i);
                emitUpvalue(function.UpvalueSlots[i]);
                il.Emit(OpCodes.Stelem_Ref);
            }
        }

        internal static void EmitDelegate(EmissionSession session, ILGenerator il, MethodInfo method,
            FunctionCallConvention convention, FunctionPlan function = null)
        {
            if (method is DynamicMethod dynamicMethod)
            {
                var delegateId = function == null ? session.ReserveDynamicDelegate(dynamicMethod, convention, null)
                    : session.GetDynamicDelegateId(function, dynamicMethod);
                il.Emit(OpCodes.Ldc_I4, delegateId);
                il.Emit(OpCodes.Call, GetResolveDelegateMethod(convention));
                return;
            }

            il.Emit(OpCodes.Ldsfld, session.Builder.DefineCachedDelegate(
                (MethodBuilder)method, GetDelegateType(convention)));
        }

        public static void RegisterDynamicDelegate(int id, DynamicMethod dynamicMethod, FunctionCallConvention convention, NativeEntry nativeEntry)
        {
            var del = dynamicMethod.CreateDelegate(GetDelegateType(convention));
            var delegateType = nativeEntry?.CallableDelegateType;
            var nativeTarget = delegateType == null ? null
                : delegateType == typeof(Delegate) ? ClosureFunction.CreateNativeTarget(nativeEntry.Method)
                : nativeEntry.Method.CreateDelegate(delegateType);
            DynamicMethodRegistry.RegisterReserved(id, del, nativeEntry?.Method, nativeTarget);
        }

        private static MethodInfo GetResolveDelegateMethod(FunctionCallConvention convention)
        {
            return convention switch
            {
                FunctionCallConvention.Fast0 => TypedRuntimeMetadata.ResolveClosureDelegate[1],
                FunctionCallConvention.Fast1 => TypedRuntimeMetadata.ResolveClosureDelegate[2],
                FunctionCallConvention.Fast2 => TypedRuntimeMetadata.ResolveClosureDelegate[3],
                FunctionCallConvention.Fast3 => TypedRuntimeMetadata.ResolveClosureDelegate[4],
                FunctionCallConvention.Fast4 => TypedRuntimeMetadata.ResolveClosureDelegate[5],
                FunctionCallConvention.Fast5 => TypedRuntimeMetadata.ResolveClosureDelegate[6],
                FunctionCallConvention.Fast6 => TypedRuntimeMetadata.ResolveClosureDelegate[7],
                FunctionCallConvention.Fast7 => TypedRuntimeMetadata.ResolveClosureDelegate[8],
                _ => TypedRuntimeMetadata.ResolveClosureDelegate[0]
            };
        }

        private static Type GetDelegateType(FunctionCallConvention convention)
        {
            return convention switch
            {
                FunctionCallConvention.Fast0 => typeof(ScriptFunctionDelegate0),
                FunctionCallConvention.Fast1 => typeof(ScriptFunctionDelegate1),
                FunctionCallConvention.Fast2 => typeof(ScriptFunctionDelegate2),
                FunctionCallConvention.Fast3 => typeof(ScriptFunctionDelegate3),
                FunctionCallConvention.Fast4 => typeof(ScriptFunctionDelegate4),
                FunctionCallConvention.Fast5 => typeof(ScriptFunctionDelegate5),
                FunctionCallConvention.Fast6 => typeof(ScriptFunctionDelegate6),
                FunctionCallConvention.Fast7 => typeof(ScriptFunctionDelegate7),
                _ => typeof(ScriptFunctionDelegate)
            };
        }

        private static ConstructorInfo GetClosureConstructor(FunctionCallConvention convention)
        {
            return convention switch
            {
                FunctionCallConvention.Fast0 => TypedRuntimeMetadata.ClosureConstructors[1],
                FunctionCallConvention.Fast1 => TypedRuntimeMetadata.ClosureConstructors[2],
                FunctionCallConvention.Fast2 => TypedRuntimeMetadata.ClosureConstructors[3],
                FunctionCallConvention.Fast3 => TypedRuntimeMetadata.ClosureConstructors[4],
                FunctionCallConvention.Fast4 => TypedRuntimeMetadata.ClosureConstructors[5],
                FunctionCallConvention.Fast5 => TypedRuntimeMetadata.ClosureConstructors[6],
                FunctionCallConvention.Fast6 => TypedRuntimeMetadata.ClosureConstructors[7],
                FunctionCallConvention.Fast7 => TypedRuntimeMetadata.ClosureConstructors[8],
                _ => TypedRuntimeMetadata.ClosureConstructors[0]
            };
        }
    }
}
