using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Code
{
    // Lexical uses and explicit annotations stay fixed throughout module inference.
    // Only a use forwarded to another direct parameter depends on the current pass.
    internal sealed class DirectParameterInference
    {
        private readonly FlowValueType[] _declared;
        // Null means unused so far. None records an incompatible use.
        private NativeCoercionKind?[] _demands;
        private NativeCoercionKind?[] _resolved;
        private List<(int Parameter, int Callee, int Argument)> _forwarded;

        public DirectParameterInference(ModulePlan module, FunctionPlan function)
        {
            _declared = new FlowValueType[function.ParameterCount];
            for (var i = 0; i < _declared.Length; i++)
            {
                var slot = function.LocalSlots[function.FirstParameterSlot + i];
                _declared[i] = slot.Declaration is ParameterDeclaration parameter
                    ? TypeReferenceFacts.GetFlowType(module.Declaration, parameter.DeclaredType)
                    : FlowValueType.None;
                NeedsEvidence |= _declared[i] == FlowValueType.None;
                if (_declared[i] == FlowValueType.None ||
                    (_declared[i] == FlowValueType.Number && function.CallableType == null))
                    _demands ??= new NativeCoercionKind?[_declared.Length];
            }
        }

        public bool NeedsEvidence { get; }
        public FlowValueType DeclaredType(int index) => _declared[index];

        public void RecordUse(ModulePlan module, NameExpression name, int index,
            Dictionary<NameExpression, BoundName> names)
        {
            if (_demands == null || (uint)index >= (uint)_declared.Length ||
                _declared[index] is not (FlowValueType.None or FlowValueType.Number) ||
                _demands[index] == NativeCoercionKind.None ||
                (name.Parent is AssignmentExpression assignment && ReferenceEquals(assignment.Left, name)))
                return;
            AstNode current = name;
            while (current.Parent is GroupExpression group &&
                group.Expressions.Count == 1 &&
                ReferenceEquals(group.Expression, current))
            {
                current = group;
            }

            if (current.Parent is FunctionCallExpression call && call.Target is NameExpression target &&
                names.TryGetValue(target, out var binding) && binding.DirectFunction.IsValid)
            {
                for (var i = 0; i < call.Arguments.Count; i++)
                {
                    if (!ReferenceEquals(call.Arguments[i], current)) continue;
                    (_forwarded ??= new()).Add((index, module.GetFunctionIndex(binding.DirectFunction), i));
                    return;
                }
            }
            Merge(ref _demands[index], GetLocalDemand(current));
        }

        public NativeCoercionKind?[] GetDemands(DirectParameterType[][] parameters)
        {
            if (_forwarded == null) return _demands;
            var result = _resolved ??= new NativeCoercionKind?[_demands.Length];
            _demands.CopyTo(result, 0);
            foreach (var use in _forwarded)
            {
                var signature = parameters[use.Callee];
                var demand = signature != null && use.Argument < signature.Length
                    ? signature[use.Argument].Coercion : NativeCoercionKind.None;
                Merge(ref result[use.Parameter], demand);
            }
            return result;
        }

        private static void Merge(ref NativeCoercionKind? current, NativeCoercionKind use)
        {
            if (use == NativeCoercionKind.None) current = NativeCoercionKind.None;
            else if (current == null) current = use;
            else if (current is NativeCoercionKind.Int32Bitwise or NativeCoercionKind.Int32Shift &&
                     use is NativeCoercionKind.Int32Bitwise or NativeCoercionKind.Int32Shift)
                current = NativeCoercionKind.Int32Bitwise;
            else if (current != use) current = NativeCoercionKind.None;
        }

        private static NativeCoercionKind GetLocalDemand(AstNode current)
        {
            if (current.Parent is BinaryExpression binary &&
                (ReferenceEquals(binary.Left, current) ||
                    ReferenceEquals(binary.Right, current)))
            {
                if (binary.Operator == Operator.Add ||
                    binary.Operator == Operator.Subtract ||
                    binary.Operator == Operator.Multiply ||
                    binary.Operator == Operator.Divide ||
                    binary.Operator == Operator.Modulo)
                {
                    var coercion = GetContainingInt32Coercion(binary);
                    if (coercion != NativeCoercionKind.None)
                    {
                        return coercion;
                    }
                    return NativeCoercionKind.ArithmeticNumber;
                }
                if (binary.Operator == Operator.BitwiseAnd ||
                    binary.Operator == Operator.BitwiseOr ||
                    binary.Operator == Operator.BitwiseXor)
                {
                    return NativeCoercionKind.Int32Bitwise;
                }
                if (binary.Operator == Operator.LeftShift ||
                    binary.Operator == Operator.SignedRightShift ||
                    binary.Operator == Operator.UnSignedRightShift)
                {
                    return NativeCoercionKind.Int32Shift;
                }
                return NativeCoercionKind.None;
            }

            if (current.Parent is UnaryExpression unary &&
                ReferenceEquals(unary.Expression, current))
            {
                if (unary.Operator == Operator.BitwiseNot)
                {
                    return NativeCoercionKind.Int32Bitwise;
                }
                if (unary.Operator == Operator.Negate)
                {
                    return NativeCoercionKind.ArithmeticNumber;
                }
                return unary.Operator == Operator.LogicalNot
                    ? NativeCoercionKind.Boolean
                    : NativeCoercionKind.None;
            }

            if (current.Parent is IfStatement @if &&
                ReferenceEquals(@if.Condition, current))
            {
                return NativeCoercionKind.Boolean;
            }
            if (current.Parent is WhileStatement @while &&
                ReferenceEquals(@while.Condition, current))
            {
                return NativeCoercionKind.Boolean;
            }
            if (current.Parent is ForStatement @for &&
                ReferenceEquals(@for.Condition, current))
            {
                return NativeCoercionKind.Boolean;
            }
            return NativeCoercionKind.None;
        }

        private static NativeCoercionKind GetContainingInt32Coercion(
            Expression expression)
        {
            AstNode current = expression;
            while (current.Parent is GroupExpression group &&
                group.Expressions.Count == 1 &&
                ReferenceEquals(group.Expression, current))
            {
                current = group;
            }
            if (current.Parent is not BinaryExpression binary ||
                (!ReferenceEquals(binary.Left, current) &&
                    !ReferenceEquals(binary.Right, current)))
            {
                return NativeCoercionKind.None;
            }
            var op = binary.Operator;
            if (op == Operator.BitwiseAnd ||
                op == Operator.BitwiseOr ||
                op == Operator.BitwiseXor)
            {
                return NativeCoercionKind.Int32Bitwise;
            }
            return op == Operator.LeftShift ||
                op == Operator.SignedRightShift ||
                op == Operator.UnSignedRightShift
                    ? NativeCoercionKind.Int32Shift
                    : NativeCoercionKind.None;
        }
    }
}
