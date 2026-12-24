using AuroraScript.Compiler.Ast.Statements;
using System;


namespace AuroraScript.Compiler.Ast.Expressions
{
    /// <summary>
    /// variable declaration
    /// </summary>
    internal class VariableDeclaration : Statement, INamedStatement
    {
        internal VariableDeclaration(MemberAccess access, Boolean isConst, Token nameToken, Expression initializer)
        {
            Access = access;
            IsConst = isConst;
            Name = nameToken;

            if (initializer != null)
            {
                Initializer = initializer;
                Initializer.Parent = this;
            }
        }

        /// <summary>
        /// Constructor for destructuring patterns
        /// </summary>
        internal VariableDeclaration(MemberAccess access, Boolean isConst, Expression pattern, Expression initializer)
        {
            Access = access;
            IsConst = isConst;
            Pattern = pattern;
            Pattern.Parent = this;

            if (initializer != null)
            {
                Initializer = initializer;
                Initializer.Parent = this;
            }
        }

        /// <summary>
        /// variable names
        /// </summary>
        public Token Name { get; set; }

        public TypeReference DeclaredType { get; set; }

        /// <summary>
        /// Destructuring pattern (for object/array destructuring)
        /// </summary>
        public Expression Pattern { get; set; }

        /// <summary>
        /// var initialize statement
        /// </summary>
        public Expression Initializer;


        /// <summary>
        /// Function Access
        /// </summary>
        public MemberAccess Access { get; set; }

        /// <summary>
        /// this variable use const declare
        /// </summary>
        public bool IsConst { get; set; }

        /// <summary>
        /// External variable declaration only. No module property is emitted for this declaration.
        /// </summary>
        public bool IsDeclare { get; set; }

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptVarDeclaration(this);
        }
    }
}
