using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Tokens;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        // Each argument is read exactly once, in parameter order. The module
        // slot is writable, so an identity check must precede the substituted body.
        private bool TryInlinePrimitive(FunctionCallExpression call, bool asCondition)
        {
            var arity = call.Arguments.Count;
            if (arity is not (1 or 2) || call.HasSpread || call.Target is not NameExpression name ||
                _session.Options.Optimization.Level == OptimizeOptions.Debug ||
                !_session.CompileSession.Capabilities.CanUseModuleDirectCall ||
                _code.GetName(name).ModuleSymbol is not { IsValid: true } symbol ||
                !_module.TryGetFunction(_module.Symbols[symbol].Declaration, out var target) ||
                !target.HasFixedModuleCall || target.Method == null || target.CallConvention != GetFastConvention(arity) ||
                target.IsDirectCallCandidate || target.IsReassigned || target.UpvalueSlots.Length != 0 ||
                target.Declaration.Body is not BlockStatement { Functions.Count: 0, Statements.Count: 1 } block ||
                block.Statements[0] is not ReturnStatement { Expression: BinaryExpression binary })
                return false;

            var contract = target.Declaration.Parameters[0].DeclaredType?.DisplayName;
            var code = _moduleCode.GetGeneric(target.Id);
            var numeric = false;
            var typeTest = false;
            LiteralExpression constant = null;
            if (arity == 2)
            {
                if (binary.Operator != Operator.Add || target.Declaration.ReturnType != null ||
                    contract is not (null or "Number" or "int32") ||
                    target.Declaration.Parameters[1].DeclaredType?.DisplayName != contract ||
                    binary.Left is not NameExpression left || binary.Right is not NameExpression right ||
                    code.GetName(left).Local.Value != target.FirstParameterSlot ||
                    code.GetName(right).Local.Value != target.FirstParameterSlot + 1)
                    return false;
            }
            else
            {
                numeric = contract == "Number" && target.Declaration.ReturnType?.DisplayName is null or "Number" &&
                    (binary.Operator == Operator.Add || binary.Operator == Operator.Subtract ||
                     binary.Operator == Operator.Multiply) &&
                    binary.Right is LiteralExpression number && LiteralTypeFacts.GetType(number) == FlowValueType.Int32;
                if (!numeric && (contract != null || target.Declaration.ReturnType != null ||
                    binary.Operator != Operator.Equal && binary.Operator != Operator.NotEqual)) return false;

                var operand = binary.Left;
                var literal = binary.Right;
                if (operand is LiteralExpression) (operand, literal) = (literal, operand);
                typeTest = operand is UnaryExpression type && type.Operator == Operator.TypeOf;
                if (typeTest) operand = ((UnaryExpression)operand).Expression;
                constant = literal as LiteralExpression;
                if (operand is not NameExpression parameter ||
                    code.GetName(parameter).Local.Value != target.FirstParameterSlot || constant == null ||
                    (numeric ? typeTest : typeTest ? constant.Token is not StringToken : constant.Token is not NullToken))
                    return false;
            }

            if (asCondition) ValidateCallBoundary(call);
            var callable = DeclareLocal(typeof(ScriptDatum));
            var argument = DeclareLocal(typeof(ScriptDatum));
            EmitCallTarget(name, null);
            _il.Emit(OpCodes.Stloc, callable);
            EmitDatum(call.Arguments[0]);
            _il.Emit(OpCodes.Stloc, argument);
            LocalBuilder second = null;
            if (arity == 2)
            {
                second = DeclareLocal(typeof(ScriptDatum));
                EmitDatum(call.Arguments[1]);
                _il.Emit(OpCodes.Stloc, second);
            }
            _il.Emit(OpCodes.Ldloc, callable);
            _il.Emit(OpCodes.Ldarg_0);
            ClosureMaterializer.EmitDelegate(_session, _il, target.Method, target.CallConvention, target);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.MatchesModuleEntry);
            var fallback = _il.DefineLabel();
            var done = _il.DefineLabel();
            _il.Emit(OpCodes.Brfalse, fallback);
            if (arity == 2)
            {
                EmitInlineSum(call, contract, argument, second, fallback);
                if (asCondition) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
            }
            else if (numeric)
            {
                var actual = _code.GetExpressionType(call.Arguments[0]);
                EmitInlineArgumentGuard(contract, actual, argument, fallback);
                var n = (int)((NumberToken)constant.Token).NumberValue;
                if (actual is FlowValueType.Int64 or FlowValueType.UInt64 or FlowValueType.Number)
                {
                    var kind = EmitScalarDatumGetter(_il, actual, argument);
                    if (actual == FlowValueType.Number) _il.Emit(OpCodes.Ldc_R8, (double)n);
                    else _il.Emit(OpCodes.Ldc_I8, (long)n);
                    EmitArithmeticOperator(binary.Operator);
                    ConvertToDatum(kind);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, argument);
                    EmitInt32(n);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromInt32);
                    _il.Emit(OpCodes.Call, GetDynamicBinary(binary.Operator));
                }
                if (asCondition) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, argument);
                if (typeTest)
                {
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TypeOfString);
                    EmitLiteral(constant);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringEqual);
                }
                else _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumIsNull);
                if (binary.Operator == Operator.NotEqual) EmitBooleanNot();
                if (!asCondition) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromBoolean);
            }
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(fallback);
            _il.Emit(OpCodes.Ldloc, callable);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, argument);
            if (arity == 2) _il.Emit(OpCodes.Ldloc, second);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Invoke[arity]);
            if (asCondition) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
            _il.MarkLabel(done);
            return true;
        }

        private void EmitInlineSum(FunctionCallExpression call, string contract,
            LocalBuilder argument, LocalBuilder second, Label fallback)
        {
            var left = _code.GetExpressionType(call.Arguments[0]);
            var right = _code.GetExpressionType(call.Arguments[1]);
            EmitInlineArgumentGuard(contract, left, argument, fallback);
            EmitInlineArgumentGuard(contract, right, second, fallback);
            if (contract == "int32" || FlowValueTypeFacts.IsNumberCompatible(left) && FlowValueTypeFacts.IsNumberCompatible(right))
            {
                // int32 sums fit exactly in a double, including results outside int32.
                EmitScalarDatumGetter(_il, FlowValueType.Number, argument);
                EmitScalarDatumGetter(_il, FlowValueType.Number, second);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNumber);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, argument);
                _il.Emit(OpCodes.Ldloc, second);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Add);
            }
        }

        // Preserve conversions and error locations by invoking the saved callee on a guard miss.
        private void EmitInlineArgumentGuard(string contract, FlowValueType actual, LocalBuilder argument, Label fallback)
        {
            if (contract == "int32" && actual != FlowValueType.Int32)
                EmitTypeGuard(argument, FlowValueType.Int32, fallback);
            else if (contract == "Number" && !FlowValueTypeFacts.IsKnownNumeric(actual))
            {
                _il.Emit(OpCodes.Ldloca, argument);
                _il.Emit(OpCodes.Call, typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.IsNumeric)).GetMethod);
                _il.Emit(OpCodes.Brfalse, fallback);
            }
        }
    }
}
