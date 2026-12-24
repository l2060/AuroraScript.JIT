using System;
using System.Collections.Generic;


namespace AuroraScript.Compiler.Ast.Statements
{
    // A comma-separated declaration occupies one statement slot (e.g. for initializer)
    // but introduces no lexical scope. Ordinary blocks flatten it on insertion.
    internal sealed class VariableDeclarationGroup : BlockStatement { }

    internal class BlockStatement : Statement
    {
        private List<Statement> _statements;
        private List<FunctionDeclaration> _functions;

        public IReadOnlyList<Statement> Statements => _statements ?? (IReadOnlyList<Statement>)Array.Empty<Statement>();
        public IReadOnlyList<FunctionDeclaration> Functions => _functions ?? (IReadOnlyList<FunctionDeclaration>)Array.Empty<FunctionDeclaration>();

        internal BlockStatement()
        {
        }

        // Analysis-only view: module statements retain their lexical module parent.
        internal static BlockStatement CreateView(IReadOnlyList<Statement> statements)
        {
            return new BlockStatement { _statements = new List<Statement>(statements) };
        }

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptBlock(this);
        }

        public void AddFunction(FunctionDeclaration function)
        {
            _functions ??= new List<FunctionDeclaration>();
            _functions.Add(function);
            AttachParent(function, this);
        }

        public void AddStatement(Statement statement)
        {
            if (statement is VariableDeclarationGroup group)
            {
                foreach (var variable in group.Statements) AddStatement(variable);
                return;
            }
            _statements ??= new List<Statement>();
            _statements.Add(statement);
            AttachParent(statement, this);
        }
    }
}
