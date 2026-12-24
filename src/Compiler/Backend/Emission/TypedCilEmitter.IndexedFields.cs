using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Tokens;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private static void RejectFieldDelete(DeleteStatement statement, string name) =>
            throw new AuroraCompilationException(AuroraCompilationStage.Emission, statement,
                $"Cannot delete declared field '{name}'.", "AS2107");

        private StackValueKind EmitIndexedField(TypeDeclaration shape, Expression owner, Expression index,
            AstNode operation)
        {
            var literal = (index as LiteralExpression)?.Token as StringToken;
            var contract = TypeReferenceFacts.GetFieldContract(shape, literal?.Value);
            if (operation is DeleteStatement delete && contract != null) RejectFieldDelete(delete, literal.Value);
            if (operation is SetElementExpression write && contract != null)
                return EmitDeclaredStore(shape, owner, literal.Value, contract, write.Value);
            if (contract != null && operation is CompoundExpression or UnaryExpression)
                return EmitDeclaredUpdate(owner, literal.Value, contract, operation);

            var receiver = DeclareLocal(typeof(ScriptDatum));
            ConvertToDatum(EmitExpression(owner, memberReceiver: true));
            _il.Emit(OpCodes.Stloc, receiver);
            var key = DeclareLocal(typeof(ScriptDatum));
            EmitDatum(index);
            // A computed key may invoke user code. Normalize once for read-modify-write.
            if (literal == null && operation is CompoundExpression or UnaryExpression)
                _il.Emit(OpCodes.Call, typeof(ObjectOps).GetMethod(nameof(ObjectOps.NormalizeFieldIndex)));
            _il.Emit(OpCodes.Stloc, key);

            void LoadAddress()
            {
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldloc, key);
                if (operation is not DeleteStatement) _il.Emit(OpCodes.Ldarg_0);
            }

            // The actual receiver owns the contract, including writes through weak aliases.
            if (operation is DeleteStatement)
            {
                _il.Emit(OpCodes.Ldarg_0);
                LoadAddress();
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DeleteElement);
                return StackValueKind.Void;
            }

            if (operation is SetElementExpression set)
            {
                LoadAddress();
                EmitDatum(set.Value);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetElementContext);
                return StackValueKind.Datum;
            }

            LoadAddress();
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetElementContext);
            if (operation is GetElementExpression) return StackValueKind.Datum;
            if (operation is CompoundExpression coalesce && coalesce.Operator == Operator.CompoundCoalesce)
            {
                var end = BranchIfNotNull();
                LoadAddress();
                EmitDatum(coalesce.Right);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetElementContext);
                _il.MarkLabel(end);
                return StackValueKind.Datum;
            }

            var old = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, old);
            LoadAddress();
            _il.Emit(OpCodes.Ldloc, old);
            var postfix = false;
            if (operation is CompoundExpression compound)
            {
                EmitMemberCompoundValue(compound, StackValueKind.Datum, null);
            }
            else
            {
                var op = ((UnaryExpression)operation).Operator;
                postfix = op == Operator.PostIncrement || op == Operator.PostDecrement;
                _il.Emit(OpCodes.Ldc_R8, op == Operator.PreIncrement || op == Operator.PostIncrement ? 1d : -1d);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ChangeByOne);
            }
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetElementContext);
            if (postfix)
            {
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Ldloc, old);
            }
            return StackValueKind.Datum;
        }
    }
}
