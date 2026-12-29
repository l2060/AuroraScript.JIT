using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Tokens;
using AuroraScript.Runtime;
using AuroraScript.Compiler.Backend.Analysis;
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
            private bool[] _read;
            private int _foldedCharacters;
            internal Dictionary<Expression, ScriptDatum> Constants { get; private set; }
            internal HashSet<AstNode> UnusedStores { get; private set; }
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
            public bool HasWrites(Expression expression) => expression != null && _subtreeWrites?.ContainsKey(expression) == true;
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
                    Candidates[i] = slot.Declaration is VariableDeclaration { Pattern: null, Parent: not IsExpression } &&
                        !slot.IsParameter && !IsCaptured(slot.Id);
                    if (!Candidates[i]) continue;
                    Definitions[i] = new(1);
                    if (slot.Declaration is VariableDeclaration { Initializer: null })
                        (UnobservedInitialNulls ??= new bool[slots.Length])[i] = true;
                    if (!binding.Function.IsModuleInitializer && slot.Declaration is VariableDeclaration { DeclaredType: null } local)
                    {
                        var map = local.Initializer switch
                        {
                            MapExpression { ConstructedType: null } plain => plain,
                            TypedDocumentExpression { TypeName: null or "Object", Value: MapExpression document } => document,
                            _ => null
                        };
                        if (map != null && IndexFields(map) is { } fields)
                            (_fields ??= new())[i] = fields;
                    }
                }
                if (UnobservedInitialNulls != null) _assigned = new bool[slots.Length];
                if (binding.Function.HasDefaultParameters)
                    foreach (var parameter in binding.Function.Declaration.Parameters)
                        VisitOptional(parameter.Initializer);
                Visit(binding.Function.Declaration?.Body);
                _assigned = _spare = null;
                if (binding.Function.IsModuleInitializer) return;
                for (int i = 0; i < slots.Length; i++)
                {
                    if (slots[i].Declaration is VariableDeclaration { Pattern: ArrayDestructuringPattern pattern })
                    {
                        // The binder declares a pattern's slots consecutively.
                        if (i == 0 || slots[i - 1].Declaration != slots[i].Declaration)
                            CheckUnusedRest(pattern, slots[i].ScopeId);
                        continue;
                    }
                    if (!Candidates[i] || _read?[i] == true || WrittenLocals[i] == LocalWriteKind.Other ||
                        slots[i].Declaration is not VariableDeclaration { DeclaredType: null, Parent: BlockStatement }) continue;
                    foreach (var definition in Definitions[i])
                    {
                        if (definition.Write is not (VariableDeclaration or AssignmentExpression { Parent: ExpressionStatement })) continue;
                        if (definition.Value == null || TryPrimitive(definition.Value, out _))
                            (UnusedStores ??= new()).Add(definition.Write);
                    }
                }
                _read = null;
            }

            private void CheckUnusedRest(ArrayDestructuringPattern pattern, int scope)
            {
                // Another direct binding must still perform the dynamic array check.
                SpreadExpression rest = null;
                bool hasBinding = false;
                for (int i = 0; i < pattern.Elements.Count; i++)
                {
                    if (pattern.Elements[i] is NameExpression) hasBinding = true;
                    else if (pattern.Elements[i] is SpreadExpression spread) rest = spread;
                }
                if (!hasBinding || rest?.Expression is not NameExpression name) return;
                var slot = _binding.Function.ResolveLocal(name.Identifier.Value, scope, name);
                if (slot.IsValid && !IsCaptured(slot) && _read?[slot.Value] != true &&
                    WrittenLocals[slot.Value] == LocalWriteKind.None)
                    (UnusedStores ??= new()).Add(rest);
            }

            private bool TryPrimitive(Expression expression, out ScriptDatum value)
            {
                value = default;
                expression = UnwrapGroups(expression);
                return expression is LiteralExpression literal
                    ? literal.TryGetConstant(ref value)
                    : Constants != null && Constants.TryGetValue(expression, out value);
            }

            // Run in the existing postorder walk. Bound total folded text per
            // function so long left-associated chains cannot grow quadratically.
            private void Fold(BinaryExpression binary)
            {
                if (!TryPrimitive(binary.Left, out var left) || !TryPrimitive(binary.Right, out var right) ||
                    left.Kind != right.Kind) return;
                ScriptDatum result = default;
                var op = binary.Operator;
                if (left.Kind == ValueKind.Boolean && (op == Operator.LogicalAnd || op == Operator.LogicalOr))
                    result = op == Operator.LogicalAnd ? (left.Boolean ? right : left) : (left.Boolean ? left : right);
                else
                {
                    if (left.Kind == ValueKind.String && op == Operator.Add)
                    {
                        var size = (long)left.StringText.Length + right.StringText.Length;
                        if (size > 65536 - _foldedCharacters) return;
                        _foldedCharacters += (int)size;
                    }
                    else if (!left.IsNumberStorage || op == Operator.Modulo && right.Number == 0) return;
                    if (!ModuleConstInliningAnalyzer.TryFoldArithmetic(op, left, right, ref result)) return;
                }
                (Constants ??= new())[binary] = result;
            }

            private void Fold(TemplateStringExpression template)
            {
                // Do not bake the compiler's current culture into a persisted module.
                // Only unsigned, integral doubles in this range have fixed decimal text.
                Span<char> buffer = stackalloc char[Math.Min(512, 65536 - _foldedCharacters)];
                int length = 0;
                for (int i = 0; i < template.PartCount; i++)
                {
                    var part = template.Parts[i];
                    var text = part.Literal;
                    if (!part.IsLiteral)
                    {
                        if (!TryPrimitive(part.Expression, out var value)) return;
                        if (value.IsNumberStorage)
                        {
                            double number = value.Number;
                            if (BitConverter.DoubleToInt64Bits(number) < 0 || number > uint.MaxValue || number != Math.Truncate(number) ||
                                !((uint)number).TryFormat(buffer[length..], out var count)) return;
                            length += count;
                            continue;
                        }
                        if (value.Kind is not (ValueKind.String or ValueKind.Null or ValueKind.Boolean)) return;
                        text = value.ToString();
                    }
                    if (!text.AsSpan().TryCopyTo(buffer[length..])) return;
                    length += text.Length;
                }
                _foldedCharacters += length;
                (Constants ??= new())[template] = ScriptDatum.FromString(new string(buffer[..length]));
            }

            private static Dictionary<string, Expression> IndexFields(MapExpression map)
            {
                var result = new Dictionary<string, Expression>(StringComparer.Ordinal);
                foreach (var item in map.Entries)
                {
                    if (item is not MapKeyValueExpression entry ||
                        string.IsNullOrEmpty(entry.Key?.Value) || !result.TryAdd(entry.Key.Value, entry.Value)) return null;
                }
                return result;
            }

            private static bool IsFieldRead(NameExpression name, out string field)
            {
                field = null;
                if (name.Parent is not GetPropertyExpression { Property: NameExpression key } property ||
                    !ReferenceEquals(property.Object, name)) return false;
                field = key.Identifier.Value;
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

            public bool HasFieldCandidates => _fields?.Count > 0;

            public Dictionary<int, Dictionary<string, Expression>> ScalarFields(Func<Expression, FlowValueType> getType)
            {
                if (_fields == null) return null;
                Dictionary<int, Dictionary<string, Expression>> result = null;
                foreach (var (slot, fields) in _fields)
                {
                    if (!Candidates[slot] || WrittenLocals[slot] != LocalWriteKind.None || fields.Count == 0 ||
                        _binding.Function.LocalSlots[slot].Declaration is VariableDeclaration { Initializer: TypedDocumentExpression }) continue;
                    bool eligible = true;
                    foreach (var value in fields.Values)
                    {
                        var type = getType(value);
                        if (FlowValueTypeFacts.IsNumeric(type) || type is FlowValueType.Boolean or FlowValueType.String) continue;
                        eligible = false;
                        break;
                    }
                    if (eligible) (result ??= new()).Add(slot, fields);
                }
                return result;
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
                if (node is ExpressionStatement statement) node = statement.Expression;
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
                        if (Candidates[local] || _binding.Function.LocalSlots[local].Declaration is
                            VariableDeclaration { Pattern: ArrayDestructuringPattern })
                            (_read ??= new bool[Candidates.Length])[local] = true;
                        if (Candidates[local])
                        {
                            if (Definitions[local].Count == 1 &&
                                Definitions[local][0].Write is VariableDeclaration
                                    { IsConst: true, DeclaredType: null, Initializer: { } init, Parent: BlockStatement } &&
                                TryPrimitive(init, out var constant))
                                (Constants ??= new())[use] = constant;
                        }
                        // The declaration becomes a definition only after its initializer.
                        if (Candidates[local] && Definitions[local].Count == 0) Candidates[local] = false;
                        if (_assigned != null && !_assigned[local]) UnobservedInitialNulls[local] = false;
                        if (_fields != null && _fields.TryGetValue(local, out var fields) &&
                            (!IsFieldRead(use, out var field) || !fields.ContainsKey(field)))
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

                // A new field is a definition only after evaluating its RHS.
                // It must dominate subsequent reads in the declaration block.
                if (_fields != null && node is SetPropertyExpression
                    { Object: NameExpression receiverName, Property: NameExpression key, Parent: ExpressionStatement statement } set &&
                    statement.Parent is BlockStatement blockOwner &&
                    _binding.Names.TryGetValue(receiverName, out var destination) && destination.IsLocal &&
                    Candidates[destination.Local.Value] && Definitions[destination.Local.Value].Count == 1 &&
                    _fields.TryGetValue(destination.Local.Value, out var members) &&
                    _binding.Function.LocalSlots[destination.Local.Value].Declaration.Parent == blockOwner &&
                    Definitions[destination.Local.Value].Count == 1)
                {
                    Visit(set.Value);
                    if (!members.TryAdd(key.Identifier.Value, set.Value)) _fields.Remove(destination.Local.Value);
                }
                else if (node is AssignmentExpression destructuring && target is DestructuringPattern pattern)
                {
                    Visit(destructuring.Right);
                    for (var i = 0; i < pattern.Count; i++)
                    {
                        if (pattern.TargetAt(i) is not { } item) continue;
                        var destinationBinding = _binding.Names[item];
                        if (destinationBinding.Upvalue.IsValid)
                            (_writtenUpvalues ??= new bool[_binding.Function.UpvalueSlots.Length])[destinationBinding.Upvalue.Value] = true;
                        else if (destinationBinding.Local.IsValid)
                        {
                            var local = destinationBinding.Local.Value;
                            // A checked scalar keeps its storage contract, but an unknown
                            // write rules out any inference from the previous definitions.
                            if (Candidates[local] && Definitions[local].Count != 0 &&
                                _binding.Function.LocalSlots[local].Declaration is VariableDeclaration { DeclaredType: { } type } &&
                                FlowValueTypeFacts.FromCheckedTypeName(type.Name) is FlowValueType.Int32 or FlowValueType.UInt32
                                    or FlowValueType.Int64 or FlowValueType.UInt64 or FlowValueType.Number
                                    or FlowValueType.Boolean or FlowValueType.String)
                            {
                                Definitions[local].Clear();
                                Definitions[local].Add(new LocalDefinition(pattern));
                            }
                            else
                                Candidates[local] = false;
                            _fields?.Remove(local);
                            RecordWriteSlot(local);
                            if (_assigned != null) _assigned[local] = true;
                        }
                    }
                }
                else if (node is AssignmentExpression store && target is NameExpression)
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
                if (node is BinaryExpression binary) Fold(binary);
                else if (node is TemplateStringExpression template) Fold(template);
                if (node is VariableDeclaration { Pattern: null } declaration &&
                    _binding.Declarations.TryGetValue(declaration, out var slot))
                {
                    AddDefinition(slot.Value, declaration);
                    if (_assigned != null) _assigned[slot.Value] = declaration.Initializer != null;
                    // An unbraced declaration can be skipped while its local is
                    // still in scope afterwards. Its initial null remains observable.
                    AstNode owner = declaration.Parent is VariableDeclarationGroup group ? group : declaration;
                    if (owner.Parent is ForStatement loop && ReferenceEquals(loop.Initializer, owner)) owner = loop;
                    if (owner.Parent is SwitchStatement or IfStatement or WhileStatement or ForStatement or ForInStatement)
                    {
                        Candidates[slot.Value] = false;
                        _fields?.Remove(slot.Value);
                        RecordWriteSlot(slot.Value);
                    }
                    if (_captured?[slot.Value] == Capture.Pending)
                        _captured[slot.Value] = Capture.Initialized;
                }
                // An expression statement writes exactly the slots of its expression.
                if (_writes != null && start != _writes.Count && node is not ExpressionStatement)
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

            private void VisitAlternatives(AstNode condition, AstNode whenTrue, AstNode whenFalse)
            {
                Visit(condition);
                var before = SaveAssignments();
                Visit(whenTrue);
                var thenState = _assigned;
                _assigned = before;
                Visit(whenFalse);
                for (var i = 0; i < _assigned.Length; i++) _assigned[i] &= thenState[i];
                _spare = thenState;
            }

            private bool VisitConditional(AstNode node)
            {
                switch (node)
                {
                    case SwitchStatement selection:
                        Visit(selection.Selector);
                        foreach (var arm in selection.Arms) VisitOptional(arm.Body);
                        return true;
                    case SyncStatement { Timeout: not null } sync:
                        Visit(sync.Target);
                        VisitAlternatives(sync.Timeout, sync.Body, sync.Failed);
                        return true;
                    case IfStatement branch:
                        VisitAlternatives(branch.Condition, branch.Body, branch.Else);
                        return true;
                    case ConditionalExpression conditional:
                        VisitAlternatives(conditional.Condition, conditional.WhenTrue, conditional.WhenFalse);
                        return true;
                    case CompoundExpression compound when compound.Operator == Operator.CompoundCoalesce:
                        Visit(compound.Left);
                        VisitOptional(compound.Right);
                        return true;
                    case BinaryExpression binary when
                        binary.Operator == Operator.LogicalAnd || binary.Operator == Operator.LogicalOr || binary.Operator == Operator.Coalesce:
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
                    case WhileStatement { IsDoWhile: true } loop:
                        // A continue may skip a body write, and a break can skip the test entirely.
                        VisitOptional(loop.Body);
                        VisitOptional(loop.Condition);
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
