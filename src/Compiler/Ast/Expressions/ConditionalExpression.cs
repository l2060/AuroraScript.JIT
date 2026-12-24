namespace AuroraScript.Compiler.Ast.Expressions
{
    internal sealed class ConditionalExpression : OperatorExpression
    {
        internal ConditionalExpression(Expression condition, Expression whenTrue, Expression whenFalse)
            : base(Operator.Conditional)
        {
            Condition = condition;
            WhenTrue = whenTrue;
            WhenFalse = whenFalse;
            condition.Parent = whenTrue.Parent = whenFalse.Parent = this;
        }

        public readonly Expression Condition;
        public readonly Expression WhenTrue;
        public readonly Expression WhenFalse;

        public override void Accept(IAstVisitor visitor) => visitor.AcceptConditionalExpression(this);
    }
}
