namespace AuroraScript.Compiler.Ast
{
    /// <summary>
    /// A source-level type contract. Type references are intentionally kept
    /// separate from backend flow facts so user-defined types do not expand
    /// the native representation enum.
    /// </summary>
    internal sealed class TypeReference
    {
        internal static TypeReference ForCallable(string owner, FunctionTypeDeclaration signature)
        {
            var name = signature.Name;
            var key = new Tokens.IdentifierToken { Value = owner + "." + name.Value, Range = name.Range };
            return new TypeReference(key) { Declaration = signature };
        }

        internal TypeReference(Token token)
            : this(null, token)
        {
        }

        internal TypeReference(Token qualifier, Token token)
        {
            Qualifier = qualifier;
            Token = token;
        }

        internal AstNode Declaration { get; set; }

        internal bool RefersToSameType(TypeReference other) =>
            other != null && (Declaration != null || other.Declaration != null
                ? ReferenceEquals(Declaration, other.Declaration)
                : QualifierName == other.QualifierName && Name == other.Name);

        public string Name => Token.Value;

        public string QualifierName => Qualifier?.Value;

        public string DisplayName => Qualifier == null
            ? Name
            : Qualifier.Value + "." + Name;

        public Token Qualifier { get; }

        public Token Token { get; }

        /// <summary>
        /// Host-bound callable contracts may explicitly permit script null for
        /// an object-backed parameter without weakening its non-null native type.
        /// </summary>
        internal bool AllowsNull { get; set; }
    }
}
