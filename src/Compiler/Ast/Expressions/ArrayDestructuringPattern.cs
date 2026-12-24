using System.Collections.Generic;

namespace AuroraScript.Compiler.Ast.Expressions
{
    /// <summary>
    /// Represents an array destructuring pattern like [ a, b, ..c ]
    /// </summary>
    internal class ArrayDestructuringPattern : DestructuringPattern
    {
        public ArrayDestructuringPattern()
        {
            Elements = new List<Expression>();
        }

        /// <summary>
        /// List of element identifiers or rest elements being destructured
        /// A null entry skips one position without introducing a binding.
        /// </summary>
        public List<Expression> Elements { get; set; }

        internal override int Count => Elements.Count;
        internal override NameExpression TargetAt(int index) =>
            (NameExpression)(Elements[index] is SpreadExpression rest ? rest.Expression : Elements[index]);

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptArrayDestructuringPattern(this);
        }
    }
}
