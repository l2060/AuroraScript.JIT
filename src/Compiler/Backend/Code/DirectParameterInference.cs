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
                // Only a scalar lambda retains a generic entry for incompatible callers.
                NeedsEvidence |= _declared[i] == FlowValueType.None &&
                    !function.IsNativeDeclared && function.CallableType == null;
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
            var current = GetUse(name);
            if (TryGetForwardedArgument(module, names, current, out var callee, out var argument))
                (_forwarded ??= new()).Add((index, callee, argument));
            else
                Merge(ref _demands[index], GetLocalDemand(current));
        }

        public static AstNode GetUse(NameExpression name)
        {
            AstNode current = name;
            while (current.Parent is GroupExpression group && group.Expressions.Count == 1 &&
                ReferenceEquals(group.Expression, current))
                current = group;
            return current;
        }

        // Both parameter inference and local storage must establish the same positional mapping.
        public static bool TryGetForwardedArgument(ModulePlan module, Dictionary<NameExpression, BoundName> names,
            AstNode use, out int callee, out int argument)
        {
            callee = argument = -1;
            if (use.Parent is not FunctionCallExpression { HasSpread: false, Target: NameExpression target } call ||
                !names.TryGetValue(target, out var binding) || !binding.DirectFunction.IsValid)
                return false;
            for (var i = 0; i < call.Arguments.Count; i++)
            {
                if (!ReferenceEquals(call.Arguments[i], use)) continue;
                argument = i;
                callee = module.GetFunctionIndex(binding.DirectFunction);
                return callee >= 0;
            }
            return false;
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
            else if (current != use) current = NativeCoercionKind.None;
        }

        private static NativeCoercionKind GetLocalDemand(AstNode current)
        {
            if (current.Parent is BinaryExpression binary &&
                (ReferenceEquals(binary.Left, current) ||
                    ReferenceEquals(binary.Right, current)))
            {
                // Addition can concatenate. It cannot demand a numeric conversion.
                if (FlowValueTypeFacts.IsCoercingArithmetic(binary.Operator))
                {
                    // Preserve exact 64-bit operations unless the other operand
                    // establishes Number arithmetic. Apply any outer truncation last.
                    var other = ReferenceEquals(binary.Left, current) ? binary.Right : binary.Left;
                    return other is LiteralExpression literal &&
                        FlowValueTypeFacts.IsNumberCompatible(LiteralTypeFacts.GetType(literal)) &&
                        !FlowValueTypeFacts.MayPromoteInteger(binary.Operator, FlowValueType.Dynamic, LiteralTypeFacts.GetType(literal))
                            ? NativeCoercionKind.ArithmeticNumber : NativeCoercionKind.None;
                }
                // A null left operand returns the right value unchanged. At
                // binding time an arbitrary left expression may still be null.
                if (binary.Operator == Operator.BitwiseOr && ReferenceEquals(binary.Right, current) &&
                    !(binary.Left is LiteralExpression left && FlowValueTypeFacts.IsNumeric(LiteralTypeFacts.GetType(left))))
                    return NativeCoercionKind.None;
                if (FlowValueTypeFacts.IsBitwise(binary.Operator)) return NativeCoercionKind.Int32Bitwise;
                return NativeCoercionKind.None;
            }

            if (current.Parent is UnaryExpression unary &&
                ReferenceEquals(unary.Expression, current))
            {
                if (unary.Operator == Operator.BitwiseNot)
                {
                    return NativeCoercionKind.Int32Bitwise;
                }
                return FlowValueTypeFacts.UnaryDemand(unary.Operator, FlowValueType.Dynamic);
            }

            return FlowValueTypeFacts.IsCondition(current) ? NativeCoercionKind.Boolean : NativeCoercionKind.None;
        }
    }
}
