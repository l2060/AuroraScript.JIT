using AuroraScript.Runtime.Serialization;

namespace AuroraScript.Compiler.Ast.Expressions
{
    internal enum TypedDocumentValueKind { Literal, Expression, Construction }

    // Only construction accepts a data representation in place of an instance.
    internal sealed class TypedDocumentExpression : Expression
    {
        internal TypedDocumentExpression(Expression value, TypeReference type, TypedDocumentValueKind kind)
        {
            Value = value;
            Type = type;
            Kind = kind;
            value.Parent = this;
        }

        public readonly Expression Value;
        public readonly TypedDocumentValueKind Kind;
        public TypeReference Type { get; internal set; }
        // Source spelling (e.g. Int64) and script boundary (int64) can differ.
        public TypeReference Contract { get; internal set; }

        // Editor queries also run on parsed documents before the link pass sets Contract.
        internal TypeReference GetScriptType()
        {
            if (Contract != null) return Contract;
            if (Type == null || Type.Qualifier != null || TypedDocumentNumbers.Resolve(TypeName) is not { } number)
                return Type;
            var scriptName = TypedDocumentNumbers.Names(number).Script;
            if (scriptName == TypeName) return Type;
            return new TypeReference(new Tokens.IdentifierToken
            {
                Value = scriptName,
                Range = TypeToken.Range
            });
        }

        public string TypeName => Type?.Name;
        public Token TypeToken => Type?.Token;
        public bool IsComputed => Kind != TypedDocumentValueKind.Literal;

        public override void Accept(IAstVisitor visitor) => visitor.AcceptTypedDocumentExpression(this);
    }
}
