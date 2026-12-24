using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tokens;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private static readonly FieldInfo ScriptTypes = typeof(ScriptGlobal).GetField(
            nameof(ScriptGlobal.ScriptTypes), BindingFlags.Instance | BindingFlags.NonPublic);

        private void EmitDescriptor(StructurePlan plan)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.ContextGlobal);
            if (plan.Type.IsAnonymous)
            {
                _session.Builder.LoadStringConstant(_il, plan.Identity);
                _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.GetAnonymous)));
                return;
            }
            _il.Emit(OpCodes.Ldfld, ScriptTypes);
            EmitInt32(plan.Index);
            _il.Emit(OpCodes.Ldelem_Ref);
        }

        // Persist only layout data and the few non-builtin field validators.
        // A domain owns the table, so loading a compiled assembly needs no AST.
        internal MethodInfo EmitScriptTypes()
        {
            var plans = _session.CompileSession.Structures;
            var entry = _session.Builder.DefineMethod(_module.Source.FullPath, "$scriptTypes",
                typeof(void), [typeof(ScriptContext)]);
            _il = entry.IL;
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.ContextGlobal);
            EmitInt32(plans.Count);
            _il.Emit(OpCodes.Newarr, typeof(ScriptTypeDescriptor));
            foreach (var plan in plans.Values)
            {
                _il.Emit(OpCodes.Dup);
                EmitInt32(plan.Index);
                _session.Builder.LoadStringConstant(_il, plan.Identity);
                EmitInt32(plan.Contracts.Length);
                EmitInt32(plan.Type.IsAnonymous ? 1 : 0);
                _il.Emit(OpCodes.Newobj, typeof(ScriptTypeDescriptor).GetConstructor([typeof(string), typeof(int), typeof(bool)]));
                for (int i = 0; i < plan.Contracts.Length; i++)
                {
                    var field = plan.Type.Fields[i];
                    var nested = field.Type?.Declaration is TypeDeclaration child ? plans[child].Index : -1;
                    _il.Emit(OpCodes.Dup);
                    EmitInt32(i);
                    _session.Builder.LoadStringConstant(_il, field.Name.Value);
                    _session.Builder.LoadStringConstant(_il, plan.Contracts[i] ?? string.Empty);
                    bool builtin = FlowValueTypeFacts.TryGetCheckedType(field.Type?.Name, out var kind);
                    EmitInt32((int)kind);
                    EmitInt32(nested);
                    if (field.Type == null || builtin || nested >= 0) _il.Emit(OpCodes.Ldnull);
                    else EmitStoreValidator($"$field{plan.Index}_{i}", field.Type, (ModuleDeclaration)plan.Type.Parent);
                    _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.Define)));
                }
                _il.Emit(OpCodes.Stelem_Ref);
            }
            _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.Install)));
            _il.Emit(OpCodes.Ret);
            return entry.Method;
        }

        private void EmitStoreValidator(string name, TypeReference type, ModuleDeclaration scope)
        {
            var entry = _session.Builder.DefineMethod(_module.Source.FullPath, name,
                typeof(ScriptDatum), [typeof(ScriptContext), typeof(ScriptDatum)]);
            var previous = _il;
            _il = entry.IL;
            try
            {
                _il.Emit(OpCodes.Ldarg_1);
                EmitDatumBoundary(type, scope);
                _il.Emit(OpCodes.Ret);
            }
            finally { _il = previous; }
            ClosureMaterializer.EmitDelegate(_session, _il, entry.Method, FunctionCallConvention.Fast1);
        }

        private bool ValidateScriptValue(Expression value, TypeDeclaration target, bool assertion)
        {
            while (value is GroupExpression { Expressions.Count: 1 } group) value = group.Expression;
            if (_code.GetExpressionType(value) == FlowValueType.Null) return true;
            var source = _code.GetShape(_module, value);
            var plans = _session.CompileSession.Structures;
            if (source != null && plans[target].Accepts(plans[source])) return true;
            if (assertion && value is not MapExpression)
                return false;
            if (value is MapExpression { ConstructedType: null })
                throw new AuroraCompilationException(AuroraCompilationStage.Emission, value,
                    $"Expected a proven {target.Name.Value} instance. Use new {target.Name.Value} {{ ... }} to construct it.", "AS2101");
            throw new AuroraCompilationException(AuroraCompilationStage.Emission, value,
                $"Expected a proven {target.Name.Value} instance. Construct it with new {target.Name.Value} {{ ... }} or assert a dynamic value with as {target.Name.Value}.", "AS2101");
        }

        private void EmitDeclaredValue(Expression value, TypeReference type)
        {
            ConvertToDatum(EmitBoundary(value, type, StackValueKind.Datum));
            if (type.Name == "Object")
                _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.RequireData)));
        }

        private void EmitFieldAddress(StructurePlan plan, string name)
        {
            EmitDescriptor(plan);
            EmitInt32(plan.Slot(name));
        }

        private StackValueKind EmitFieldConversion(TypeReference type, StackValueKind preferred = StackValueKind.Any) =>
            FlowValueTypeFacts.TryGetCheckedType(type.Name, out var builtin)
                ? EmitCheckedDatumConversion(FlowValueTypeFacts.FromCheckedType(builtin), preferred)
                : StackValueKind.Datum;

        private StackValueKind EmitStructuralField(Expression owner, string name, TypeReference type, StackValueKind preferred)
        {
            _observer?.Site(_function, EmissionSite.DeclaredFieldRead, owner.Parent ?? owner, name);
            var plan = _session.CompileSession.Structures[_code.GetShape(_module, owner)];
            ConvertToDatum(EmitExpression(owner, memberReceiver: true));
            EmitFieldAddress(plan, name);
            _il.Emit(OpCodes.Call, ReadField);
            // Reads of declared slots are already checked at every write.
            return preferred == StackValueKind.Datum ? StackValueKind.Datum : EmitFieldConversion(type, preferred);
        }

        private static readonly MethodInfo ReadField = typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.Read));
        private static readonly MethodInfo WriteField = typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.Write));

        // Evaluate the receiver once. The RHS can run user code, so check the
        // freeze flag at the final write even for a statically known slot.
        private StackValueKind EmitDeclaredUpdate(Expression owner, string name, TypeReference type, AstNode operation)
        {
            var plan = _session.CompileSession.Structures[_code.GetShape(_module, owner)];
            var receiver = DeclareLocal(typeof(ScriptDatum));
            ConvertToDatum(EmitExpression(owner, memberReceiver: true));
            _il.Emit(OpCodes.Stloc, receiver);
            _il.Emit(OpCodes.Ldloc, receiver);
            EmitFieldAddress(plan, name);
            if (operation is CompoundExpression coalesce && coalesce.Operator == Operator.CompoundCoalesce)
            {
                _il.Emit(OpCodes.Call, ReadField);
                var end = BranchIfNotNull();
                _il.Emit(OpCodes.Ldloc, receiver);
                EmitFieldAddress(plan, name);
                EmitDeclaredValue(coalesce.Right, type);
                _il.Emit(OpCodes.Call, WriteField);
                _il.MarkLabel(end);
                return StackValueKind.Datum;
            }
            _il.Emit(OpCodes.Ldloc, receiver);
            EmitFieldAddress(plan, name);
            _il.Emit(OpCodes.Call, ReadField);
            LocalBuilder old = null;
            if (operation is CompoundExpression compound)
            {
                ValidateBoundary(compound, type);
                EmitMemberCompoundValue(compound, EmitFieldConversion(type), type);
            }
            else
            {
                var op = ((UnaryExpression)operation).Operator;
                if (op == Operator.PostIncrement || op == Operator.PostDecrement)
                {
                    old = DeclareLocal(typeof(ScriptDatum));
                    _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Stloc, old);
                }
                _il.Emit(OpCodes.Ldc_R8, op == Operator.PreIncrement || op == Operator.PostIncrement ? 1d : -1d);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ChangeByOne);
                EmitDatumBoundary(type);
            }
            _il.Emit(OpCodes.Call, WriteField);
            if (old != null)
            {
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Ldloc, old);
            }
            return StackValueKind.Datum;
        }

        private StackValueKind EmitDeclaredStore(TypeDeclaration shape, Expression owner,
            string name, TypeReference type, Expression value)
        {
            var plan = _session.CompileSession.Structures[shape];
            ConvertToDatum(EmitExpression(owner, memberReceiver: true));
            EmitFieldAddress(plan, name);
            EmitDeclaredValue(value, type);
            _il.Emit(OpCodes.Call, WriteField);
            return StackValueKind.Datum;
        }

        private void EmitDocumentField(LocalBuilder instance, int slot, string key,
            TypedDocumentExpression document, TypeReference contract)
        {
            var previous = _typedDocumentPath;
            _typedDocumentPath = AppendTDocPropertyPath(previous ?? "$", key);
            try
            {
                if (contract == null)
                {
                    EmitDatum(document);
                    return;
                }
                if (document.Kind != TypedDocumentValueKind.Expression ||
                    document.Contract != null && !document.Contract.RefersToSameType(contract))
                {
                    EmitDeclaredValue(document, contract);
                    return;
                }

                // Evaluate the operand once. The instance's normal store validator
                // supplies a checked dynamic boundary with a precise document path.
                if (GetDocumentInputType(document.Value) != FlowValueType.Dynamic)
                {
                    EmitDeclaredValue(document.Value, contract);
                    return;
                }
                _il.Emit(OpCodes.Ldloc, instance);
                EmitInt32(slot);
                _il.Emit(OpCodes.Ldarg_0);
                EmitDatum(document.Value);
                _session.Builder.LoadStringConstant(_il, _typedDocumentPath);
                _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.CheckInitializer)));
            }
            finally { _typedDocumentPath = previous; }
        }

        private StackValueKind EmitTypedInitializer(MapExpression expression, StructurePlan plan)
        {
            var slots = DeclareLocal(typeof(ScriptDatum[]));
            EmitInt32(expression.Entries.Count);
            _il.Emit(OpCodes.Newarr, typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, slots);
            var instance = DeclareLocal(typeof(ScriptObject));
            EmitDescriptor(plan);
            _il.Emit(OpCodes.Ldloc, slots);
            _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.Create)));
            _il.Emit(OpCodes.Stloc, instance);
            foreach (var entry in expression.Entries)
            {
                var key = GetMapEntryKey(entry);
                var value = GetMapEntryValue(entry);
                var slot = plan.Slot(key);
                if (slot >= 0)
                {
                    _il.Emit(OpCodes.Ldloc, slots);
                    EmitInt32(slot);
                    var contract = plan.Type.Fields[slot].Type;
                    if (value is TypedDocumentExpression document)
                        EmitDocumentField(instance, slot, key, document, contract);
                    else EmitDeclaredValue(value, contract);
                    _il.Emit(OpCodes.Stelem, typeof(ScriptDatum));
                    if (entry is MapKeyValueExpression { ReadOnly: true })
                    {
                        _il.Emit(OpCodes.Ldloc, instance);
                        _session.Builder.LoadStringConstant(_il, key);
                        _il.Emit(OpCodes.Call, typeof(ScriptTypeDescriptor).GetMethod(nameof(ScriptTypeDescriptor.MarkReadOnly)));
                    }
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, instance);
                    _session.Builder.LoadStringConstant(_il, key);
                    EmitDatumAtTDocProperty(value, key);
                    EmitInt32(entry is MapKeyValueExpression { ReadOnly: true } ? 0 : 1);
                    EmitInt32(1);
                    _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.ScriptObjectDefineDatum);
                }
            }
            _il.Emit(OpCodes.Ldloc, instance);
            return StackValueKind.Object;
        }
    }
}
