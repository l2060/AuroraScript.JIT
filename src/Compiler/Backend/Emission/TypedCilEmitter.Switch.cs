using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using System;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private void EmitSwitch(SwitchStatement statement)
        {
            var plan = _function.Switches[statement];
            var end = _il.DefineLabel();
            var entries = new Label[statement.Arms.Count];
            for (var i = 0; i < entries.Length; i++) entries[i] = _il.DefineLabel();
            var miss = statement.HasDefault ? entries[^1] : end;

            var catchBreak = _function.LoopsWithFinallyTransfer?.Contains(statement) == true;
            if (catchBreak)
            {
                _il.BeginExceptionBlock();
                _protectedRegionDepth++;
            }
            _breakLabels.Push(new LoopTarget(end, _protectedRegionDepth, _finallyDepth));
            try
            {
                if (!TryEmitJumpTable(statement, plan, entries, miss))
                {
                    var selector = DeclareLocal(typeof(ScriptDatum));
                    EmitDatum(statement.Selector);
                    _il.Emit(OpCodes.Stloc, selector);
                    foreach (var (value, arm) in plan.Cases)
                    {
                        _il.Emit(OpCodes.Ldloc, selector);
                        ConvertToDatum(EmitConstant(value, FlowValueType.Dynamic));
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StrictEqualBoolean);
                        _il.Emit(OpCodes.Brtrue, entries[arm]);
                    }
                }
                _il.Emit(OpCodes.Br, miss);
                for (var i = 0; i < entries.Length; i++)
                {
                    _il.MarkLabel(entries[i]);
                    EmitStatement(statement.Arms[i].Body);
                    if (i + 1 < entries.Length) _il.Emit(OpCodes.Br, end);
                }
                _il.MarkLabel(end);
            }
            finally
            {
                _breakLabels.Pop();
                if (catchBreak) _protectedRegionDepth--;
            }
            if (catchBreak)
            {
                // Continue still belongs to the enclosing loop.
                _il.BeginCatchBlock(TypedRuntimeMetadata.LoopTransferSignalType);
                var leave = _il.DefineLabel();
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.IsContinue);
                _il.Emit(OpCodes.Brfalse, leave);
                _il.Emit(OpCodes.Rethrow);
                _il.MarkLabel(leave);
                _il.EndExceptionBlock();
            }
        }

        private bool TryEmitJumpTable(SwitchStatement statement, SwitchPlan plan, Label[] entries, Label miss)
        {
            if (plan.Cases.Count < 4) return false;
            var min = int.MaxValue;
            var max = int.MinValue;
            foreach (var (value, _) in plan.Cases)
            {
                if (!TypeCheckOps.TryGetInt32(value, out var n)) return false;
                min = Math.Min(min, n);
                max = Math.Max(max, n);
            }
            var span = (long)max - min + 1;
            if (span > 2L * plan.Cases.Count) return false;
            var table = new Label[span];
            Array.Fill(table, miss);
            foreach (var (value, arm) in plan.Cases)
            {
                TypeCheckOps.TryGetInt32(value, out var n);
                table[n - min] = entries[arm];
            }
            if (_code.GetExpressionType(statement.Selector) == FlowValueType.Int32)
                EmitInt32Operand(statement.Selector);
            else
            {
                var index = DeclareLocal(typeof(int));
                EmitDatum(statement.Selector);
                _il.Emit(OpCodes.Ldloca, index);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TryGetInt32);
                _il.Emit(OpCodes.Brfalse, miss);
                _il.Emit(OpCodes.Ldloc, index);
            }
            if (min != 0)
            {
                EmitInt32(min);
                _il.Emit(OpCodes.Sub);
            }
            _il.Emit(OpCodes.Switch, table);
            return true;
        }
    }
}
