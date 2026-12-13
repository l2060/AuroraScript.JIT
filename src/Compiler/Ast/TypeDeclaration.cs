using System.Collections.Generic;
using AuroraScript.Compiler.Ast.Statements;

namespace AuroraScript.Compiler.Ast
{
    /// <summary>
    /// A structural contract shared by type analysis and runtime checks.
    /// </summary>
    internal sealed class TypeDeclaration : Statement, INamedStatement
    {
        private readonly Dictionary<string, TypeFieldDeclaration> _fieldsByName;

        public bool TryGetField(string name, out TypeFieldDeclaration field) => _fieldsByName.TryGetValue(name, out field);

        internal TypeDeclaration(
            MemberAccess access,
            Token name,
            IReadOnlyList<TypeFieldDeclaration> fields,
            Dictionary<string, TypeFieldDeclaration> fieldsByName)
        {
            Access = access;
            Name = name;
            Fields = fields;
            _fieldsByName = fieldsByName;
            for (var i = 0; i < Fields.Count; i++)
            {
                Fields[i].Parent = this;
            }
        }

        public MemberAccess Access { get; }

        public Token Name { get; }

        public IReadOnlyList<TypeFieldDeclaration> Fields { get; }

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptTypeDeclaration(this);
        }
    }

    internal sealed class TypeFieldDeclaration : AstNode, INamedStatement
    {
        internal TypeFieldDeclaration(TypeReference type, Token name)
        {
            Type = type;
            Name = name;
        }

        internal TypeFieldDeclaration(Token owner, FunctionTypeDeclaration method)
        {
            Method = method;
            Name = method.Name;
            // Inline signatures have an identity but never enter the module's type namespace.
            Type = TypeReference.ForCallable(owner.Value, method);
        }

        public TypeReference Type { get; }

        public Token Name { get; }

        public FunctionTypeDeclaration Method { get; }

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptTypeFieldDeclaration(this);
        }
    }
}
