using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Code
{
    internal static partial class TypedFunctionBuilder
    {
        internal sealed class FunctionLocalDefinitions
        {
            private readonly FunctionBinding _binding;
            private readonly List<int>[] _writesBySlot;
            private readonly Dictionary<AstNode, (int Start, int End)> _subtreeWrites = new(ReferenceEqualityComparer.Instance);
            private int _writeCount;

            public List<LocalDefinition>[] Definitions { get; }
            public bool[] Candidates { get; }

            public FunctionLocalDefinitions(FunctionBinding binding, Func<LocalSlotId, bool> isCaptured)
            {
                _binding = binding;
                var slots = binding.Function.LocalSlots;
                Definitions = new List<LocalDefinition>[slots.Length];
                Candidates = new bool[slots.Length];
                _writesBySlot = new List<int>[slots.Length];
                for (var i = 0; i < slots.Length; i++)
                {
                    var slot = slots[i];
                    Definitions[i] = new();
                    Candidates[i] = !slot.IsParameter && !isCaptured(slot.Id) &&
                        slot.Declaration is not VariableDeclaration { Pattern: not null };
                }
                if (binding.Function.HasDefaultParameters)
                    foreach (var parameter in binding.Function.Declaration.Parameters)
                        Visit(parameter.Initializer);
                Visit(binding.Function.Declaration?.Body);
            }

            public bool WritesLocal(AstNode node, LocalSlotId slot)
            {
                var writes = _writesBySlot[slot.Value];
                if (writes == null || node == null || !_subtreeWrites.TryGetValue(node, out var range))
                    return false;
                var index = writes.BinarySearch(range.Start);
                if (index >= 0) return true;
                index = ~index;
                return index < writes.Count && writes[index] < range.End;
            }

            private void Visit(AstNode node)
            {
                if (node == null || node is FunctionDeclaration or LambdaExpression) return;
                var start = _writeCount;
                if (node is VariableDeclaration { Pattern: null } declaration &&
                    _binding.Declarations.TryGetValue(declaration, out var slot))
                {
                    Definitions[slot.Value].Add(new(declaration));
                }
                else
                {
                    var target = node switch
                    {
                        AssignmentExpression assignment => assignment.Left,
                        CompoundExpression compound => compound.Left,
                        UnaryExpression unary when IsMutation(unary.Operator) => unary.Expression,
                        ForInStatement forIn => forIn.Iterator?.Left,
                        _ => null
                    };
                    if (target is NameExpression name && _binding.Names.TryGetValue(name, out var binding) && binding.Local.IsValid)
                    {
                        var local = binding.Local.Value;
                        if (node is ForInStatement) Candidates[local] = false;
                        else Definitions[local].Add(new(node));
                        if (binding.IsLocal) (_writesBySlot[local] ??= new()).Add(_writeCount++);
                    }
                }
                var visitor = new ChildVisitor(this);
                AstTraversal.VisitChildren(node, ref visitor);
                // Depth-first numbering makes all writes in a subtree contiguous.
                // Read-only nodes need no index entry.
                if (start != _writeCount) _subtreeWrites[node] = (start, _writeCount);
            }

            private readonly struct ChildVisitor(FunctionLocalDefinitions owner) : IAstChildVisitor
            {
                public void Visit(AstNode node) => owner.Visit(node);
            }
        }
    }
}
