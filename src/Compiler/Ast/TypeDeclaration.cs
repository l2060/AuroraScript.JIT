using System;
using System.Collections.Generic;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Tokens;
using AuroraScript.Compiler.Ast.Statements;

namespace AuroraScript.Compiler.Ast
{
    /// <summary>
    /// A structural contract shared by type analysis and runtime checks.
    /// </summary>
    internal sealed class TypeDeclaration : Statement, INamedStatement
    {
        private readonly Dictionary<string, TypeFieldDeclaration> _fieldsByName;

        public bool TryGetField(string name, out TypeFieldDeclaration field) =>
            _fieldsByName.TryGetValue(name, out field) && field.Type != null;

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

        internal static TypeDeclaration Anonymous(ModuleDeclaration module, MapExpression map,
            string identity, Func<TypedDocumentExpression, TypeReference> resolve)
        {
            var fields = new List<TypeFieldDeclaration>(map.Entries.Count);
            var names = new Dictionary<string, TypeFieldDeclaration>(StringComparer.Ordinal);
            foreach (MapKeyValueExpression entry in map.Entries)
            {
                var field = new TypeFieldDeclaration(resolve((TypedDocumentExpression)entry.Value), entry.Key)
                    { Range = entry.Range, IsReadOnly = entry.ReadOnly };
                fields.Add(field);
                names.Add(field.Name.Value, field);
            }
            var name = new IdentifierToken { Value = identity, Range = map.Range };
            return new TypeDeclaration(MemberAccess.Internal, name, fields, names)
                { IsAnonymous = true, Range = map.Range, Parent = module };
        }

        // Anonymous initializers never enter the module's type namespace. A null
        // field contract denotes an ordinary, dynamically writable property.
        internal bool IsAnonymous { get; init; }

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
        public bool IsReadOnly { get; init; }

        public Token Name { get; }

        public FunctionTypeDeclaration Method { get; }

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptTypeFieldDeclaration(this);
        }
    }
}
