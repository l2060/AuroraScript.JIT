using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AuroraScript.Compiler.Backend.Code
{
    internal static partial class TypedFunctionBuilder
    {
        private static Expression WriteTargetOf(AstNode node) => node switch
        {
            AssignmentExpression assignment => assignment.Left,
            CompoundExpression compound => compound.Left,
            UnaryExpression unary when IsMutation(unary.Operator) => unary.Expression,
            ForInStatement forIn => forIn.Iterator?.Left,
            _ => null
        };

        internal sealed class FunctionLocalDefinitions
        {
            private readonly FunctionBinding _binding;
            private enum Capture : byte { None, Pending, Initialized, Unstable }
            private readonly Capture[] _captured;
            private bool[] _writtenUpvalues;
            private List<int> _writes;
            private bool[] _assigned;
            private bool[] _spare;
            private Dictionary<AstNode, (int Start, int End)> _subtreeWrites;
            private readonly Dictionary<int, Dictionary<string, Expression>> _fields;

            public bool IsCaptured(LocalSlotId slot) => _captured != null && _captured[slot.Value] != Capture.None;
            public bool IsStableCapture(LocalSlotId slot) =>
                _captured?[slot.Value] == Capture.Initialized && WrittenLocals[slot.Value] == LocalWriteKind.None;
            public bool WritesUpvalue(int slot) => _writtenUpvalues?[slot] == true;
            public bool HasWrites(AstNode node) => node != null && _subtreeWrites?.ContainsKey(node) == true;
            public bool HasCopies { get; private set; }
            private bool _hasBackwardCopy;
            private int[] _copyOrder;
            public LocalWriteKind[] WrittenLocals { get; }
            public bool[] UnobservedInitialNulls { get; }
            public List<LocalDefinition>[] Definitions { get; }
            public bool[] Candidates { get; }

            public FunctionLocalDefinitions(FunctionBinding binding)
            {
                _binding = binding;
                var slots = binding.Function.LocalSlots;
                Definitions = new List<LocalDefinition>[slots.Length];
                Candidates = new bool[slots.Length];
                WrittenLocals = new LocalWriteKind[slots.Length];
                if (slots.Length == 0 && binding.Function.UpvalueSlots.Length == 0) return;
                if (binding.Function.CapturedLocalSlots.Length != 0)
                {
                    _captured = new Capture[slots.Length];
                    foreach (var capture in binding.Function.CapturedLocalSlots)
                        _captured[capture.SourceLocal.Value] = Capture.Pending;
                }
                for (var i = 0; i < slots.Length; i++)
                {
                    var slot = slots[i];
                    // Only simple locals have all their inputs in Definitions.
                    // Catch, function and destructuring bindings start with a ScriptDatum.
                    Candidates[i] = slot.Declaration is VariableDeclaration { Pattern: null } &&
                        !slot.IsParameter && !IsCaptured(slot.Id);
                    if (!Candidates[i]) continue;
                    Definitions[i] = new(1);
                    if (slot.Declaration is VariableDeclaration { Initializer: null })
                        (UnobservedInitialNulls ??= new bool[slots.Length])[i] = true;
                    if (slot.Declaration is VariableDeclaration { Initializer: MapExpression map } &&
                        IndexFields(map) is { } fields)
                        (_fields ??= new())[i] = fields;
                }
                if (UnobservedInitialNulls != null) _assigned = new bool[slots.Length];
                if (binding.Function.HasDefaultParameters)
                    foreach (var parameter in binding.Function.Declaration.Parameters)
                        VisitOptional(parameter.Initializer);
                Visit(binding.Function.Declaration?.Body);
                _assigned = _spare = null;
            }

            private static Dictionary<string, Expression> IndexFields(MapExpression map)
            {
                var result = new Dictionary<string, Expression>(StringComparer.Ordinal);
                foreach (var item in map.Entries)
                {
                    if (item is not MapKeyValueExpression entry || string.IsNullOrEmpty(entry.Key?.Value)) return null;
                    result[entry.Key.Value] = entry.Value;
                }
                return result;
            }

            private static bool IsFieldRead(NameExpression name)
            {
                if (name.Parent is not GetPropertyExpression { Property: NameExpression } property ||
                    !ReferenceEquals(property.Object, name)) return false;
                AstNode access = property;
                while (access.Parent is GroupExpression group) access = group;
                return access.Parent switch
                {
                    DeleteStatement => false,
                    UnaryExpression unary when IsMutation(unary.Operator) => false,
                    CompoundExpression compound when ReferenceEquals(compound.Left, access) => false,
                    FunctionCallExpression call when ReferenceEquals(call.Target, access) => false,
                    _ => true
                };
            }

            public bool TryGetFieldInitializer(LocalSlotId slot, string name, out Expression value)
            {
                value = null;
                return _fields != null && _fields.TryGetValue(slot.Value, out var fields) &&
                    fields.TryGetValue(name, out value);
            }

            // Writes in a subtree occupy a contiguous slice of the binding walk.
            // Consumers can invalidate just these slots without scanning every local.
            public ReadOnlySpan<int> Writes(AstNode node)
            {
                if (node == null || _subtreeWrites == null || !_subtreeWrites.TryGetValue(node, out var range))
                    return default;
                return CollectionsMarshal.AsSpan(_writes)[range.Start..range.End];
            }

            private void RecordCapture(FunctionDeclaration declaration)
            {
                if (_captured == null || !_binding.Module.TryGetFunction(declaration, out var nested)) return;
                foreach (var cell in nested.UpvalueSlots)
                {
                    if (cell.IsInherited || !cell.SourceFunction.Equals(_binding.Function.Id)) continue;
                    if (_captured[cell.SourceLocal.Value] == Capture.Pending)
                        _captured[cell.SourceLocal.Value] = Capture.Unstable;
                }
            }

            private void Visit(AstNode node)
            {
                if (node == null) return;
                if (node is LambdaExpression lambda) { RecordCapture(lambda.Function); return; }
                if (node is FunctionDeclaration nested) { RecordCapture(nested); return; }
                if (node is NameExpression use)
                {
                    if (_binding.Names.TryGetValue(use, out var read) && read.IsLocal)
                    {
                        var local = read.Local.Value;
                        // The declaration becomes a definition only after its initializer.
                        if (Candidates[local] && Definitions[local].Count == 0) Candidates[local] = false;
                        if (_assigned != null && !_assigned[local]) UnobservedInitialNulls[local] = false;
                        if (_fields != null && _fields.ContainsKey(local) && !IsFieldRead(use))
                            _fields.Remove(local);
                    }
                    return;
                }
                var start = _writes?.Count ?? 0;
                var target = WriteTargetOf(node);
                var localWrite = -1;
                if (target is NameExpression name && _binding.Names.TryGetValue(name, out var binding))
                {
                    if (binding.Upvalue.IsValid)
                        (_writtenUpvalues ??= new bool[_binding.Function.UpvalueSlots.Length])[binding.Upvalue.Value] = true;
                    else if (binding.Local.IsValid)
                    {
                        localWrite = binding.Local.Value;
                        RecordWrite(node, localWrite);
                    }
                }

                if (node is AssignmentExpression store && target is NameExpression)
                {
                    // A simple assignment reads only its RHS. Commit the write afterwards.
                    Visit(store.Right);
                    if (localWrite >= 0)
                    {
                        _fields?.Remove(localWrite);
                        if (_assigned != null) _assigned[localWrite] = true;
                    }
                }
                else if (node is BlockStatement block)
                {
                    // Hoisted functions can observe the cell before any statement in this block.
                    for (var i = 0; i < block.Functions.Count; i++) RecordCapture(block.Functions[i]);
                    for (var i = 0; i < block.Statements.Count; i++) Visit(block.Statements[i]);
                }
                else if (_assigned == null || !VisitConditional(node))
                {
                    var visitor = new ChildVisitor(this);
                    AstTraversal.VisitChildren(node, ref visitor);
                }
                if (node is VariableDeclaration { Pattern: null } declaration &&
                    _binding.Declarations.TryGetValue(declaration, out var slot))
                {
                    AddDefinition(slot.Value, declaration);
                    if (_assigned != null) _assigned[slot.Value] = declaration.Initializer != null;
                    // An unbraced declaration can be skipped while its local is
                    // still in scope afterwards. Its initial null remains observable.
                    AstNode owner = declaration;
                    if (owner.Parent is ForStatement loop && ReferenceEquals(loop.Initializer, owner)) owner = loop;
                    if (owner.Parent is IfStatement or WhileStatement or ForStatement or ForInStatement)
                    {
                        Candidates[slot.Value] = false;
                        _fields?.Remove(slot.Value);
                        RecordWriteSlot(slot.Value);
                    }
                    if (_captured?[slot.Value] == Capture.Pending)
                        _captured[slot.Value] = Capture.Initialized;
                }
                if (_writes != null && start != _writes.Count)
                    (_subtreeWrites ??= new(ReferenceEqualityComparer.Instance))[node] = (start, _writes.Count);
            }

            private void AddDefinition(int slot, AstNode node)
            {
                if (!Candidates[slot]) return;
                var definition = new LocalDefinition(node);
                Definitions[slot].Add(definition);
                if (_hasBackwardCopy) return;
                var source = CopySource(definition.Value);
                if (source < 0 || source == slot) return;
                HasCopies = true;
                _hasBackwardCopy = source > slot;
            }

            public int CopySource(Expression value) =>
                UnwrapGroups(value) is NameExpression name && _binding.Names.TryGetValue(name, out var source) && source.IsLocal
                    ? source.Local.Value : -1;

            // Most functions already declare copy sources before their consumers.
            // Compute a shared postorder only for backward edges. A back edge to a
            // pending slot is left to the normal fixed point.
            public int[] CopyOrder => _hasBackwardCopy ? _copyOrder ??= BuildCopyOrder() : null;

            private int[] BuildCopyOrder()
            {
                var order = new int[Definitions.Length];
                var count = 0;
                Span<(int Parent, int Next)> walk = order.Length <= 256
                    ? stackalloc (int, int)[order.Length]
                    : new (int, int)[order.Length];
                walk.Clear();
                for (var root = 0; root < order.Length; root++)
                {
                    if (walk[root].Parent != 0) continue;
                    // Zero is unvisited. Positive links encode the parent slot plus one.
                    walk[root].Parent = -1;
                    var slot = root;
                    while (slot >= 0)
                    {
                        ref var cursor = ref walk[slot];
                        if (Candidates[slot] && cursor.Next < Definitions[slot].Count)
                        {
                            var source = CopySource(Definitions[slot][cursor.Next++].Value);
                            if (source >= 0 && walk[source].Parent == 0)
                            {
                                walk[source].Parent = slot + 1;
                                slot = source;
                            }
                            continue;
                        }
                        order[count++] = slot;
                        slot = cursor.Parent - 1;
                    }
                }
                return order;
            }

            private void RecordWrite(AstNode node, int local)
            {
                if (Candidates[local] && Definitions[local].Count == 0) Candidates[local] = false;
                if (node is ForInStatement) Candidates[local] = false;
                else AddDefinition(local, node);
                RecordWriteSlot(local, node is AssignmentExpression { Parent: ExpressionStatement }
                    ? LocalWriteKind.Assignment : LocalWriteKind.Other);
            }

            private void RecordWriteSlot(int local, LocalWriteKind kind = LocalWriteKind.Other)
            {
                if (WrittenLocals[local] != LocalWriteKind.Other) WrittenLocals[local] = kind;
                (_writes ??= new()).Add(local);
            }

            // Only functions with an implicit null need definite-write state.
            // Reuse a finished branch's buffer at the next split.
            private bool[] SaveAssignments()
            {
                var copy = _spare ?? new bool[_assigned.Length];
                _spare = null;
                _assigned.CopyTo(copy, 0);
                return copy;
            }

            private void VisitOptional(AstNode node)
            {
                if (node == null) return;
                if (_assigned == null) { Visit(node); return; }
                var entry = SaveAssignments();
                Visit(node);
                _spare = _assigned;
                _assigned = entry;
            }

            private bool VisitConditional(AstNode node)
            {
                switch (node)
                {
                    case IfStatement branch:
                        Visit(branch.Condition);
                        var before = SaveAssignments();
                        Visit(branch.Body);
                        var thenState = _assigned;
                        _assigned = before;
                        Visit(branch.Else);
                        for (var i = 0; i < _assigned.Length; i++) _assigned[i] &= thenState[i];
                        _spare = thenState;
                        return true;
                    case BinaryExpression binary when
                        binary.Operator == Operator.LogicalAnd || binary.Operator == Operator.LogicalOr:
                        Visit(binary.Left);
                        VisitOptional(binary.Right);
                        return true;
                    case ForStatement loop:
                        Visit(loop.Initializer);
                        Visit(loop.Condition);
                        // Continue can bypass a write in the body.
                        VisitOptional(loop.Incrementor);
                        VisitOptional(loop.Body);
                        return true;
                    case ForInStatement loop:
                        Visit(loop.Initializer);
                        Visit(loop.Iterator);
                        VisitOptional(loop.Body);
                        return true;
                    case WhileStatement loop:
                        Visit(loop.Condition);
                        VisitOptional(loop.Body);
                        return true;
                    case TryStatement guarded:
                        // An exception can leave the body before any of its writes.
                        VisitOptional(guarded.Body);
                        VisitOptional(guarded.CatchBody);
                        Visit(guarded.FinallyBody);
                        return true;
                    default:
                        return false;
                }
            }

            private readonly struct ChildVisitor(FunctionLocalDefinitions owner) : IAstChildVisitor
            {
                public void Visit(AstNode node) => owner.Visit(node);
            }
        }
    }
}
