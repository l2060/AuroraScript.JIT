using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.GlobalDeclarations;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Tokens;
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
            _module.AnonymousTypes = null;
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
                    "A typed variable requires an initializer.", "AS2106");
            base.VisitVarDeclaration(node);
        }

        protected override void VisitTypedDocumentExpression(TypedDocumentExpression node)
        {
            // Resolve static names after linking, independent of local variables.
            var type = node.Type;
            if (type != null)
            {
                if (type.Name is "Int64" or "UInt64")
                    type = new TypeReference(new IdentifierToken { Value = type.Name == "Int64" ? "int64" : "uint64", Range = type.Token.Range });
                if (type.Declaration == null) ValidateReference(type);
                node.Contract = type;
            }

            if (node.Kind != TypedDocumentValueKind.Expression)
            {
                if (type?.Declaration is TypeDeclaration script)
                {
                    if (node.Value is not MapExpression map || node.IsComputed)
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, node,
                            $"TDoc script type '{type.DisplayName}' requires an object initializer.");
                    map.ConstructedType = type;
                    foreach (MapKeyValueExpression entry in map.Entries)
                    {
                        if (!script.TryGetField(entry.Key.Value, out var field)) continue;
                        var child = (TypedDocumentExpression)entry.Value;
                        if (child.Type != null || child.IsComputed) continue;
                        ApplyDocumentContext(child, field);
                    }
                }
                else if (node.Value is MapExpression obj && !node.IsComputed && node.TypeName is null or "Object")
                {
                    BindDocumentFields(obj);
                    return;
                }
                else if (TypeReferenceFacts.TryGetNativeObject(_hostExports, type, out var nativeType) &&
                    node.TypeName is not ("Array" or "Object" or "StringBuffer" or "Date" or "Path" or "Regex" or "HashMap") &&
                    !IsBuiltin(type) && (nativeType.ClrType.IsAbstract || !typeof(INativeTypedDocument).IsAssignableFrom(nativeType.ClrType)))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, node,
                        $"NativeType '{type.DisplayName}' does not support TDoc construction. Supply an expression that returns an instance.");
            }
            base.VisitTypedDocumentExpression(node);
        }

        private void ApplyDocumentContext(TypedDocumentExpression value, TypeFieldDeclaration field)
        {
            var target = field.Type;
            var name = target.Name;
            if (name is "int64" or "uint64")
            {
                // Preserve exact integer tokens until the target is known, even
                // when it comes from a named field in a different source file.
                var signed = name == "int64";
                if (!(signed ? TypedDocumentLiteralConstants.TryGetInt64(value.Value, out _)
                             : TypedDocumentLiteralConstants.TryGetUInt64(value.Value, out _)))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, value,
                        $"$.{field.Name.Value} requires an exact {name} integer.");
                value.Type = new TypeReference(new IdentifierToken
                    { Value = signed ? "Int64" : "UInt64", Range = target.Token.Range });
                return;
            }

            if (value.Value is ArrayLiteralExpression array && FlowValueTypeFacts.TryGetPackedArrayType(name, out _))
            {
                for (var i = 0; i < array.Elements.Count; i++)
                {
                    var item = array.Elements[i];
                    if (item is not TypedDocumentExpression { IsComputed: true } &&
                        TypedDocumentLiteralConstants.PackedElementError(name, item) is { } error)
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, item,
                            $"$.{field.Name.Value}[{i}]: {error}");
                }
                value.Type = target;
                return;
            }

            // Nested references are relative to the declaration's own module.
            // Its fields may not yet have been visited in this link pass.
            if (value.Value is MapExpression && field.Parent?.Parent is ModuleDeclaration scope &&
                scope.TryResolveType(target, out var nested))
            {
                value.Type = new TypeReference(target.Qualifier, target.Token) { Declaration = nested };
                return;
            }
            if (name is "StringBuffer" or "Date" or "Path" or "Regex" or "HashMap" ||
                TypeReferenceFacts.TryGetNativeObject(_hostExports, target, out var descriptor) &&
                typeof(INativeTypedDocument).IsAssignableFrom(descriptor.ClrType))
                value.Type = target;
        }

        private void BindDocumentFields(MapExpression map)
        {
            // Visit once before planning the anonymous layout. Re-linking a module
            // must not reuse its previous compilation's private descriptor.
            map.ConstructedType = null;
            base.VisitMapExpression(map);
            bool hasContract = false;
            foreach (MapKeyValueExpression entry in map.Entries)
                hasContract |= ((TypedDocumentExpression)entry.Value).Contract != null;
            if (!hasContract) return;

            var types = _module.AnonymousTypes ??= new List<TypeDeclaration>();
            var shape = TypeDeclaration.Anonymous(_module, map, $"<tdoc{types.Count}>", static field => field.Contract);
            types.Add(shape);
            map.ConstructedType = new TypeReference(shape.Name) { Declaration = shape };
        }

        protected override void VisitMapExpression(MapExpression node)
        {
            if (node.ConstructedType is { } type)
            {
                if (node.Parent is not TypedDocumentExpression { Kind: TypedDocumentValueKind.Literal })
                    ValidateReference(type);
                if (!TypeReferenceFacts.TryGetCustomType(_module, type, out var declaration))
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, node,
                        $"Only script object types support initializers. Found '{type.DisplayName}'.", "AS2105");
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in node.Entries)
                {
                    if (entry is not MapKeyValueExpression field)
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, node,
                            "A typed initializer cannot contain a spread.", "AS2104");
                    if (!names.Add(field.Key.Value))
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, field,
                            $"Duplicate initializer for '{field.Key.Value}'.", "AS2103");
                }
                foreach (var field in declaration.Fields)
                    if (!names.Contains(field.Name.Value))
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, node,
                            $"Missing initializer for '{type.DisplayName}.{field.Name.Value}'.", "AS2102");
            }
            base.VisitMapExpression(node);
        }

        protected override void VisitIsExpression(IsExpression node)
        {
            ValidateReference(node.TargetType);
            if (node.TargetType.Declaration is FunctionTypeDeclaration)
                throw new AuroraCompilationException(AuroraCompilationStage.Linking, node,
                    "Function signatures cannot be tested with 'is'.");
            if (node.Binding != null && node.Scope.Condition == null)
                throw new AuroraCompilationException(AuroraCompilationStage.Binding, node.Binding,
                    IsExpression.InvalidPosition, "AS2203");
            base.VisitIsExpression(node);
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
                    if (!MatchesParameters(member, owner.Constructor, owner.ConstructorParameterKinds.Length, out _))
                        throw MissingExport();
                }
                else if (member.Kind == AmbientMemberKind.Function)
                {
                    System.Reflection.MethodInfo match = null;
                    var bestCost = int.MaxValue;
                    var ambiguous = false;
                    if (member.IsStatic)
                    {
                        foreach (var (candidate, count) in _hostExports.DeclaredGlobals(owner.TypeName, name))
                            Consider(candidate, count);
                    }
                    else if (owner.TryGetMethod(name, out var first))
                    {
                        for (var candidate = first; candidate != null; candidate = candidate.NextOverload)
                            Consider(candidate.Method, candidate.ParameterKinds.Length);
                    }
                    if (match == null) throw MissingExport();
                    if (ambiguous)
                        throw new AuroraCompilationException(AuroraCompilationStage.Linking, member,
                            $"Ambiguous native export '{qualified}'. Specify the parameter types.");
                    ValidateNativeType(result, match.ReturnType);

                    void Consider(System.Reflection.MethodInfo candidate, int count)
                    {
                        if (!MatchesParameters(member, candidate, count, out var cost) || cost > bestCost) return;
                        ambiguous = cost == bestCost;
                        bestCost = cost;
                        match = candidate;
                    }
                }
                else if (member.IsStatic && member.Kind == AmbientMemberKind.Const &&
                    _hostExports.TryGetConstant(owner.TypeName, name, out var constant))
                {
                    ValidateNativeType(result, constant.FieldType);
                    if (member.HasConstantValue &&
                        !NativeLiteral.MatchesConstant(member.ConstantValue, NativeLiteral.FieldValue(constant)))
                        throw new AuroraCompilationException(AuroraCompilationStage.Linking, member,
                            $"Constant value for '{qualified}' does not match the native export.");
                }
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
                    $"No matching native export for '{qualified}' with the declared signature and access.");
            }
        }

        private bool MatchesParameters(AmbientMemberDeclaration member, System.Reflection.MethodBase method, int count, out int cost)
        {
            cost = 0;
            if (member.Parameters.Count != count) return false;
            var parameters = method.GetParameters();
            var offset = parameters.Length - count;
            for (var i = 0; i < count; i++)
            {
                var parameter = member.Parameters[i];
                var host = parameters[offset + i];
                var actual = HostExportCatalog.DeclarationParameterType(host.ParameterType, out var variadic);
                if (parameter.IsSpreadOperator != variadic) return false;
                if (!MatchesNativeType(parameter.DeclaredType, actual)) return false;
                // A generated dynamic slot must bind to the dynamic export even if a
                // typed sibling would also accept an unannotated declaration.
                if (parameter.DeclaredType == null && _hostExports.DeclarationType(actual) != null) cost++;
                if (parameter.Initializer != null && (!host.HasDefaultValue ||
                    NativeLiteral.Format(parameter.Initializer) != NativeLiteral.FormatDefault(host.DefaultValue))) return false;
            }
            return true;
        }

        private bool MatchesNativeType(TypeReference reference, Type actual)
        {
            if (reference == null) return true;
            if (NarrowIntegerInfo.For(reference.Name) is { } narrow) return narrow.ClrType == actual;
            if (NarrowIntegerInfo.For(actual) != null) return false;
            return TypeReferenceFacts.TryGetNativeObject(_hostExports, reference, out var native)
                ? native.ClrType == actual
                : reference.Name switch
                {
                    "Number" => actual == typeof(double) || actual == typeof(float),
                    "Array" => actual == typeof(ScriptArray),
                    "Object" => actual == typeof(ScriptObject),
                    _ when typeof(ScriptPackedArray).IsAssignableFrom(actual) =>
                        FlowValueTypeFacts.TryGetPackedArrayType(reference.Name, out var packed) &&
                        TypedRuntimeMetadata.PackedArray(packed).Items.DeclaringType == actual,
                    _ => FlowValueTypeFacts.IsCheckedTypeName(reference.Name) || TypeReferenceFacts.IsVoid(reference)
                        ? TypeReferenceFacts.GetFlowType(_module, reference) == ClrTypeCatalog.GetFlowType(actual)
                        : false
                };
        }

        private void ValidateNativeType(TypeReference reference, Type actual)
        {
            if (!MatchesNativeType(reference, actual))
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
                    $"Context '{node.Name.Value}' requires a registered host NativeType. Cannot use '{node.DeclaredType.DisplayName}'.");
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
