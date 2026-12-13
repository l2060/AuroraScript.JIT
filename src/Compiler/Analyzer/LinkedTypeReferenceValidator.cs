using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Core;
using AuroraScript.Runtime;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Analyzer
{
    internal sealed class LinkedTypeReferenceValidator : IAstVisitor
    {
        private readonly ModuleDeclaration _module;
        private readonly HostExportCatalog _hostExports;

        private LinkedTypeReferenceValidator(
            ModuleDeclaration module,
            HostExportCatalog hostExports)
        {
            _module = module ?? throw new ArgumentNullException(nameof(module));
            _hostExports = hostExports ?? throw new ArgumentNullException(nameof(hostExports));
        }

        public static void Validate(
            IReadOnlyList<ModuleDeclaration> modules,
            IReadOnlyList<Type> nativeTypes,
            RuntimeOptions runtimeOptions = null)
        {
            ArgumentNullException.ThrowIfNull(modules);
            var hostExports = new HostExportCatalog(
                nativeTypes ?? Array.Empty<Type>(),
                Array.Empty<NativePackageDefinition>(),
                runtimeOptions ?? RuntimeOptions.Default);
            for (var i = 0; i < modules.Count; i++)
            {
                new LinkedTypeReferenceValidator(modules[i], hostExports).Apply();
            }
        }

        private void Apply()
        {
            _module.Accept(this);
        }

        protected override void VisitFunction(FunctionDeclaration node)
        {
            if (!TypeReferenceFacts.IsVoid(node.ReturnType))
            {
                ValidateReference(node.ReturnType);
            }
            for (var i = 0; i < node.Parameters.Count; i++)
            {
                var parameter = node.Parameters[i];
                ValidateReference(parameter.DeclaredType);
                if (!node.IsNative && parameter.IsSpreadOperator && parameter.DeclaredType is { } restType &&
                    (restType.Qualifier != null || restType.Name != "Array"))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, parameter,
                        "A rest parameter collects an Array. Use Array or omit its type.");
            }
            base.VisitFunction(node);
        }

        protected override void VisitFunctionTypeDeclaration(
            FunctionTypeDeclaration node)
        {
            if (!TypeReferenceFacts.IsVoid(node.ReturnType))
            {
                ValidateReference(node.ReturnType);
            }
            for (var i = 0; i < node.Parameters.Count; i++)
            {
                ValidateReference(node.Parameters[i].DeclaredType);
            }
        }

        protected override void VisitVarDeclaration(VariableDeclaration node)
        {
            ValidateReference(node.DeclaredType);
            if (node.DeclaredType != null && node.Initializer == null && !node.IsDeclare &&
                node.Parent is not ForInStatement)
                throw new AuroraCompilationException(AuroraCompilationStage.Binding, node,
                    "A typed variable requires an initializer.");
            base.VisitVarDeclaration(node);
        }

        protected override void VisitCheckExpression(CheckExpression node)
        {
            ValidateReference(node.AssertedType);
            base.VisitCheckExpression(node);
        }

        protected override void VisitTypeFieldDeclaration(
            TypeFieldDeclaration node)
        {
            ValidateReference(node.Type);
            base.VisitTypeFieldDeclaration(node);
        }

        protected override void VisitContextDeclaration(ContextDeclaration node)
        {
            if (node.DeclaredType == null)
            {
                return;
            }

            if (!TypeReferenceFacts.TryGetNativeObject(
                _hostExports,
                node.DeclaredType,
                out _))
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Linking,
                    _module.Source.FullPath,
                    node.DeclaredType.Token,
                    $"Context '{node.Name.Value}' requires a host NativeType, not '{node.DeclaredType.DisplayName}'.");
            }

            base.VisitContextDeclaration(node);
        }

        private void ValidateReference(TypeReference reference)
        {
            if (reference == null) return;
            reference.Declaration = null;
            if (IsBuiltin(reference) ||
                TypeReferenceFacts.TryGetNativeObject(_hostExports, reference, out _) ||
                TypeReferenceFacts.TryGetClrType(_hostExports, reference, out _))
            {
                return;
            }

            if (_module.TryResolveFunctionType(reference, out var callable))
            {
                reference.Declaration = callable;
                return;
            }
            if (_module.TryResolveType(reference, out var shape))
            {
                reference.Declaration = shape;
                return;
            }
            throw new AuroraCompilationException(
                AuroraCompilationStage.Linking,
                _module.Source.FullPath,
                reference.Qualifier ?? reference.Token,
                $"Unknown or inaccessible type '{reference.DisplayName}'.");
        }

        private static bool IsBuiltin(TypeReference reference)
        {
            return reference.Qualifier == null &&
                FlowValueTypeFacts.IsCheckedTypeName(reference.Name);
        }

    }
}
