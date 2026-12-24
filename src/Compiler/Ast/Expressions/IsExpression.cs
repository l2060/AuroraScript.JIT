using AuroraScript.Compiler.Ast.Statements;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Ast.Expressions
{
    internal sealed class IsExpression : Expression
    {
        public Expression Value { get; }
        public Token IsToken { get; }
        public Token NotToken { get; }
        public TypeReference TargetType { get; }
        public VariableDeclaration Binding { get; }

        internal IsExpression(Expression value, Token keyword, Token negation, TypeReference targetType, Token name)
        {
            Value = value;
            value.Parent = this;
            IsToken = keyword;
            NotToken = negation;
            TargetType = targetType;
            if (name != null)
                Binding = new VariableDeclaration(MemberAccess.Internal, true, name, null)
                {
                    DeclaredType = targetType, Parent = this, Range = name.Range
                };
        }

        public override void Accept(IAstVisitor visitor) => visitor.AcceptIsExpression(this);

        internal const string InvalidPosition = "An 'is' binding requires an if or while condition.";
        internal static string Unassigned(string name) => $"Pattern variable '{name}' is not definitely assigned here.";

        private BindingScope _scope;
        internal BindingScope Scope => _scope ??= new BindingScope(this);

        internal sealed class BindingScope
        {
            internal readonly Statement Condition;
            internal readonly List<SourceSpan> Ranges = new();

            internal BindingScope(IsExpression test) => Condition = test.CollectRanges(Ranges);

            internal bool Contains(int offset)
            {
                foreach (var range in Ranges)
                    if (range.Offset <= offset && offset < range.Offset + range.Length) return true;
                return false;
            }
        }

        // A result of true (or false) on the current expression guarantees a match.
        // Once two paths merge without that guarantee, neither result implies a match.
        private Statement CollectRanges(List<SourceSpan> ranges)
        {
            bool? matchedOn = true;
            AstNode node = this;
            for (; node.Parent != null; node = node.Parent)
            {
                switch (node.Parent)
                {
                    case GroupExpression { Expressions.Count: 1 }:
                        continue;
                    case UnaryExpression unary when unary.Operator == Operator.LogicalNot:
                        matchedOn = !matchedOn;
                        continue;
                    case BinaryExpression binary when binary.Operator == Operator.LogicalAnd ||
                                                      binary.Operator == Operator.LogicalOr:
                        var required = binary.Operator == Operator.LogicalAnd;
                        if (matchedOn != required) matchedOn = null;
                        else if (node == binary.Left) Include(binary.Right);
                        continue;
                    case WhileStatement loop when loop.Condition == node:
                        if (!loop.IsDoWhile && matchedOn == true) Include(loop.Body);
                        return loop;
                    case IfStatement branch when branch.Condition == node:
                        if (matchedOn is bool success)
                        {
                            Include(success ? branch.Body : branch.Else);
                            if (Exits(success ? branch.Else : branch.Body) && branch.Parent is BlockStatement block)
                            {
                                var tail = block.Range;
                                tail.StartLine = branch.Range.EndLine;
                                tail.StartColumn = branch.Range.EndColumn;
                                tail.Offset = branch.Range.Offset + branch.Range.Length;
                                tail.Length = block.Range.Offset + block.Range.Length - tail.Offset;
                                ranges.Add(tail);
                            }
                        }
                        return branch;
                    default:
                        return null;
                }
            }
            return null;

            void Include(AstNode part)
            {
                if (part != null) ranges.Add(part.Range);
            }
        }

        private static bool Exits(Statement statement)
        {
            switch (statement)
            {
                case ReturnStatement or ThrowStatement or ContinueStatement or BreakStatement:
                    return true;
                case BlockStatement block:
                    foreach (var child in block.Statements)
                        if (Exits(child)) return true;
                    return false;
                case IfStatement branch:
                    return Exits(branch.Body) && Exits(branch.Else);
                default:
                    return false;
            }
        }
    }
}
