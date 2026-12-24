namespace AuroraScript.Compiler.Ast.Expressions;

internal abstract class DestructuringPattern : Expression
{
    internal abstract int Count { get; }
    internal abstract NameExpression TargetAt(int index);
}
