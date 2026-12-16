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
        // Only substitute a single parameter read in a primitive predicate. The module
        // slot is writable, so an identity check must precede the substituted body.
        private bool TryInlinePredicate(FunctionCallExpression call, bool asCondition)
        {
            if (call.Arguments.Count != 1 || call.HasSpread || call.Target is not NameExpression name ||
                _session.Options.Optimization.Level == OptimizeOptions.Debug ||
                !_session.CompileSession.Capabilities.CanUseModuleDirectCall ||
                _code.GetName(name).ModuleSymbol is not { IsValid: true } symbol ||
                !_module.TryGetFunction(_module.Symbols[symbol].Declaration, out var target) ||
                !target.HasFixedModuleCall || target.Method == null || target.CallConvention != FunctionCallConvention.Fast1 ||
                target.IsDirectCallCandidate || target.IsReassigned || target.UpvalueSlots.Length != 0 ||
                target.Declaration.Parameters[0].DeclaredType != null || target.Declaration.ReturnType != null ||
                target.Declaration.Body is not BlockStatement { Functions.Count: 0, Statements.Count: 1 } block ||
                block.Statements[0] is not ReturnStatement { Expression: BinaryExpression comparison } ||
                comparison.Operator != Operator.Equal && comparison.Operator != Operator.NotEqual)
                return false;

            var operand = comparison.Left;
            var literal = comparison.Right;
            if (operand is LiteralExpression) (operand, literal) = (literal, operand);
            var typeTest = operand is UnaryExpression type && type.Operator == Operator.TypeOf;
            if (typeTest) operand = ((UnaryExpression)operand).Expression;
            if (operand is not NameExpression parameter ||
                _moduleCode.GetGeneric(target.Id).GetName(parameter).Local.Value != target.FirstParameterSlot ||
                literal is not LiteralExpression constant ||
                (typeTest ? constant.Token is not StringToken : constant.Token is not NullToken))
                return false;

            if (asCondition) ValidateCallBoundary(call);
            var callable = DeclareLocal(typeof(ScriptDatum));
            var argument = DeclareLocal(typeof(ScriptDatum));
            EmitCallTarget(name, null);
            _il.Emit(OpCodes.Stloc, callable);
            EmitDatum(call.Arguments[0]);
            _il.Emit(OpCodes.Stloc, argument);
            _il.Emit(OpCodes.Ldloc, callable);
            _il.Emit(OpCodes.Ldarg_0);
            ClosureMaterializer.EmitDelegate(_session, _il, target.Method, target.CallConvention, target);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.MatchesModuleEntry);
            var fallback = _il.DefineLabel();
            var done = _il.DefineLabel();
            _il.Emit(OpCodes.Brfalse, fallback);
            _il.Emit(OpCodes.Ldloc, argument);
            if (typeTest)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TypeOfString);
                EmitLiteral(constant);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringEqual);
            }
            else _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumIsNull);
            if (comparison.Operator == Operator.NotEqual) EmitBooleanNot();
            if (!asCondition) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromBoolean);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(fallback);
            _il.Emit(OpCodes.Ldloc, callable);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, argument);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Invoke[1]);
            if (asCondition) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
            _il.MarkLabel(done);
            return true;
        }
    }
}
