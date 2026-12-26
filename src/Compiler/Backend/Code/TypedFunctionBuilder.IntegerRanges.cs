using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using IntegerRanges = System.Collections.Generic.Dictionary<int, (long Min, long Max)>;

namespace AuroraScript.Compiler.Backend.Code
{
    internal static partial class TypedFunctionBuilder
    {
        private sealed partial class TypeAnalyzer
        {
            private IntegerRanges _guardedIntegerRanges;
            private Stack<IntegerRanges> _freeRanges;
            private IntegerRanges _invariantIntegerRanges;
            private Dictionary<BinaryExpression, NameExpression> _reducedDividends;

            private bool TryGetDivisionRange(BinaryExpression division, out long min, out long max)
            {
                min = max = 0;
                if (!TryGetIntegerRange(division.Right, out var divisor, out var upper) ||
                    divisor != upper || divisor <= 0 || divisor > TypeCheckOps.MaxSafeInteger) return false;

                // Dropping a remainder is legal only for two reads of the same
                // stable local and a side-effect-free modulus equal to the divisor.
                if (UnwrapGroups(division.Left) is BinaryExpression sub && sub.Operator == Operator.Subtract &&
                    UnwrapGroups(sub.Left) is NameExpression name && _names.TryGetValue(name, out var binding) &&
                    binding.IsLocal && !IsCaptured(binding.Local) &&
                    UnwrapGroups(sub.Right) is BinaryExpression rem && rem.Operator == Operator.Modulo &&
                    IsLocalName(UnwrapGroups(rem.Left), binding.Local) &&
                    TryEvaluateInt32Constant(UnwrapGroups(rem.Right), out var modulus) && modulus == divisor &&
                    TryGetIntegerRange(name, out var low, out var high) && TypeCheckOps.IsSafeIntegerRange(low, high))
                {
                    (_reducedDividends ??= new(ReferenceEqualityComparer.Instance))[division] = name;
                }
                else if (!TryGetIntegerRange(division.Left, out low, out high) ||
                    !TypeCheckOps.IsSafeIntegerRange(low, high) ||
                    divisor != 1 && (low != high || low % divisor != 0)) return false;

                min = low / divisor;
                max = high / divisor;
                return true;
            }

            private static bool TryGetPositiveStep(AstNode write, out int step)
            {
                step = 1;
                if (write is UnaryExpression unary)
                    return unary.Operator == Operator.PreIncrement || unary.Operator == Operator.PostIncrement;
                return write is CompoundExpression compound && compound.Operator.SimplerOperator == Operator.Add &&
                    TryEvaluateInt32Constant(compound.Right, out step) && step > 0;
            }

            // Bounds are scoped to a dominating condition. Writes invalidate
            // them even when only one branch of a join changes the index.
            private List<(int Index, int Receiver, long Offset)> _indexBounds;
            private int IndexBoundCount => _indexBounds?.Count ?? 0;

            private void RestoreIndexBounds(int count) => _indexBounds?.RemoveRange(count, _indexBounds.Count - count);
            private void InvalidateIndex(int slot)
            {
                if (_indexBounds == null) return;
                // Keep the list positions stable until the enclosing scope exits.
                for (var i = 0; i < _indexBounds.Count; i++)
                    if (_indexBounds[i].Index == slot) _indexBounds[i] = (-1, -1, 0);
            }

            private static int StatementIndex(BlockStatement block, Statement statement)
            {
                for (var i = 0; i < block.Statements.Count; i++)
                    if (ReferenceEquals(block.Statements[i], statement)) return i;
                return -1;
            }

            private bool TryGetIndexOffset(Expression expression, out int slot, out long offset)
            {
                expression = UnwrapGroups(expression);
                offset = 0;
                if (expression is BinaryExpression binary &&
                    (binary.Operator == Operator.Add || binary.Operator == Operator.Subtract) &&
                    TryEvaluateInt32Constant(binary.Right, out var delta))
                {
                    offset = binary.Operator == Operator.Add ? delta : -(long)delta;
                    expression = UnwrapGroups(binary.Left);
                }
                slot = -1;
                if (expression is not NameExpression name || !_names.TryGetValue(name, out var binding) ||
                    !binding.IsLocal || IsCaptured(binding.Local)) return false;
                slot = binding.Local.Value;
                return true;
            }

            private bool TryGetStableString(Expression expression, out int slot)
            {
                slot = -1;
                if (UnwrapGroups(expression) is not NameExpression name || !_names.TryGetValue(name, out var binding) ||
                    !binding.IsLocal || IsCaptured(binding.Local) || FunctionWritesLocal(binding.Local) ||
                    !_expressions.TryGetType(expression, out var type) || type != FlowValueType.String) return false;
                slot = binding.Local.Value;
                return true;
            }

            private void RefineIndexBound(BinaryExpression condition, bool truth)
            {
                if (condition.Operator != (truth ? Operator.LessThan : Operator.GreaterThanOrEqual) ||
                    !TryGetIndexOffset(condition.Left, out var index, out var offset)) return;
                var length = ResolveLengthBound(condition.Right);
                if (length is GetPropertyExpression property && IsStaticProperty(property.Property, "length") &&
                    (TryGetStableString(property.Object, out var receiver) ||
                     offset == 0 && condition.Left is NameExpression &&
                     GetExpressionType(condition.Left) == FlowValueType.Int32 &&
                     GetExpressionType(condition.Right) == FlowValueType.Int32 &&
                     TryGetArraySlot(property.Object, out receiver)))
                    (_indexBounds ??= new()).Add((index, receiver, offset));
            }

            private bool IsBoundedCharacterRead(FunctionCallExpression call, GetPropertyExpression target)
            {
                if (_indexBounds == null || call.Arguments.Count != 1 || !TryGetStableString(target.Object, out var receiver) ||
                    !TryGetIntegerRange(call.Arguments[0], out var min, out var max) || min < 0 || max > int.MaxValue ||
                    !TryGetIndexOffset(call.Arguments[0], out var index, out var offset)) return false;
                foreach (var bound in _indexBounds)
                    if (bound.Index == index &&
                        bound.Receiver == receiver && offset <= bound.Offset) return true;
                return false;
            }

            private bool TryGetCountedAccumulationRange(int slot, out long min, out long max)
            {
                min = max = 0;
                if (_function.LocalSlots[slot].Declaration is not VariableDeclaration declaration ||
                    declaration.Initializer == null || !_expressions.TryGetRange(declaration.Initializer, out var initial))
                    return false;
                ForStatement loop = null;
                foreach (var definition in _localDefinitions[slot])
                {
                    if (ReferenceEquals(definition.Value, declaration.Initializer)) continue;
                    AstNode parent = definition.Value;
                    while (parent != null && parent is not (ForStatement or WhileStatement or ForInStatement)) parent = parent.Parent;
                    if (parent is not ForStatement found || loop != null && !ReferenceEquals(loop, found)) return false;
                    loop = found;
                }
                if (loop == null || declaration.Parent is not BlockStatement block || !ReferenceEquals(loop.Parent, block) ||
                    StatementIndex(block, declaration) >= StatementIndex(block, loop) ||
                    loop.Condition is not BinaryExpression { Left: NameExpression counter } condition ||
                    condition.Operator != Operator.LessThan && condition.Operator != Operator.LessThanOrEqual ||
                    !_names.TryGetValue(counter, out var binding) || !binding.IsLocal || IsCaptured(binding.Local) ||
                    !_expressions.TryGetRange(condition.Right, out var end) ||
                    WritesLocal(loop.Initializer, new LocalSlotId(slot)) ||
                    WritesLocal(loop.Condition, new LocalSlotId(slot))) return false;
                var induction = binding.Local;
                Expression initializer;
                if (loop.Initializer is VariableDeclaration iterator &&
                    _declarations.TryGetValue(iterator, out var declared) && declared.Equals(induction) &&
                    _slotStates[induction.Value].IsBoundedCounter)
                    initializer = iterator.Initializer;
                else if (loop.Initializer is AssignmentExpression assignment && IsLocalName(assignment.Left, induction) &&
                    TryGetSafeInt32Induction(loop, induction, out _))
                    initializer = assignment.Right;
                else return false;
                // Require an unconditional positive step; body increments may
                // shorten the loop, but cannot increase this iteration bound.
                if (!_expressions.TryGetRange(initializer, out var start) || !FitsInt32(start.Min, start.Max) ||
                    !IsLocalName(WriteTargetOf(loop.Incrementor), induction) ||
                    !TryGetPositiveStep(loop.Incrementor, out var step)) return false;
                var writes = new Int32InductionWriteAnalyzer(this, new LocalSlotId(slot), allowSignedSteps: true);
                writes.Analyze(loop.Body, rejectNestedLoops: true);
                writes.Analyze(loop.Incrementor, rejectNestedLoops: true);
                if (!writes.IsValid) return false;
                var increase = writes.MaximumDelta;
                var decrease = -writes.MinimumDelta;
                var distance = Math.Max(0, end.Max - start.Min + (condition.Operator == Operator.LessThanOrEqual ? 1 : 0));
                var iterations = (distance + step - 1) / step;
                const long exactLimit = TypeCheckOps.MaxSafeInteger;
                if (initial.Min < -exactLimit || initial.Max > exactLimit ||
                    increase > 0 && iterations > (exactLimit - initial.Max) / increase ||
                    decrease > 0 && iterations > (exactLimit + initial.Min) / decrease) return false;
                min = initial.Min - iterations * decrease;
                max = initial.Max + iterations * increase;
                return true;
            }

            private bool TryGetResetCounterRange(int slot, out long min, out long max)
            {
                min = max = 0;
                int step = 0, limit = 0;
                // Every increment must be immediately followed by its reset.
                // Constant definitions must occupy the same residue class, so
                // equality with the limit cannot be skipped by an overshoot.
                foreach (var definition in _localDefinitions[slot])
                {
                    if (definition.Write is not (CompoundExpression or UnaryExpression)) continue;
                    if (!TryGetPositiveStep(definition.Write, out var delta) || step != 0 && step != delta ||
                        definition.Write.Parent is not ExpressionStatement statement || statement.Parent is not BlockStatement block)
                        return false;
                    var index = StatementIndex(block, statement);
                    if (index < 0 || index + 1 >= block.Statements.Count || block.Statements[index + 1] is not IfStatement conditional ||
                        conditional.Condition is not BinaryExpression condition || condition.Operator != Operator.Equal ||
                        !IsLocalName(condition.Left, new LocalSlotId(slot)) || !TryEvaluateInt32Constant(condition.Right, out var bound) ||
                        bound <= 0 || limit != 0 && limit != bound) return false;
                    var body = conditional.Body is BlockStatement resetBlock && resetBlock.Statements.Count != 0
                        ? resetBlock.Statements[0] : conditional.Body;
                    if (body is not ExpressionStatement { Expression: AssignmentExpression reset } ||
                        !IsLocalName(reset.Left, new LocalSlotId(slot))) return false;
                    step = delta;
                    limit = bound;
                }
                if (step == 0) return false;
                foreach (var definition in _localDefinitions[slot])
                    if (definition.Write is not (CompoundExpression or UnaryExpression) &&
                        (!TryEvaluateInt32Constant(definition.Value, out var value) || value < 0 || value >= limit || (limit - value) % step != 0))
                        return false;
                max = limit;
                return true;
            }

            private static bool TryEvaluateInt32Constant(Expression expression, out int value)
            {
                switch (expression)
                {
                    case LiteralExpression { Token: NumberToken number }
                        when number.Suffix != NumericLiteralSuffix.Number &&
                            number.Suffix != NumericLiteralSuffix.Int64 &&
                            number.Suffix != NumericLiteralSuffix.UInt64 &&
                            number.Suffix != NumericLiteralSuffix.UInt32 &&
                            TypeCheckOps.IsInt32(number.NumberValue):
                        value = (int)number.NumberValue;
                        return true;
                    case UnaryExpression unary:
                        if (!TryEvaluateInt32Constant(unary.Expression, out var operand)) break;
                        if (unary.Operator == Operator.Negate &&
                            operand != 0 && operand != int.MinValue)
                        {
                            value = -operand;
                            return true;
                        }
                        if (unary.Operator == Operator.BitwiseNot)
                        {
                            value = ~operand;
                            return true;
                        }
                        break;
                    case BinaryExpression binary
                        when TryEvaluateInt32Constant(binary.Left, out var left) &&
                            TryEvaluateInt32Constant(binary.Right, out var right):
                        return TryFoldInt32(binary.Operator, left, right, out value);
                }
                value = 0;
                return false;
            }

            private static bool TryFoldInt32(Operator op, int left, int right, out int value)
            {
                long result;
                if (op == Operator.Add) result = (long)left + right;
                else if (op == Operator.Subtract) result = (long)left - right;
                else if (op == Operator.Multiply &&
                    !(left == 0 && right < 0 || right == 0 && left < 0)) result = (long)left * right;
                else if (op == Operator.BitwiseAnd) result = left & right;
                else if (op == Operator.BitwiseOr) result = left | right;
                else if (op == Operator.BitwiseXor) result = left ^ right;
                else if (op == Operator.LeftShift) result = left << right;
                else if (op == Operator.SignedRightShift) result = left >> right;
                else
                {
                    value = 0;
                    return false;
                }
                value = unchecked((int)result);
                return result == value;
            }

            private bool TryGetBinaryIntegerRange(Operator op, Expression left, Expression right, out long min, out long max)
            {
                min = max = 0;
                if (!TryGetIntegerRange(left, out var a, out var b) || !TryGetIntegerRange(right, out var c, out var d)) return false;
                // Use Number arithmetic at the endpoints as well. Integral doubles
                // remain integral even when rounded beyond the exact integer range.
                double lower, upper;
                if (op == Operator.Add)
                {
                    lower = (double)a + c;
                    upper = (double)b + d;
                }
                else if (op == Operator.Subtract)
                {
                    lower = (double)a - d;
                    upper = (double)b - c;
                }
                else if (op == Operator.Multiply)
                {
                    // An integer representation must preserve the sign of zero.
                    if (a <= 0 && b >= 0 && c < 0 || c <= 0 && d >= 0 && a < 0) return false;
                    var ac = (double)a * c;
                    var ad = (double)a * d;
                    var bc = (double)b * c;
                    var bd = (double)b * d;
                    lower = Math.Min(Math.Min(ac, ad), Math.Min(bc, bd));
                    upper = Math.Max(Math.Max(ac, ad), Math.Max(bc, bd));
                }
                else if (op == Operator.Modulo)
                {
                    if (a < 0 || c <= 0 && d >= 0) return false;
                    lower = 0;
                    upper = Math.Min(b, Math.Max(Math.Abs(c), Math.Abs(d)) - 1);
                }
                else if (a == b && c == d && FitsInt32(a, b) && FitsInt32(c, d) &&
                    TryFoldInt32(op, (int)a, (int)c, out var constant))
                {
                    min = max = constant;
                    return true;
                }
                else return false;
                if (lower < -(1L << 62) || upper > (1L << 62)) return false;
                min = (long)lower;
                max = (long)upper;
                return true;
            }

            // Stores can round an integer, so neither its source range nor an
            // integer storage specialization is valid across a float32 boundary.
            private bool RoundsToSingle(int slot) => _function.LocalSlots[slot].Declaration is
                VariableDeclaration { DeclaredType.Name: "float32" } or ParameterDeclaration { DeclaredType.Name: "float32" };

            private void RecordIntegerRange(LocalSlotId slot, bool valid, long min, long max)
            {
                if (!IsCaptured(slot) && FlowValueTypeFacts.IsNumberCompatible(_locals[slot.Value]) &&
                    valid && !RoundsToSingle(slot.Value) && min <= max && min >= -(1L << 62) && max <= (1L << 62))
                    WritableRanges[slot.Value] = (min, max);
                else _guardedIntegerRanges?.Remove(slot.Value);
            }

            // Constant definitions closed under self-negation have a fixed
            // magnitude bound before the first flow pass. Exclude zero (negating
            // it produces -0) and MinValue (its opposite does not fit in Int32).
            private bool TryGetSignInvariant(int slot, out int magnitude)
            {
                magnitude = 0;
                var negated = false;
                foreach (var definition in _localDefinitions[slot])
                {
                    if (definition.Write is AssignmentExpression && definition.Value is UnaryExpression unary &&
                        unary.Operator == Operator.Negate && IsLocalName(unary.Expression, new LocalSlotId(slot)))
                    {
                        negated = true;
                        continue;
                    }
                    if (!TryEvaluateInt32Constant(definition.Value, out var value) || value is 0 or int.MinValue)
                        return false;
                    magnitude = Math.Max(magnitude, Math.Abs(value));
                }
                return negated && magnitude > 0;
            }

            private bool NeedsRange(int slot) =>
                _definitionCandidates[slot] && !_slotStates[slot].ExcludesZero &&
                FlowValueTypeFacts.IsNumberCompatible(_locals[slot]) && !RoundsToSingle(slot) &&
                (_slotStates[slot].Dependency == ReadDependency.Range || _locals[slot] == FlowValueType.Number);

            private bool ApplyProvenIntegerRanges()
            {
                var order = _binding.LocalDefinitions.CopyOrder;
                var changed = false;
                for (var i = 0; i < _locals.Length; i++)
                {
                    var slot = order?[i] ?? i;
                    if (NeedsRange(slot)) changed |= ApplyLocalRange(slot);
                }
                return changed;
            }

            private bool ApplyLocalRange(int slot)
            {
                if (!TryGetDefinitionRange(slot, out var min, out var max)) return false;
                ref var state = ref _slotStates[slot];
                var storage = _locals[slot];
                if (_invariantIntegerRanges?.TryGetValue(slot, out var previous) == true)
                {
                    if (previous == (min, max)) return false;
                }
                else if (storage == FlowValueType.Int32 && min == int.MinValue && max == int.MaxValue)
                    return false; // Unconstrained Int32 reads already have this range.
                (_invariantIntegerRanges ??= new())[slot] = (min, max);
                if (storage == FlowValueType.Number && FitsInt32(min, max))
                {
                    _locals[slot] = state.FixedStorage = FlowValueType.Int32;
                    return state.Dependency != ReadDependency.None;
                }
                return state.Dependency == ReadDependency.Range;
            }

            private bool TryGetDefinitionRange(int slot, out long min, out long max)
            {
                var definitions = _localDefinitions[slot];
                if (definitions.Count > 1 && (TryGetResetCounterRange(slot, out min, out max) ||
                    TryGetCountedAccumulationRange(slot, out min, out max))) return true;

                min = long.MaxValue;
                max = long.MinValue;
                var increments = false;
                var decrements = false;
                foreach (var definition in definitions)
                {
                    var value = definition.Value;
                    if (value == null && _unobservedInitialNulls?[slot] == true) continue;
                    if (definition.IsMutation && value is UnaryExpression mutation)
                    {
                        if (mutation.Operator == Operator.PreIncrement || mutation.Operator == Operator.PostIncrement)
                            increments = true;
                        else decrements = true;
                        continue;
                    }
                    if (value == null) return false;
                    var known = _expressions.TryGetRange(value, out var range);
                    // Only a whole-slot invariant can refine an earlier read.
                    // The current path may describe a different iteration.
                    var source = _binding.LocalDefinitions.CopySource(value);
                    if (source >= 0 && _invariantIntegerRanges?.TryGetValue(source, out var invariant) == true)
                    {
                        range = known ? (Math.Max(range.Min, invariant.Min), Math.Min(range.Max, invariant.Max)) : invariant;
                        known = true;
                    }
                    if (!known || range.Min > range.Max) return false;
                    min = Math.Min(min, range.Min);
                    max = Math.Max(max, range.Max);
                }
                if (min > max) return false;
                if (increments || decrements)
                {
                    // Unit steps stay integral and stop at +/-2^53 under Number
                    // semantics. Start with every nonmutation definition; then
                    // intersect this induction fact with each evaluated operand.
                    const long limit = TypeCheckOps.UnitStepLimit;
                    if (min < -limit || max > limit) return false;
                    var initialMin = min;
                    var initialMax = max;
                    foreach (var definition in definitions)
                    {
                        if (!definition.IsMutation || definition.Value is not UnaryExpression mutation) continue;
                        var delta = mutation.Operator == Operator.PreIncrement || mutation.Operator == Operator.PostIncrement ? 1 : -1;
                        var range = _expressions.TryGetRange(mutation.Expression, out var evaluated)
                            ? evaluated : (-limit, limit);
                        var nextMin = Math.Max(-limit, range.Item1 + delta);
                        var nextMax = Math.Min(limit, range.Item2 + delta);
                        min = Math.Min(min, decrements ? nextMin : Math.Max(initialMin, nextMin));
                        max = Math.Max(max, increments ? nextMax : Math.Min(initialMax, nextMax));
                    }
                }
                return true;
            }

            // These facts describe the current path, not all writes in a function.
            // A branch join widens them; loop back edges retain only invariants.
            // An empty predecessor needs no storage, but still kills all ranges at a join.
            // Nonempty snapshots are private to this analyzer and reused across passes.
            private IntegerRanges WritableRanges => _guardedIntegerRanges ??= RentRanges();

            private IntegerRanges RentRanges() =>
                _freeRanges != null && _freeRanges.TryPop(out var ranges) ? ranges : new();

            private IntegerRanges StartAlternatePath(IntegerRanges entry)
            {
                var completed = _guardedIntegerRanges;
                _guardedIntegerRanges = entry;
                return completed;
            }

            private IntegerRanges SnapshotIntegerRanges()
            {
                if (_guardedIntegerRanges is not { Count: > 0 }) return null;
                var snapshot = RentRanges();
                snapshot.EnsureCapacity(_guardedIntegerRanges.Count);
                foreach (var pair in _guardedIntegerRanges) snapshot.Add(pair.Key, pair.Value);
                return snapshot;
            }

            private void ReleaseIntegerRanges(IntegerRanges snapshot)
            {
                if (snapshot == null) return;
                snapshot.Clear();
                (_freeRanges ??= new()).Push(snapshot);
            }

            private void RestoreIntegerRanges(IntegerRanges ranges)
            {
                if (ranges == null)
                {
                    _guardedIntegerRanges?.Clear();
                    return;
                }
                // Restore consumes the snapshot. Reuse the discarded path as scratch.
                ReleaseIntegerRanges(_guardedIntegerRanges);
                _guardedIntegerRanges = ranges;
            }

            private void MergeIntegerRanges(IntegerRanges other)
            {
                if (other == null)
                {
                    _guardedIntegerRanges?.Clear();
                    return;
                }
                if (_guardedIntegerRanges == null)
                {
                    ReleaseIntegerRanges(other);
                    return;
                }
                foreach (var (slot, current) in _guardedIntegerRanges)
                {
                    if (other.TryGetValue(slot, out var range))
                        _guardedIntegerRanges[slot] = (Math.Min(current.Min, range.Min), Math.Max(current.Max, range.Max));
                    else _guardedIntegerRanges.Remove(slot);
                }
                ReleaseIntegerRanges(other);
            }

            private void RefineCondition(Expression condition, bool truth = true, bool pure = false)
            {
                condition = UnwrapGroups(condition);
                if (condition is UnaryExpression unary && unary.Operator == Operator.LogicalNot)
                {
                    RefineCondition(unary.Expression, !truth, pure);
                    return;
                }
                if (condition is GetElementExpression element && IsRangeCondition(element) &&
                    TryGetIntegerRange(element.Index, out _, out _))
                {
                    RefineIntegerRange(element.Index, 0, MaxNativeLength - 1);
                    return;
                }
                if (condition is not BinaryExpression binary) return;
                if (binary.Operator == (truth ? Operator.LogicalAnd : Operator.LogicalOr))
                {
                    if (!pure && !IsRangeCondition(binary)) return;
                    RefineCondition(binary.Left, truth, pure: true);
                    RefineCondition(binary.Right, truth, pure: true);
                    return;
                }
                if (!FlowValueTypeFacts.IsComparison(binary.Operator)) return;
                if (binary.Operator == (truth ? Operator.NotEqual : Operator.Equal))
                {
                    if (UnwrapGroups(binary.Right) is LiteralExpression { Token: NullToken }) MarkNonNull(binary.Left);
                    if (UnwrapGroups(binary.Left) is LiteralExpression { Token: NullToken }) MarkNonNull(binary.Right);
                }
                if (binary.Operator == Operator.Equal || binary.Operator == Operator.NotEqual)
                {
                    var equals = binary.Operator == (truth ? Operator.Equal : Operator.NotEqual);
                    RefineTypeTest(binary.Left, binary.Right, equals);
                    RefineTypeTest(binary.Right, binary.Left, equals);
                }
                RefineIndexBound(binary, truth);
                // Only numeric operands have recorded ranges. Both must still
                // describe the same values at the branch.
                if (!TryGetIntegerRange(binary.Left, out var leftMin, out var leftMax) ||
                    !TryGetIntegerRange(binary.Right, out var rightMin, out var rightMax) ||
                    !IsRangeOperand(binary.Left) || !IsRangeOperand(binary.Right)) return;
                var op = binary.Operator;
                if (!truth)
                    op = op == Operator.LessThan ? Operator.GreaterThanOrEqual :
                        op == Operator.LessThanOrEqual ? Operator.GreaterThan :
                        op == Operator.GreaterThan ? Operator.LessThanOrEqual :
                        op == Operator.GreaterThanOrEqual ? Operator.LessThan :
                        op == Operator.NotEqual ? Operator.Equal : op == Operator.Equal ? Operator.NotEqual : null;
                if (op == Operator.LessThan || op == Operator.LessThanOrEqual)
                {
                    var delta = op == Operator.LessThan ? 1 : 0;
                    RefineIntegerRange(binary.Left, leftMin, Math.Min(leftMax, rightMax - delta));
                    RefineIntegerRange(binary.Right, Math.Max(rightMin, leftMin + delta), rightMax);
                }
                else if (op == Operator.GreaterThan || op == Operator.GreaterThanOrEqual)
                {
                    var delta = op == Operator.GreaterThan ? 1 : 0;
                    RefineIntegerRange(binary.Left, Math.Max(leftMin, rightMin + delta), leftMax);
                    RefineIntegerRange(binary.Right, rightMin, Math.Min(rightMax, leftMax - delta));
                }
                else if (op == Operator.Equal)
                {
                    RefineIntegerRange(binary.Left, Math.Max(leftMin, rightMin), Math.Min(leftMax, rightMax));
                    RefineIntegerRange(binary.Right, Math.Max(leftMin, rightMin), Math.Min(leftMax, rightMax));
                }
                else if (op == Operator.NotEqual)
                {
                    if (rightMin == rightMax)
                        RefineIntegerRange(binary.Left, leftMin == rightMin ? leftMin + 1 : leftMin,
                            leftMax == rightMax ? leftMax - 1 : leftMax);
                    if (leftMin == leftMax)
                        RefineIntegerRange(binary.Right, rightMin == leftMin ? rightMin + 1 : rightMin,
                            rightMax == leftMax ? rightMax - 1 : rightMax);
                }
            }

            private bool IsRangeOperand(Expression expression)
            {
                expression = UnwrapGroups(expression);
                return expression is NameExpression || TryEvaluateInt32Constant(expression, out _) ||
                    expression is GetPropertyExpression property && IsStaticProperty(property.Property, "length") &&
                    IsRangeCondition(property.Object) && _expressions.TryGetType(property.Object, out var receiver) &&
                    (receiver == FlowValueType.String || FlowValueTypeFacts.IsPackedArray(receiver));
            }

            private bool IsRangeCondition(Expression expression) => UnwrapGroups(expression) switch
            {
                NameExpression or LiteralExpression => true,
                BinaryExpression binary => IsRangeCondition(binary.Left) && IsRangeCondition(binary.Right),
                UnaryExpression unary when !IsMutation(unary.Operator) => IsRangeCondition(unary.Expression),
                GetElementExpression element => _expressions.TryGetType(element.Object, out var receiver) &&
                    FlowValueTypeFacts.IsPackedArray(receiver) && IsRangeCondition(element.Object) && IsRangeCondition(element.Index),
                GetPropertyExpression property => IsRangeOperand(property),
                _ => false
            };

            private void RefineIntegerRange(Expression expression, long min, long max)
            {
                if (UnwrapGroups(expression) is NameExpression name && _names.TryGetValue(name, out var binding) &&
                    binding.IsLocal && !IsCaptured(binding.Local) && min <= max)
                {
                    if (_guardedIntegerRanges?.TryGetValue(binding.Local.Value, out var previous) == true)
                    {
                        min = Math.Max(min, previous.Min);
                        max = Math.Min(max, previous.Max);
                    }
                    if (min <= max) WritableRanges[binding.Local.Value] = (min, max);
                }
            }

            // Only read facts captured when this operand was evaluated. Absence is
            // meaningful: a later write must not retroactively narrow an earlier read.
            private bool TryGetIntegerRange(Expression expression, out long min, out long max)
            {
                if (expression != null && _expressions.TryGetRange(expression, out var evaluated))
                {
                    min = evaluated.Min;
                    max = evaluated.Max;
                    return true;
                }
                min = max = 0;
                return false;
            }

            // A division may have a fractional result even if both operands
            // have singleton integer ranges. Keep it in Number until the cast.
            private bool TryGetKnownNumber(Expression expression, out double value)
            {
                expression = UnwrapGroups(expression);
                if (TryGetIntegerRange(expression, out var low, out var high) && low == high)
                {
                    value = low;
                    return true;
                }
                if (expression is LiteralExpression { Token: NumberToken literal } &&
                    _expressions.TryGetType(expression, out var type) && FlowValueTypeFacts.IsNumberCompatible(type))
                {
                    value = literal.NumberValue;
                    return true;
                }
                if (expression is BinaryExpression binary && binary.Operator == Operator.Divide &&
                    TryGetIntegerRange(binary.Left, out var a, out var b) && a == b &&
                    TryGetIntegerRange(binary.Right, out var c, out var d) && c == d && c != 0)
                {
                    value = (double)a / c;
                    return true;
                }
                value = default;
                return false;
            }

            private bool ComputeIntegerRange(Expression expression, FlowValueType type, out long min, out long max)
            {
                if (expression is NumericCastExpression cast && type == FlowValueType.Int32 &&
                    TryGetKnownNumber(cast.Value, out var input) && Math.Truncate(input) is >= int.MinValue and <= int.MaxValue)
                {
                    min = max = (int)input;
                    return true;
                }
                if (expression is FunctionCallExpression { Arguments.Count: 1 } invocation &&
                    _hostCalls?.GetValueOrDefault(invocation) is { } export &&
                    TryGetKnownNumber(invocation.Arguments[0], out var argument) &&
                    BuiltinBindings.TryEvaluate(export.Method, argument, out var result) &&
                    TypeCheckOps.IsSafeInteger(result) && BitConverter.DoubleToInt64Bits(result) != long.MinValue)
                {
                    min = max = (long)result;
                    return true;
                }
                if (expression is GroupExpression { Expressions.Count: 1 } group &&
                    TryGetIntegerRange(group.Expression, out min, out max)) return true;
                if (expression is GetPropertyExpression length && IsStaticProperty(length.Property, "length") &&
                    _expressions.TryGetType(length.Object, out var receiverType) &&
                    (receiverType == FlowValueType.String || FlowValueTypeFacts.IsPackedArray(receiverType) ||
                        _nativeObjectTypes?.TryGetValue(length.Object, out var lengthOwner) == true && lengthOwner.ClrType == typeof(ScriptArray)))
                {
                    min = 0;
                    max = receiverType == FlowValueType.String || FlowValueTypeFacts.IsPackedArray(receiverType)
                        ? MaxNativeLength : int.MaxValue;
                    return true;
                }
                if (expression is GetPropertyExpression property &&
                    _function.TryGetConstantProperty(property, out var constant) &&
                    constant.Value.IsNumberStorage &&
                    TypeCheckOps.IsSafeInteger(constant.Value.Number))
                {
                    min = max = (long)constant.Value.Number;
                    return true;
                }
                if (expression is LiteralExpression { Token: NumberToken literal } &&
                    literal.Suffix is not (NumericLiteralSuffix.Number or NumericLiteralSuffix.Int64 or NumericLiteralSuffix.UInt64) &&
                    literal.NumberValue >= -(1L << 62) && literal.NumberValue <= (1L << 62) &&
                    Math.Truncate(literal.NumberValue) == literal.NumberValue &&
                    BitConverter.DoubleToInt64Bits(literal.NumberValue) != long.MinValue)
                {
                    min = max = (long)literal.NumberValue;
                    return true;
                }
                if (expression is GetElementExpression packed && _expressions.TryGetType(packed.Object, out var packedType))
                {
                    (min, max) = packedType switch
                    {
                        FlowValueType.Int8Array => (sbyte.MinValue, sbyte.MaxValue),
                        FlowValueType.UInt8Array => (byte.MinValue, byte.MaxValue),
                        FlowValueType.Int16Array => (short.MinValue, short.MaxValue),
                        FlowValueType.UInt16Array => (ushort.MinValue, ushort.MaxValue),
                        _ => (0L, -1L)
                    };
                    if (min <= max) return true;
                }
                if (expression is FunctionCallExpression call && type == FlowValueType.Int32 &&
                    _nativeCalls != null && _nativeCalls.TryGetValue(call, out var nativeCall) &&
                    nativeCall?.Method.DeclaringType == typeof(StringValue) && nativeCall.Method.Name == nameof(StringValue.CharCodeAtCore))
                {
                    min = 0; max = char.MaxValue;
                    return true;
                }
                if (expression is BinaryExpression binary)
                {
                    if (binary.Operator == Operator.Divide) return TryGetDivisionRange(binary, out min, out max);
                    if (TryGetBinaryIntegerRange(binary.Operator, binary.Left, binary.Right, out min, out max)) return true;
                }
                if (expression is UnaryExpression unary &&
                    TryGetIntegerRange(unary.Expression, out var operandMin, out var operandMax))
                {
                    if (unary.Operator == Operator.BitwiseNot && operandMin == operandMax && FitsInt32(operandMin, operandMax))
                    {
                        min = max = ~(int)operandMin;
                        return true;
                    }
                    if (unary.Operator == Operator.Negate && (operandMin > 0 || operandMax < 0))
                    {
                        min = -operandMax;
                        max = -operandMin;
                        return true;
                    }
                }
                min = 0;
                max = 0;
                return false;
            }

            private static bool FitsInt32(long min, long max)
            {
                return min >= int.MinValue && max <= int.MaxValue;
            }

            private static bool FitsUInt32(long min, long max)
            {
                return min >= uint.MinValue && max <= uint.MaxValue;
            }
        }
    }
}
