namespace AuroraScript.Compiler.Ast.Expressions
{
    internal class GetPropertyExpression : PropertyAccessExpression
    {
        internal GetPropertyExpression(Operator @operator, Expression objectExp, Expression propertyExp)
            : base(@operator, objectExp, propertyExp)
        {
        }

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptGetPropertyExpression(this);
        }
    }
}