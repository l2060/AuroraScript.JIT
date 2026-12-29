using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private LocalBuilder EmitSyncTarget(Expression expression, out VariableDeclaration savedBinding)
        {
            savedBinding = null;
            while (expression is GroupExpression { Expressions.Count: 1 } group)
                expression = group.Expression;
            if (expression is NameExpression name)
            {
                var binding = _code.GetName(name);
                // Reuse an existing local only if neither the timeout nor the body
                // can change it, including through a closure.
                if (binding.IsLocal && !TryGetCapturedIndex(binding.Local, out _) &&
                    _code.WrittenLocals[binding.Local.Value] == LocalWriteKind.None &&
                    _locals[binding.Local.Value] is { } local && local.LocalType == typeof(ScriptDatum) &&
                    GetBindingContract(binding) == null)
                    return local;

                // Literal objects and arrays have permanent data bindings. An arbitrary
                // initializer may install an accessor. Never cache the object's fields.
                if (IsModuleBinding(binding) && _module.Symbols[binding.ModuleSymbol].Declaration is
                    VariableDeclaration { IsConst: true, Pattern: null, DeclaredType: null,
                        Initializer: MapExpression or ArrayLiteralExpression } declaration)
                {
                    if (_savedOperands.TryGetValue(declaration, out var outer)) return outer.Local;
                    savedBinding = declaration;
                }
            }
            var target = DeclareLocal(typeof(ScriptDatum));
            EmitDatum(expression);
            _il.Emit(OpCodes.Stloc, target);
            return target;
        }

        // Omitted and constant infinite waits use Enter. A dynamic -1 is handled by TryEnter.
        private bool EmitSyncTimeout(Expression expression)
        {
            if (expression == null) return false;
            ScriptDatum value = default;
            if (_code.Constants?.TryGetValue(expression, out value) != true &&
                !(expression is LiteralExpression literal && literal.TryGetConstant(ref value)) &&
                TryGetNumericConstant(expression, out var constant))
                value = ScriptDatum.FromNumber(constant);
            if (TypeCheckOps.TryGetInt32(value, out var milliseconds) && milliseconds >= SyncOps.Infinite)
            {
                if (milliseconds == SyncOps.Infinite) return false;
                EmitInt32(milliseconds);
                return true;
            }

            // Consume the actual stack representation. A coercing int cast would accept
            // fractions, strings or a wrapped out-of-range timeout.
            var kind = EmitExpression(expression);
            switch (kind)
            {
                case StackValueKind.Int32:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.Timeout32);
                    break;
                case StackValueKind.Int64 or StackValueKind.NumberInt64 or StackValueKind.UInt32 or StackValueKind.UInt64:
                    if (kind == StackValueKind.UInt32) _il.Emit(OpCodes.Conv_U8);
                    EmitInt32(kind is StackValueKind.UInt32 or StackValueKind.UInt64 ? 1 : 0);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.Timeout64);
                    break;
                case StackValueKind.Number:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.TimeoutNumber);
                    break;
                default:
                    ConvertToDatum(kind);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.Timeout);
                    break;
            }
            return true;
        }

        private void EmitSync(SyncStatement statement)
        {
            var target = EmitSyncTarget(statement.Target, out var savedBinding);
            var taken = DeclareLocal(typeof(bool));

            // Enter(ref taken) requires false even on a subsequent loop iteration.
            EmitInt32(0);
            _il.Emit(OpCodes.Stloc, taken);
            _il.BeginExceptionBlock();
            _il.Emit(OpCodes.Ldloc, target);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.Target);
            var skipBody = _il.DefineLabel();
            var timed = EmitSyncTimeout(statement.Timeout);
            if (!timed)
            {
                _il.Emit(OpCodes.Ldloca, taken);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.Enter);
            }
            else
            {
                _il.Emit(OpCodes.Ldloca, taken);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.TryEnter);
                _il.Emit(OpCodes.Ldloc, taken);
                _il.Emit(OpCodes.Brfalse, skipBody);
            }

            if (savedBinding != null) _savedOperands.Add(savedBinding, (target, StackValueKind.Datum));
            _protectedRegionDepth++;
            try { EmitStatement(statement.Body); }
            finally
            {
                _protectedRegionDepth--;
                if (savedBinding != null) _savedOperands.Remove(savedBinding);
            }
            _il.MarkLabel(skipBody);

            // No script catch here. Return and loop transfers use leave, exceptions propagate.
            _il.BeginFinallyBlock();
            var skipExit = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, taken);
            _il.Emit(OpCodes.Brfalse, skipExit);
            // Only the validated reference can have been acquired, even if a callback
            // reassigned the original binding while evaluating the timeout or body.
            _il.Emit(OpCodes.Ldloca, target);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumReference);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Sync.Exit);
            _il.MarkLabel(skipExit);
            _il.EndExceptionBlock();

            if (timed && statement.Failed != null)
            {
                var end = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, taken);
                _il.Emit(OpCodes.Brtrue, end);
                EmitStatement(statement.Failed);
                _il.MarkLabel(end);
            }
        }
    }
}
