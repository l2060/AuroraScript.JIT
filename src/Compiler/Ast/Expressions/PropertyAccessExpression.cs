namespace AuroraScript.Compiler.Ast.Expressions
{
    internal abstract class PropertyAccessExpression : OperatorExpression
    {
        protected PropertyAccessExpression(Operator op, Expression obj, Expression property) : base(op)
        {
            Object = obj;
            Property = property;
            Object.Parent = this;
            Property.Parent = this;
        }

        public readonly Expression Object;
        public readonly Expression Property;
    }
}
