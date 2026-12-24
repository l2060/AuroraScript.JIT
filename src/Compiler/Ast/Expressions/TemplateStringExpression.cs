using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Ast.Expressions
{
    internal sealed class TemplateStringExpression : Expression
    {
        private readonly TemplateStringPart[] _parts;

        public TemplateStringExpression(IEnumerable<TemplateStringPart> parts)
        {
            ArgumentNullException.ThrowIfNull(parts);

            _parts = parts is TemplateStringPart[] array
                ? array
                : new List<TemplateStringPart>(parts).ToArray();

            for (var i = 0; i < _parts.Length; i++)
            {
                if (_parts[i].Expression != null)
                {
                    _parts[i].Expression.Parent = this;
                }
            }
        }

        public IReadOnlyList<TemplateStringPart> Parts => _parts;
        public int PartCount => _parts.Length;

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptTemplateStringExpression(this);
        }
    }

    internal readonly struct TemplateStringPart
    {
        public TemplateStringPart(string literal)
        {
            Literal = literal ?? string.Empty;
            Expression = null;
        }

        public TemplateStringPart(Expression expression)
        {
            ArgumentNullException.ThrowIfNull(expression);

            Literal = null;
            Expression = expression;
        }

        public string Literal { get; }
        public Expression Expression { get; }
        public bool IsLiteral => Expression == null;
    }
}
