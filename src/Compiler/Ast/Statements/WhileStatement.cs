using AuroraScript.Compiler.Ast.Expressions;


namespace AuroraScript.Compiler.Ast.Statements
{
    internal class WhileStatement : Statement
    {
        internal WhileStatement(Expression condition, Statement body, bool isDoWhile = false)
        {
            Condition = condition;
            Body = body;
            IsDoWhile = isDoWhile;
            if (condition != null) condition.Parent = this;
            if (body != null) body.Parent = this;
        }

        public readonly Expression Condition;

        public readonly Statement Body;
        public readonly bool IsDoWhile;


        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptWhileStatement(this);
        }
    }
}
