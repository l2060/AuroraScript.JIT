using AuroraScript.Compiler.Ast.Expressions;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Ast.Statements
{
    internal sealed class SwitchStatement : Statement
    {
        public SwitchStatement(Expression selector)
        {
            Selector = selector;
            selector.Parent = this;
        }

        public readonly Expression Selector;
        public readonly List<Arm> Arms = new();
        public bool HasDefault => Arms.Count != 0 && Arms[^1].Labels.Count == 0;

        internal readonly record struct Arm(List<Expression> Labels, BlockStatement Body);

        public override void Accept(IAstVisitor visitor) => visitor.AcceptSwitchStatement(this);
    }
}
