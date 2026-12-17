using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed partial class TypedCilEmitter
    {
        private readonly Dictionary<Expression, (LocalBuilder Local, StackValueKind Kind)> _savedOperands =
            new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<Expression> _guardedRoots = new(ReferenceEqualityComparer.Instance);

        private bool TryEmitSavedOperand(Expression expression, out StackValueKind kind, StackValueKind preferred = StackValueKind.Any)
        {
            kind = default;
            if (expression == null || !_savedOperands.TryGetValue(expression, out var saved)) return false;
            if (saved.Kind == StackValueKind.Datum && preferred != StackValueKind.Datum)
            {
                var type = _code.GetExpressionType(expression);
                if (preferred == StackValueKind.Object && _code.GetNativeObjectType(expression) is { } native)
                {
                    _il.Emit(OpCodes.Ldloca, saved.Local);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumReference);
                    _il.Emit(OpCodes.Castclass, native.ClrType);
                    kind = StackValueKind.Object;
                    return true;
                }
                if (FlowValueTypeFacts.IsNumeric(type) || type == FlowValueType.Boolean)
                {
                    kind = EmitScalarDatumGetter(_il, type, saved.Local);
                    return true;
                }
                _il.Emit(OpCodes.Ldloc, saved.Local);
                kind = IsProvenValueType(type) ? EmitCheckedDatumConversion(type) : StackValueKind.Datum;
                return true;
            }
            _il.Emit(OpCodes.Ldloc, saved.Local);
            kind = saved.Kind;
            return true;
        }

        // Version only small, straight-line loops. The guard is after the
        // initializer and only reads a local. A replacement module can return
        // any value, including null, without changing the fallback semantics.
        private struct LoopAccess(TypedCilEmitter emitter, Statement loop) : IAstChildVisitor
        {
            private int _budget = 36;
            public LocalBuilder Receiver;
            public FlowValueType Type;
            public Dictionary<Expression, FlowValueType> Types;
            public bool Eligible => _budget >= 0 && Receiver != null;

            private bool Stable(LocalSlotId slot)
            {
                if (!slot.IsValid || emitter._code.WrittenLocals[slot.Value] != LocalWriteKind.None ||
                    emitter.TryGetCapturedIndex(slot, out _)) return false;
                for (var node = emitter._function.LocalSlots[slot.Value].Declaration; node != null; node = node.Parent)
                    if (node == loop) return false;
                return true;
            }

            public void Scan()
            {
                if (loop is ForStatement counted)
                {
                    Visit(counted.Body);
                    Visit(counted.Condition);
                    Visit(counted.Incrementor);
                }
                else
                {
                    var repeated = (WhileStatement)loop;
                    Visit(repeated.Condition);
                    Visit(repeated.Body);
                }
            }

            public void Visit(AstNode node)
            {
                if (node == null || --_budget < 0) return;
                switch (node)
                {
                    case BlockStatement or ExpressionStatement or VariableDeclaration { Pattern: null, DeclaredType: null }
                        or BinaryExpression or GroupExpression or LiteralExpression or NameExpression: break;
                    case AssignmentExpression { Left: NameExpression }:
                    case UnaryExpression { Expression: NameExpression }: break;
                    case GetElementExpression { Object: NameExpression read } element:
                        Access(read, element);
                        break;
                    default: _budget = -1; return;
                }
                AstTraversal.VisitChildren(node, ref this);
            }

            private void Access(NameExpression name, GetElementExpression read)
            {
                var code = emitter._code;
                var binding = code.GetName(name);
                var type = code.Prediction.Value.GetExpressionType(name);
                if (!binding.IsLocal || code.GetExpressionType(name) != FlowValueType.Dynamic ||
                    !FlowValueTypeFacts.IsPackedArray(type) || !FlowValueTypeFacts.IsNumeric(code.GetExpressionType(read.Index)) ||
                    !Stable(binding.Local) || emitter._locals[binding.Local.Value] is not { } local ||
                    local.LocalType != typeof(ScriptDatum) || Receiver != null && (Receiver != local || Type != type))
                {
                    _budget = -1;
                    return;
                }
                Receiver = local;
                Type = type;
                (Types ??= new())[read] = FlowValueTypeFacts.GetPackedElementType(type);
                Types[name] = type;
            }
        }

        private bool TryEmitGuardedLoop(Statement loop)
        {
            if (_code.Prediction?.Types == null) return false;
            var reads = new LoopAccess(this, loop);
            reads.Scan();
            if (!reads.Eligible) return false;
            void EmitBody()
            {
                if (loop is ForStatement statement) EmitForCore(statement);
                else EmitWhileCore((WhileStatement)loop);
            }

            var packed = TypedRuntimeMetadata.PackedArray(reads.Type);
            var fallback = _il.DefineLabel();
            var done = _il.DefineLabel();
            var wrapper = DeclareLocal(packed.Items.DeclaringType);
            var storage = DeclareLocal(packed.Items.FieldType);
            _il.Emit(OpCodes.Ldloca, reads.Receiver);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumReference);
            _il.Emit(OpCodes.Isinst, wrapper.LocalType);
            _il.Emit(OpCodes.Stloc, wrapper);
            _il.Emit(OpCodes.Ldloc, wrapper);
            _il.Emit(OpCodes.Brfalse, fallback);
            _il.Emit(OpCodes.Ldloc, wrapper);
            _il.Emit(OpCodes.Ldfld, packed.Items);
            _il.Emit(OpCodes.Stloc, storage);

            var original = _code;
            foreach (var read in reads.Types.Keys)
                if (read is NameExpression) _savedOperands.Add(read, (storage, packed.BufferKind));
            _code = original.WithGuardedTypes(reads.Types, null);
            EmitBody();
            foreach (var read in reads.Types.Keys)
                if (read is NameExpression) _savedOperands.Remove(read);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(fallback);
            _code = original.WithGuardedTypes(null, null);
            EmitBody();
            _code = original;
            _il.MarkLabel(done);
            return true;
        }

        private bool TryEmitGuardedExpression(Expression expression, out StackValueKind kind)
        {
            kind = default;
            if (_code.Prediction is not { } prediction ||
                prediction.Types == null && prediction.NativeTypes == null || _guardedRoots.Contains(expression)) return false;
            // A proven string addition already accepts either kind on the other side.
            if (expression is BinaryExpression add && add.Operator == Operator.Add &&
                _code.GetExpressionType(add) == FlowValueType.String) return false;
            var operands = GetGuardOperands(expression);
            if (operands == null) return false;
            Dictionary<Expression, FlowValueType> guards = null;
            Dictionary<Expression, HostNativeObjectDescriptor> nativeGuards = null;
            foreach (var operand in operands)
            {
                // Proven primitive/storage facts outrank a prediction. In
                // particular, do not widen an existing UInt32 native kernel
                // back to Number and introduce datum checks into its ABI.
                var actualType = _code.GetExpressionType(operand);
                if (IsProvenValueType(actualType) || _code.GetNativeObjectType(operand) != null) continue;
                var type = prediction.GetExpressionType(operand, actualType);
                if (prediction.GetNativeObjectType(operand) is { } native)
                {
                    (nativeGuards ??= new(ReferenceEqualityComparer.Instance))[operand] = native;
                    type = FlowValueType.Object;
                }
                else if (type == actualType || !CanGuardType(type)) continue;
                (guards ??= new(ReferenceEqualityComparer.Instance))[operand] = type;
            }
            if (guards == null) return false;

            var original = _code;
            var guardedCode = original.WithGuardedTypes(guards, nativeGuards);
            var resultType = FlowValueType.None;
            if (expression is BinaryExpression binary)
            {
                var left = guardedCode.GetExpressionType(binary.Left);
                var right = guardedCode.GetExpressionType(binary.Right);
                // ValueOps.Add already starts with the same two Number checks
                // and returns a datum. Let it handle two dynamic operands once.
                if (binary.Operator == Operator.Add && guards.Count == 2 &&
                    left == FlowValueType.Number && right == FlowValueType.Number) return false;
                resultType = FlowValueTypeFacts.BinaryResult(binary.Operator, left, right);
                // A single numeric hint may still leave both paths doing the
                // same dynamic operation. String concatenation has its own lowering.
                if (resultType == FlowValueType.Dynamic && left != FlowValueType.String && right != FlowValueType.String)
                    return false;
            }
            if (expression is SetPropertyExpression writeProperty && guardedCode.GetNativeObjectType(writeProperty.Object) == null ||
                expression is AssignmentExpression { Left: GetPropertyExpression writeTarget } &&
                    guardedCode.GetNativeObjectType(writeTarget.Object) == null) return false;
            if (expression is GetPropertyExpression readProperty &&
                guardedCode.GetNativeObjectType(readProperty.Object) == null &&
                TryGetStaticPropertyName(readProperty.Property, out var propertyName) &&
                !(FlowValueTypeFacts.IsPackedArray(guardedCode.GetExpressionType(readProperty.Object)) && propertyName == "length") &&
                !(_session.CompileSession.HostExports.TryGetNativeValue(guardedCode.GetExpressionType(readProperty.Object), out var valueOwner) &&
                    valueOwner.GetValueGetter(propertyName) != null)) return false;
            if (expression is GetElementExpression get && !CanImproveElementAccess(get.Object, get.Index, guardedCode) ||
                expression is SetElementExpression set && !CanImproveElementAccess(set.Object, set.Index, guardedCode) ||
                expression is AssignmentExpression { Left: GetElementExpression target } &&
                    !CanImproveElementAccess(target.Object, target.Index, guardedCode)) return false;
            if (expression is FunctionCallExpression call)
            {
                // A prediction is useful only if it changes dispatch. In particular,
                // an already direct call checks nullable native arguments itself.
                var ordinaryTarget = GetGuardCallTarget(call);
                object guardedTarget;
                _code = guardedCode;
                try { guardedTarget = GetGuardCallTarget(call); }
                finally { _code = original; }
                if (ReferenceEquals(ordinaryTarget, guardedTarget)) return false;
            }
            var saved = new List<(Expression Expression, (LocalBuilder Local, StackValueKind Kind) Previous)>();
            _guardedRoots.Add(expression);
            try
            {
                // Capture operands in script evaluation order, before selecting
                // either branch. A failed guard never repeats calls, getters or
                // argument evaluation and never assumes the old function identity.
                foreach (var operand in operands)
                {
                    _savedOperands.TryGetValue(operand, out var previous);
                    var operandKind = EmitExpression(operand);
                    // Preserve proven scalar storage across both branches. Only
                    // operands needing a runtime guard require a datum tag.
                    if (guards.ContainsKey(operand) || operandKind is not (StackValueKind.Int32 or StackValueKind.UInt32 or
                        StackValueKind.Int64 or StackValueKind.UInt64 or StackValueKind.Number or StackValueKind.NumberInt64 or StackValueKind.Boolean))
                    {
                        ConvertToDatum(operandKind);
                        operandKind = StackValueKind.Datum;
                    }
                    var local = DeclareLocal(GetStackClrType(operandKind));
                    _il.Emit(OpCodes.Stloc, local);
                    saved.Add((operand, previous));
                    _savedOperands[operand] = (local, operandKind);
                }

                var fallback = _il.DefineLabel();
                var done = _il.DefineLabel();
                foreach (var guard in guards)
                {
                    if (nativeGuards != null && nativeGuards.TryGetValue(guard.Key, out var native))
                        EmitObjectTypeGuard(_savedOperands[guard.Key].Local, native.ClrType, fallback);
                    else EmitTypeGuard(_savedOperands[guard.Key].Local, guard.Value, fallback);
                }

                // Only the immediate guarded operands and this operation are
                // refined. In particular, speculative local storage/shape facts
                // and facts about descendants cannot leak into the fast path.
                if (expression is BinaryExpression)
                    guards[expression] = resultType;
                else if (expression is UnaryExpression unary && guards.ContainsKey(unary.Expression))
                    guards[expression] = prediction.GetExpressionType(expression, original.GetExpressionType(expression));
                _code = guardedCode;
                var fastKind = EmitExpression(expression, StackValueKind.Datum);
                ConvertToDatum(fastKind);
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(fallback);
                _code = original;
                var slowKind = EmitExpression(expression, StackValueKind.Datum);
                ConvertToDatum(slowKind);
                _il.MarkLabel(done);
                kind = StackValueKind.Datum;
                return true;
            }
            finally
            {
                _code = original;
                _guardedRoots.Remove(expression);
                foreach (var item in saved)
                {
                    if (item.Previous.Local == null) _savedOperands.Remove(item.Expression);
                    else _savedOperands[item.Expression] = item.Previous;
                }
            }
        }

        private bool CanImproveElementAccess(Expression receiver, Expression index, TypedFunctionCode guardedCode) =>
            FlowValueTypeFacts.IsNumeric(guardedCode.GetExpressionType(index)) &&
                (FlowValueTypeFacts.IsPackedArray(guardedCode.GetExpressionType(receiver)) ||
                    guardedCode.GetNativeObjectType(receiver) is { IndexGetter: not null, IndexSetter: not null }) ||
            (_code.GetExpressionType(index) == FlowValueType.Int32) !=
                (guardedCode.GetExpressionType(index) == FlowValueType.Int32) ||
            FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(index)) !=
                FlowValueTypeFacts.IsNumberCompatible(guardedCode.GetExpressionType(index));

        private object GetGuardCallTarget(FunctionCallExpression call)
        {
            if (TryGetNativeCall(call, out _, out var entry)) return entry;
            if (call.Target is not GetPropertyExpression property ||
                !TryGetStaticPropertyName(property.Property, out var name)) return null;
            var receiver = property.Object;
            if (TryGetNativeMethodCall(call, receiver, name, out _, out var native)) return native;
            if (TryGetHostExportCall(call, receiver, name, out var host)) return host;
            return GetNativeValueCall(call, receiver, name);
        }

        private IReadOnlyList<Expression> GetGuardOperands(Expression expression)
        {
            switch (expression)
            {
                case BinaryExpression binary when binary.Operator != Operator.LogicalAnd &&
                    binary.Operator != Operator.LogicalOr:
                    return new[] { binary.Left, binary.Right };
                case UnaryExpression unary when unary.Operator == Operator.Negate ||
                    unary.Operator == Operator.LogicalNot || unary.Operator == Operator.BitwiseNot:
                    return new[] { unary.Expression };
                case GetPropertyExpression property:
                    return new[] { property.Object };
                case GetElementExpression element:
                    return new[] { element.Object, element.Index };
                case SetPropertyExpression property:
                    return new[] { property.Object, property.Value };
                case SetElementExpression element:
                    return new[] { element.Object, element.Index, element.Value };
                case AssignmentExpression { Left: GetPropertyExpression property } assignment:
                    return new[] { property.Object, assignment.Right };
                case AssignmentExpression { Left: GetElementExpression element } assignment:
                    return new[] { element.Object, element.Index, assignment.Right };
                case FunctionCallExpression call when call.Target is GetPropertyExpression property &&
                    !call.HasSpread:
                    var operands = new List<Expression>(call.Arguments.Count + 1) { property.Object };
                    operands.AddRange(call.Arguments);
                    return operands;
                case FunctionCallExpression call when call.Target is NameExpression name &&
                    _code.GetName(name).DirectFunction.IsValid && !call.HasSpread:
                    var nativeOperands = new List<Expression>(call.Arguments.Count + 1) { call.Target };
                    nativeOperands.AddRange(call.Arguments);
                    return nativeOperands;
                case NewExpression creation when !creation.Expression.HasSpread:
                    var constructorOperands = new List<Expression>(creation.Expression.Arguments.Count + 1)
                        { creation.Expression.Target };
                    constructorOperands.AddRange(creation.Expression.Arguments);
                    return constructorOperands;
                default:
                    return null;
            }
        }

        private static bool CanGuardType(FlowValueType type)
        {
            return type is FlowValueType.Null or FlowValueType.Number or FlowValueType.String or
                FlowValueType.Boolean or FlowValueType.Int64 or FlowValueType.UInt64 ||
                FlowValueTypeFacts.IsPackedArray(type);
        }

        private static bool IsProvenValueType(FlowValueType type)
        {
            return CanGuardType(type) || type is FlowValueType.Int32 or FlowValueType.UInt32;
        }

        private void EmitTypeGuard(LocalBuilder value, FlowValueType type, Label fallback)
        {
            if (FlowValueTypeFacts.IsPackedArray(type))
            {
                EmitObjectTypeGuard(value, TypedRuntimeMetadata.PackedArray(type).Items.DeclaringType, fallback);
                return;
            }
            var expected = type switch
            {
                FlowValueType.Null => ValueKind.Null,
                FlowValueType.Number => ValueKind.Number,
                FlowValueType.String => ValueKind.String,
                FlowValueType.Boolean => ValueKind.Boolean,
                FlowValueType.Int64 => ValueKind.Int64,
                FlowValueType.UInt64 => ValueKind.UInt64,
                _ => throw new InvalidOperationException("Unsupported guarded type.")
            };
            _il.Emit(OpCodes.Ldloca, value);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumKind);
            EmitInt32((int)expected);
            _il.Emit(OpCodes.Bne_Un, fallback);
        }

        private void EmitObjectTypeGuard(LocalBuilder value, Type expected, Label fallback)
        {
            _il.Emit(OpCodes.Ldloca, value);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumReference);
            _il.Emit(OpCodes.Isinst, expected);
            _il.Emit(OpCodes.Brfalse, fallback);
        }
    }
}
