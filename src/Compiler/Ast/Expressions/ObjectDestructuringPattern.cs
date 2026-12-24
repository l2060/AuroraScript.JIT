using System.Collections.Generic;

namespace AuroraScript.Compiler.Ast.Expressions
{
    /// <summary>
    /// Represents an object destructuring pattern like { a, b: name, ...other }.
    /// </summary>
    internal class ObjectDestructuringPattern : DestructuringPattern
    {
        internal readonly record struct Property(Token Key, NameExpression Target)
        {
            public string Value => Target.Identifier.Value;
            public SourceSpan Range => Target.Identifier.Range;
        }

        // A null key denotes the final rest binding.
        public List<Property> Properties { get; } = new();
        internal bool HasRest => Properties.Count > 0 && Properties[^1].Key == null;
        internal override int Count => Properties.Count;
        internal override NameExpression TargetAt(int index) => Properties[index].Target;

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptObjectDestructuringPattern(this);
        }
    }
}
