using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using System;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        internal void EmitInitializerBody(ILGenerator il, Action emitBody)
        {
            EmitMethodBody(_module.InitializerFunction, _moduleCode.Initializer, il,
                FunctionCallConvention.Span, directMode: false, directParameterTypes: null,
                StackValueKind.Void, nativeReturn: null, out _, emitBody);
        }

        internal void EmitInitializerDatum(Expression expression) => EmitDatum(expression);
        internal void EmitInitializerDiscarded(Expression expression) => EmitExpressionDiscarded(expression);

        internal void EmitInitializerVariable(VariableDeclaration declaration)
        {
            EmitVariable(declaration);
            ConvertToDatum(EmitLocalValue(_code.GetDeclarationSlot(declaration)));
        }

        internal void EmitModuleContract(string name, TypeReference type)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.ContextModule);
            _session.Builder.LoadStringConstant(_il, name);
            if (FlowValueTypeFacts.TryGetCheckedType(type.Name, out var builtin))
            {
                EmitInt32((int)builtin);
                _il.Emit(OpCodes.Ldnull);
            }
            else
            {
                // Reuse the same structural, host or callable check for writes
                // through a module object as for direct script assignments.
                var entry = _session.Builder.DefineMethod(_module.Source.FullPath, name + "$store",
                    typeof(ScriptDatum), [typeof(ScriptContext), typeof(ScriptDatum)]);
                var previous = _il;
                var proof = _lastShapeProof;
                _il = entry.IL;
                try
                {
                    _il.Emit(OpCodes.Ldarg_1);
                    EmitDatumBoundary(type);
                    _il.Emit(OpCodes.Ret);
                }
                finally { _il = previous; _lastShapeProof = proof; }
                EmitInt32(0);
                ClosureMaterializer.EmitDelegate(_session, _il, entry.Method, FunctionCallConvention.Fast1);
            }
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetBindingContract);
        }

        private bool TryEmitModuleCachedRead(NameExpression name, out StackValueKind kind)
        {
            kind = default;
            if (!_function.IsModuleInitializer || _code.ModuleCachedReads == null ||
                !_code.ModuleCachedReads.TryGetValue(name, out var declaration)) return false;
            kind = EmitLocalValue(_code.GetDeclarationSlot(declaration));
            return true;
        }

        private void EmitModuleCacheWrite(BoundName binding)
        {
            if (!_function.IsModuleInitializer || !IsModuleBinding(binding) || !binding.Local.IsValid) return;
            // Module storage stays observable; its local mirror uses the same
            // representation and conversion helpers as ordinary function locals.
            _il.Emit(OpCodes.Dup);
            EmitDatumToNativeParameter(_il, new DirectParameterType(
                _code.GetLocalType(binding.Local), nativeObject: _code.GetLocalNativeObjectType(binding.Local)));
            if (_code.UsesWideIntegerStorage(binding.Local)) ConvertStackToIntegerNumber(StackValueKind.Number);
            EmitStoreLocalFromStack(binding.Local);
        }
    }
}
