using AuroraScript.Compiler;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;

namespace AuroraScript.LanguageServices.Internal;

internal sealed class AstQueryContext
{
    public Expression? Expression { get; init; }
    public Token? DestructuredKey { get; init; }
    public Expression? DestructuredSource => Expression is ObjectDestructuringPattern pattern
        ? pattern.Parent switch
        {
            VariableDeclaration binding => binding.Initializer,
            AssignmentExpression assignment => assignment.Right,
            _ => null
        }
        : null;

    /// <summary>
    /// Type name asserted by a typed parameter or an <c>as</c> expression.
    /// </summary>
    public Token? TypeReference { get; init; }

    public Token? TypeQualifier { get; init; }

    public NameExpression? Name { get; init; }
    public ParameterDeclaration? Parameter { get; init; }
    public PropertyAccessExpression? PropertyAccess { get; init; }
    public FunctionCallExpression? Call { get; init; }
    public NewExpression? NewExpression { get; init; }
    public bool IsOnPropertyOwner { get; init; }
    public bool IsOnPropertyName { get; init; }
    public bool IsAfterMemberAccessDot { get; init; }
}
