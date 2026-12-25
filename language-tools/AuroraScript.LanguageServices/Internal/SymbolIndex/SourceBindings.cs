using AuroraScript.Compiler;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.LanguageServices.Text;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Internal.SymbolIndex;

// Keep the roles of source tokens separate from the name of the bound variable.
// In {item}, for example, the same token represents both a key and a binding.
internal sealed class SourceBindings
{
    public List<TypeReference> Types { get; } = new();
    public List<(Token Key, Expression Site)> Members { get; } = new();
    private readonly List<Token> _names = new();
    public bool ReadsName(SourceSpan scope, string name)
    {
        foreach (var token in _names)
            if (token.Value == name && scope.Contains(TextRange.FromSourceSpan(token.Range).Start)) return true;
        return false;
    }

    private HashSet<TextPosition>? _shorthand;

    public bool IsShorthand(TextPosition start) => _shorthand?.Contains(start) == true;

    public SourceBindings(ModuleDeclaration module)
    {
        var walker = new Collector(this);
        foreach (var context in module.Contexts) Add(context.DeclaredType);
        foreach (var signature in module.FunctionTypes) Signature(signature);
        foreach (var type in module.Types)
            foreach (var field in type.Fields)
                if (field.Method != null) Signature(field.Method);
                else Add(field.Type);
        walker.Visit(module);
    }

    private void Signature(FunctionTypeDeclaration signature)
    {
        Add(signature.ReturnType);
        foreach (var parameter in signature.Parameters) Add(parameter.DeclaredType);
    }

    private void Add(TypeReference? type)
    {
        if (type != null) Types.Add(type);
    }

    private void Member(Token key, Expression site, Expression? value)
    {
        Members.Add((key, site));
        if (value is NameExpression name && name.Identifier.Range.Offset == key.Range.Offset)
            (_shorthand ??= new()).Add(TextRange.FromSourceSpan(key.Range).Start);
    }

    private struct Collector(SourceBindings sites) : IAstChildVisitor
    {
        public void Visit(AstNode node)
        {
            switch (node)
            {
                case NameExpression value when value.Parent is not PropertyAccessExpression access || access.Property != value:
                    sites._names.Add(value.Identifier);
                    break;
                case FunctionDeclaration f: sites.Add(f.ReturnType); break;
                case VariableDeclaration v: sites.Add(v.DeclaredType); break;
                case CheckExpression check: sites.Add(check.AssertedType); break;
                case IsExpression test: sites.Add(test.TargetType); break;
                case MapExpression map: sites.Add(map.ConstructedType); break;
                case TypedDocumentExpression doc: sites.Add(doc.Type); break;
                case MapKeyValueExpression entry:
                    sites.Member(entry.Key, entry, entry.Value);
                    break;
                case ObjectDestructuringPattern pattern:
                    foreach (var property in pattern.Properties)
                        if (property.Key != null) sites.Member(property.Key, pattern, property.Target);
                    break;
                case PropertyAccessExpression { Property: NameExpression name } property:
                    sites.Members.Add((name.Identifier, property));
                    break;
            }
            AstTraversal.VisitChildren(node, ref this);
        }
    }
}
