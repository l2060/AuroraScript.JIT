namespace AuroraScript.Compiler.Ast.Expressions
{
    internal class SetPropertyExpression : PropertyAccessExpression
    {
        public SetPropertyExpression(Expression obj, Expression property, Expression value)
            : base(Operator.Assignment, obj, property)
        {
            Value = value;
            Value.Parent = this;
        }

        public readonly Expression Value;

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptSetPropertyExpression(this);
        }
    }
}
