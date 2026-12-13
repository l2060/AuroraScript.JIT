using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private void EmitCallTarget(Expression target, FunctionTypeDeclaration contract)
        {
            EmitCallTargetValue(target, contract);
            // Only structural checks can run user getters. Keep scalar calls free of view lookup.
            if (contract == null) return;
            var plan = _session.GetCallable(contract);
            if (!plan.HasStructuralChecks) return;
            EmitCallableDelegate(plan);
            _il.Emit(OpCodes.Call, typeof(ClosureFunction).GetMethod(nameof(ClosureFunction.GetCheckedTarget),
                BindingFlags.Static | BindingFlags.NonPublic));
        }

        private void EmitCallTargetValue(Expression target, FunctionTypeDeclaration contract)
        {
            while (target is GroupExpression { Expressions.Count: 1 } group) target = group.Expression;
            if (contract != null)
            {
                switch (target)
                {
                    case NameExpression name:
                        ConvertToDatum(EmitName(name, materializeCallable: false));
                        return;
                    case CheckExpression assertion:
                        ConvertToDatum(EmitBoundary(assertion.Value, assertion.AssertedType, materializeCallable: false));
                        return;
                    case GetElementExpression element:
                        ConvertToDatum(EmitGetElement(element, materializeCallable: false));
                        return;
                    case GetPropertyExpression field:
                        ConvertToDatum(EmitGetProperty(field, materializeCallable: false));
                        return;
                }
            }
            EmitDatum(target);
        }

        private void EmitCallableView(FunctionTypeDeclaration callable, bool materialize = true)
        {
            var plan = _session.GetCallable(callable);
            if (materialize) EmitCallableDelegate(plan);
            EmitInt32(callable.Parameters.Count);
            _session.Builder.LoadStringConstant(_il, plan.Types);
            _il.Emit(OpCodes.Call, materialize
                ? typeof(CallFrameOps).GetMethod(nameof(CallFrameOps.BindCallable))
                : typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckCallableSignature)));
        }

        private void EmitCallableDelegate(CallablePlan plan)
        {
            if (plan.View == default)
            {
                var callable = plan.Callable;
                var scope = callable.Parent as ModuleDeclaration ?? _module.Declaration;
                var entry = _session.Builder.DefineMethod(_module.Source.FullPath,
                    callable.Name.Value + "$view" + plan.Id, typeof(ScriptDatum),
                    [typeof(ScriptContext), typeof(Span<ScriptDatum>)]);
                plan.View = entry.Method is DynamicMethod dynamic
                    ? (null, _session.ReserveDynamicDelegate(dynamic, FunctionCallConvention.Span, null))
                    : (_session.Builder.DefineCachedDelegate((MethodBuilder)entry.Method, typeof(ScriptFunctionDelegate)), 0);

                var previous = _il;
                _il = entry.IL;
                try { EmitCallableViewBody(callable, scope); }
                finally { _il = previous; }
            }
            _il.Emit(OpCodes.Ldarg_0);
            if (plan.View.DelegateId != 0)
            {
                EmitInt32(plan.View.DelegateId);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ResolveClosureDelegate[0]);
            }
            else
            {
                _il.Emit(OpCodes.Ldsfld, plan.View.Field);
            }
        }

        private void EmitCallableViewBody(FunctionTypeDeclaration callable, ModuleDeclaration scope)
        {
            var count = callable.Parameters.Count;
            var target = _il.DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, typeof(ScriptContext).GetMethod(nameof(ScriptContext.TakeCallableTarget), BindingFlags.Instance | BindingFlags.NonPublic));
            _il.Emit(OpCodes.Stloc, target);
            _il.Emit(OpCodes.Ldarga_S, (byte)1);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ArgumentCount);
            EmitInt32(count);
            _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckArgumentCount)));

            // Fixed arities keep the checked arguments on the evaluation stack. Wide
            // calls own a pooled buffer so conversions cannot change the caller's span.
            LocalBuilder buffer = null;
            if (count >= TypedRuntimeMetadata.Invoke.Length)
            {
                buffer = _il.DeclareLocal(typeof(ScriptDatum[]));
                EmitInt32(count);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.RentArguments);
                _il.Emit(OpCodes.Stloc, buffer);
                _il.BeginExceptionBlock();
            }
            _il.Emit(OpCodes.Ldloc, target);
            _il.Emit(OpCodes.Ldarg_0);
            for (var i = 0; i < count; i++)
            {
                if (buffer != null) { _il.Emit(OpCodes.Ldloc, buffer); EmitInt32(i); }
                _il.Emit(OpCodes.Ldarg_1);
                EmitInt32(i);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetArgument);
                EmitDatumBoundary(callable.Parameters[i].DeclaredType, scope);
                if (buffer != null) _il.Emit(OpCodes.Stelem, typeof(ScriptDatum));
            }
            if (buffer == null)
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Invoke[count]);
            else
            {
                _il.Emit(OpCodes.Ldloc, buffer);
                EmitInt32(count);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.InvokeMany);
                var result = _il.DeclareLocal(typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, result);
                _il.BeginFinallyBlock();
                _il.Emit(OpCodes.Ldloc, buffer);
                EmitInt32(count);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReturnArguments);
                _il.EndExceptionBlock();
                _il.Emit(OpCodes.Ldloc, result);
            }
            if (TypeReferenceFacts.IsVoid(callable.ReturnType))
            {
                _il.Emit(OpCodes.Pop);
                EmitNull();
            }
            else EmitDatumBoundary(callable.ReturnType, scope);
            _il.Emit(OpCodes.Ret);
        }
    }
}
