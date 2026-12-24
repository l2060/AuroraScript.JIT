namespace AuroraScript.Compiler.Ast.Expressions
{
    internal class NameExpression : Expression
    {

        public NameExpression(Token identifier)
        {
            Identifier = identifier;
        }

        /// <summary>
        /// member name
        /// </summary>
        public readonly Token Identifier;

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptName(this);
        }
    }
}