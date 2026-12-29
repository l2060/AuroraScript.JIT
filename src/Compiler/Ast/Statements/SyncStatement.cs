using AuroraScript.Compiler.Ast.Expressions;

namespace AuroraScript.Compiler.Ast.Statements
{
    internal sealed class SyncStatement : Statement
    {
        internal SyncStatement(Expression target, Expression timeout, BlockStatement body, SourceSpan failedKeyword, BlockStatement failed)
        {
            Target = target;
            Timeout = timeout;
            Body = body;
            FailedKeyword = failedKeyword;
            Failed = failed;
            target.Parent = body.Parent = this;
            AttachParent(timeout, this);
            AttachParent(failed, this);
        }

        public readonly Expression Target;
        public readonly Expression Timeout;
        public readonly BlockStatement Body;
        public readonly SourceSpan FailedKeyword;
        public readonly BlockStatement Failed;

        public override void Accept(IAstVisitor visitor) => visitor.AcceptSyncStatement(this);
    }
}
