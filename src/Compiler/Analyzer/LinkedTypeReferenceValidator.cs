using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.GlobalDeclarations;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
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
            EngineOptions options,
            GlobalDeclarationIndex globals = null)
        {
            ArgumentNullException.ThrowIfNull(modules);
            var hostExports = HostExportCatalog.ForCompilation(options);
            if (globals != null)
            {
                foreach (var module in globals.Modules)
                {
                    module.SetAmbientFunctionTypes(globals.CallableTypes);
                    new LinkedTypeReferenceValidator(module, hostExports).Apply();
                }
            }
            for (var i = 0; i < modules.Count; i++)
            {
                modules[i].SetAmbientFunctionTypes(globals?.CallableTypes);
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
            if (node.Method == null) ValidateReference(node.Type);
            base.VisitTypeFieldDeclaration(node);
        }

        protected override void VisitAmbientDeclaration(AmbientDeclaration declaration)
        {
            // Unregistered declarations can describe dynamic host globals. They never
            // create a native type or authorize direct access to a CLR member.
            if (!_hostExports.TryGetNativeObject(declaration.Name.Value, out var owner)) return;
            foreach (var member in declaration.Members)
            {
                var name = member.Name.Value;
                var qualified = owner.TypeName + "." + name;
                var result = member.ReturnType;
                if (member.Kind == AmbientMemberKind.Constructor && owner.Constructor != null)
                {
                    ValidateParameters(member, owner.Constructor, owner.ConstructorParameterKinds.Length);
                }
                else if (member.Kind == AmbientMemberKind.Function)
                {
                    if (member.IsStatic && _hostExports.TryGetDeclaredGlobal(owner.TypeName, name, out var global, out var count))
                    {
                        ValidateParameters(member, global, count);
                        ValidateNativeType(result, global.ReturnType);
                    }
                    else if (!member.IsStatic && owner.TryGetMethod(name, out var method))
                    {
                        ValidateParameters(member, method.Method, method.ParameterKinds.Length);
                        ValidateNativeType(result, method.Method.ReturnType);
                    }
                    else throw MissingExport();
                }
                else if (member.IsStatic && member.Kind == AmbientMemberKind.Const &&
                    _hostExports.TryGetConstant(owner.TypeName, name, out var constant))
                    ValidateNativeType(result, constant.FieldType);
                else if (!member.IsStatic && member.Kind is AmbientMemberKind.Const or AmbientMemberKind.Var)
                {
                    if (owner.TryGetField(name, out var field))
                    {
                        if (field.IsReadOnly && member.Kind == AmbientMemberKind.Var) throw MissingExport();
                        ValidateNativeType(result, field.Field.FieldType);
                    }
                    else if (owner.TryGetGetter(name, out var getter))
                    {
                        ValidateNativeType(result, getter.Method.ReturnType);
                        if (member.Kind == AmbientMemberKind.Var)
                        {
                            if (!owner.TryGetSetter(name, out var setter)) throw MissingExport();
                            ValidateNativeType(result, setter.GetScriptParameterType(0));
                        }
                    }
                    else throw MissingExport();
                }
                else throw MissingExport();

                AuroraCompilationException MissingExport() => new(AuroraCompilationStage.Linking, member,
                    $"No matching native export for '{qualified}' with the declared kind and access.");
            }
        }

        private void ValidateParameters(AmbientMemberDeclaration member, System.Reflection.MethodBase method, int count)
        {
            if (member.Parameters.Count != count)
                throw new AuroraCompilationException(AuroraCompilationStage.Linking, member,
                    $"Native export '{member.Name.Value}' expects {count} parameters, found {member.Parameters.Count}.");
            var parameters = method.GetParameters();
            // The generated native ABI places implicit context and receiver arguments first.
            var offset = parameters.Length - count;
            for (var i = 0; i < count; i++)
            {
                var parameter = member.Parameters[i];
                var actual = parameters[offset + i].ParameterType;
                if (parameter.IsSpreadOperator != actual.IsArray)
                    throw new AuroraCompilationException(AuroraCompilationStage.Linking, parameter,
                        $"Rest parameter mismatch for native export '{member.Name.Value}'.");
                ValidateNativeType(parameter.DeclaredType, actual.IsArray ? actual.GetElementType() : actual);
            }
        }

        private void ValidateNativeType(TypeReference reference, Type actual)
        {
            if (reference == null) return;
            var matches = TypeReferenceFacts.TryGetNativeObject(_hostExports, reference, out var native)
                ? native.ClrType == actual
                : reference.Name switch
                {
                    "Array" => actual == typeof(ScriptArray),
                    "Object" => actual == typeof(ScriptObject),
                    _ when typeof(ScriptPackedArray).IsAssignableFrom(actual) =>
                        FlowValueTypeFacts.TryGetPackedArrayType(reference.Name, out var packed) &&
                        TypedRuntimeMetadata.PackedArray(packed).Items.DeclaringType == actual,
                    _ => FlowValueTypeFacts.IsCheckedTypeName(reference.Name) || TypeReferenceFacts.IsVoid(reference)
                        ? TypeReferenceFacts.GetFlowType(_module, reference) == ClrTypeCatalog.GetFlowType(actual)
                        : false
                };
            if (!matches)
                throw new AuroraCompilationException(AuroraCompilationStage.Linking, reference.Token,
                    $"Declared type '{reference.DisplayName}' does not match native export type '{actual.Name}'.");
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
