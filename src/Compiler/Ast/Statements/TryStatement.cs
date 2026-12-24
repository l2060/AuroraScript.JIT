namespace AuroraScript.Compiler.Ast.Statements
{
    internal class TryStatement : Statement
    {
        internal TryStatement(Statement body, string catchVariable, Statement catchBody, Statement finallyBody, bool hasRethrow)
        {
            Body = body;
            CatchVariable = catchVariable;
            CatchBody = catchBody;
            FinallyBody = finallyBody;
            HasRethrow = hasRethrow;
            if (body != null) body.Parent = this;
            if (catchBody != null) catchBody.Parent = this;
            if (finallyBody != null) finallyBody.Parent = this;
        }

        public readonly Statement Body;
        public readonly string CatchVariable;
        public readonly Statement CatchBody;
        public readonly Statement FinallyBody;
        public readonly bool HasRethrow;

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptTryStatement(this);
        }
    }
}
