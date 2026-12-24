namespace AuroraScript.Compiler.Ast.Expressions
{
    internal enum UnaryType
    {
        Prefix,
        Post
    }

    /// <summary>
    /// Postfix Expression
    /// i++
    /// i--
    /// </summary>
    internal class UnaryExpression : OperatorExpression
    {
        public readonly UnaryType Type;

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptUnaryExpression(this);
        }

        internal UnaryExpression(Operator @operator, UnaryType type, Expression expression) : base(@operator)
        {
            Type = type;
            Expression = expression;
            Expression.Parent = this;
        }

        public readonly Expression Expression;
    }
}
