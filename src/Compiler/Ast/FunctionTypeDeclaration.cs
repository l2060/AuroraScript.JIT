using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Ast
{
    // Shared source signature. Read it from a function after contextual inference
    // so a lambda's return type is never cached before it has been determined.
    internal readonly struct CallableSignature(IReadOnlyList<ParameterDeclaration> parameters, TypeReference returnType)
    {
        public IReadOnlyList<ParameterDeclaration> Parameters { get; } = parameters;
        public TypeReference ReturnType { get; } = returnType;
        public bool HasRest => Parameters.Count != 0 && Parameters[^1].IsSpreadOperator;
        public int Arity => HasRest ? ~(Parameters.Count - 1) : Parameters.Count;

        public bool IsStrong
        {
            get
            {
                if (ReturnType != null) return true;
                for (var i = 0; i < Parameters.Count; i++)
                    if (Parameters[i].DeclaredType != null) return true;
                return false;
            }
        }

        // The return type occupies slot zero in the emitted signature.
        public TypeReference GetSlot(int index) => index == 0 ? ReturnType : Parameters[index - 1].DeclaredType;
    }

    /// <summary>
    /// Declares a compile-time callable contract. Function types do not create
    /// runtime values; <c>func</c> declarations remain the only function bodies.
    /// </summary>
    internal sealed class FunctionTypeDeclaration : Statement, INamedStatement
    {
        internal FunctionTypeDeclaration(
            MemberAccess access,
            Token name,
            IReadOnlyList<ParameterDeclaration> parameters,
            TypeReference returnType,
            bool isDeclare = false)
        {
            Access = access;
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Signature = new(parameters ?? Array.Empty<ParameterDeclaration>(), returnType);
            IsDeclare = isDeclare;
            IsStrong = Signature.IsStrong;
            for (var i = 0; i < Parameters.Count; i++) Parameters[i].Parent = this;
        }

        // A global function also has a value signature. Its parameter nodes still
        // belong to the original declaration and are validated there.
        internal FunctionTypeDeclaration(FunctionDeclaration function)
        {
            Name = function.Name;
            Signature = function.Signature;
            IsDeclare = true;
            IsStrong = Signature.IsStrong;
            Parent = function.Parent;
            Range = function.Range;
        }

        public MemberAccess Access { get; }
        public Token Name { get; }
        public CallableSignature Signature { get; }
        public IReadOnlyList<ParameterDeclaration> Parameters => Signature.Parameters;
        public TypeReference ReturnType => Signature.ReturnType;
        public bool IsDeclare { get; }
        public bool IsStrong { get; }
        // The parser excludes defaults and rest parameters on strong contracts.
        public bool CanSupplyContext => ReturnType != null;

        public override void Accept(IAstVisitor visitor)
        {
            visitor.AcceptFunctionTypeDeclaration(this);
        }
    }
}
