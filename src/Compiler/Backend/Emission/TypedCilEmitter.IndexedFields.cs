using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Tokens;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private static void RejectFieldDelete(DeleteStatement statement, string name) =>
            throw new AuroraCompilationException(AuroraCompilationStage.Emission, statement,
                $"Cannot delete declared field '{name}'.");

        private StackValueKind EmitIndexedField(TypeDeclaration shape, Expression owner, Expression index,
            AstNode operation, bool materializeCallable = true)
        {
            var literal = (index as LiteralExpression)?.Token as StringToken;
            var contract = TypeReferenceFacts.GetFieldContract(shape, literal?.Value);
            if (operation is DeleteStatement delete && contract != null) RejectFieldDelete(delete, literal.Value);
            if (operation is SetElementExpression write) ValidateBoundary(write.Value, contract);
            if (operation is CompoundExpression update) ValidateBoundary(update, contract);

            var receiver = DeclareLocal(typeof(ScriptDatum));
            ConvertToDatum(EmitExpression(owner, memberReceiver: true));
            _il.Emit(OpCodes.Stloc, receiver);
            var key = DeclareLocal(typeof(ScriptDatum));
            EmitDatum(index);
            LocalBuilder name = null;
            if (literal == null)
            {
                name = DeclareLocal(typeof(string));
                _il.Emit(OpCodes.Ldloca, name);
                _il.Emit(OpCodes.Call, typeof(ObjectOps).GetMethod(nameof(ObjectOps.NormalizeFieldIndex)));
            }
            _il.Emit(OpCodes.Stloc, key);

            void LoadAddress()
            {
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldloc, key);
                if (operation is not DeleteStatement) _il.Emit(OpCodes.Ldarg_0);
            }

            // Pass context and the evaluated name before the value to the shared check.
            void BeginCheck()
            {
                if (name == null) return;
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, name);
            }

            void EndCheck()
            {
                if (name == null) EmitDatumBoundary(contract, materializeCallable: materializeCallable);
                else
                {
                    _il.Emit(operation is DeleteStatement ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Call, GetIndexedCheck(shape));
                }
            }

            if (operation is DeleteStatement)
            {
                if (name != null)
                {
                    BeginCheck();
                    EmitNull();
                    EndCheck();
                    _il.Emit(OpCodes.Pop);
                }
                _il.Emit(OpCodes.Ldarg_0);
                LoadAddress();
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DeleteElement);
                return StackValueKind.Void;
            }

            if (operation is SetElementExpression set)
            {
                LoadAddress();
                BeginCheck();
                EmitDatum(set.Value);
                EndCheck();
                _il.Emit(OpCodes.Call, typeof(ObjectOps).GetMethod(nameof(ObjectOps.SetElementContext)));
                return StackValueKind.Datum;
            }

            BeginCheck();
            LoadAddress();
            _il.Emit(OpCodes.Call, typeof(ObjectOps).GetMethod(nameof(ObjectOps.GetElementContext)));
            EndCheck();
            if (operation is GetElementExpression) return StackValueKind.Datum;

            var old = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, old);
            LoadAddress();
            BeginCheck();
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
            EndCheck();
            _il.Emit(OpCodes.Call, typeof(ObjectOps).GetMethod(nameof(ObjectOps.SetElementContext)));
            if (postfix)
            {
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Ldloc, old);
            }
            return StackValueKind.Datum;
        }

        // One dispatcher per shape, only emitted for computed keys. Extra fields stay dynamic.
        private MethodInfo GetIndexedCheck(TypeDeclaration shape)
        {
            var checks = _session.IndexedChecks;
            if (checks.TryGetValue(shape, out var method)) return method;
            var entry = _session.Builder.DefineMethod(_module.Source.FullPath,
                shape.Name.Value + "$field" + checks.Count, typeof(ScriptDatum),
                [typeof(ScriptContext), typeof(string), typeof(ScriptDatum), typeof(bool)]);
            checks.Add(shape, entry.Method);
            var previous = _il;
            _il = entry.IL;
            try
            {
                var equals = typeof(string).GetMethod("op_Equality", [typeof(string), typeof(string)]);
                foreach (var field in shape.Fields)
                {
                    var next = _il.DefineLabel();
                    var check = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldarg_1);
                    _session.Builder.LoadStringConstant(_il, field.Name.Value);
                    _il.Emit(OpCodes.Call, equals);
                    _il.Emit(OpCodes.Brfalse, next);
                    _il.Emit(OpCodes.Ldarg_3);
                    _il.Emit(OpCodes.Brfalse, check);
                    _session.Builder.LoadStringConstant(_il, $"Cannot delete declared field '{field.Name.Value}'.");
                    _il.Emit(OpCodes.Newobj, typeof(AuroraRuntimeException).GetConstructor([typeof(string)]));
                    _il.Emit(OpCodes.Throw);
                    _il.MarkLabel(check);
                    _il.Emit(OpCodes.Ldarg_2);
                    EmitDatumBoundary(field.Type, shape.Parent as ModuleDeclaration);
                    _il.Emit(OpCodes.Ret);
                    _il.MarkLabel(next);
                }
                _il.Emit(OpCodes.Ldarg_2);
                _il.Emit(OpCodes.Ret);
            }
            finally { _il = previous; }
            return entry.Method;
        }
    }
}
