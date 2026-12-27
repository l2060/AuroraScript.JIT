using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace AuroraScript.Hosting.Generators
{
    public sealed partial class AuroraExportGenerator
    {
        private static NativeObjectModel? ParseNativeObject(
            GeneratorAttributeSyntaxContext context,
            System.Threading.CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.TargetSymbol is not INamedTypeSymbol typeSymbol)
            {
                return null;
            }

            var typeAttribute = context.Attributes.FirstOrDefault(
                attribute => attribute.AttributeClass?.ToDisplayString() == NativeTypeAttribute);
            if (typeAttribute == null)
            {
                return null;
            }

            return ParseNativeObject(typeSymbol, typeAttribute, context.SemanticModel.Compilation, cancellationToken);
        }

        // The standalone declaration tool also needs parameter names and documentation.
        // Keep symbols out of the incremental generator's cached models.
        private static NativeObjectModel ParseNativeObject(INamedTypeSymbol typeSymbol, AttributeData typeAttribute,
            Compilation compilation, System.Threading.CancellationToken cancellationToken,
            Dictionary<ExportModel, IMethodSymbol>? methods = null)
        {
            var scriptObjectBase = FindScriptObjectBase(typeSymbol);
            var receiverAttribute = typeSymbol.GetAttributes().FirstOrDefault(
                attribute => attribute.AttributeClass?.ToDisplayString() == NativeReceiverAttribute);
            // Existing engine objects own their typeof identity, storage and prototype behavior.
            var preservesRuntimeSurface = receiverAttribute == null && scriptObjectBase != null &&
                SymbolEqualityComparer.Default.Equals(typeSymbol.ContainingAssembly, scriptObjectBase.ContainingAssembly) &&
                typeSymbol.GetMembers("TypeOfValue").OfType<IPropertySymbol>().Any(static property => property.IsOverride);
            var diagnostics = new List<Diagnostic>();
            var plain = scriptObjectBase == null && receiverAttribute == null;
            if (typeSymbol.TypeKind != TypeKind.Class || typeSymbol.IsRecord || typeSymbol.IsStatic ||
                !plain && (typeSymbol.IsAbstract || !typeSymbol.IsSealed && !preservesRuntimeSurface))
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    plain ? "A plain NativeType must be a non-static class." :
                        $"Type '{typeSymbol.ToDisplayString()}' must be a sealed non-abstract class."));
            }
            if (plain && typeSymbol.DeclaredAccessibility != Accessibility.Public)
                diagnostics.Add(Diagnostic.Create(InvalidGlobal, GetLocation(typeSymbol), "A plain NativeType must be public."));
            if (!IsPartialClass(typeSymbol))
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    $"Type '{typeSymbol.ToDisplayString()}' must be partial to use NativeType."));
            }
            if (typeSymbol.ContainingType != null || typeSymbol.TypeParameters.Length != 0)
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    $"Type '{typeSymbol.ToDisplayString()}' must be a non-generic top-level class."));
            }
            if (typeSymbol.ContainingNamespace.IsGlobalNamespace)
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    $"Type '{typeSymbol.ToDisplayString()}' must be declared in a namespace."));
            }
            var receiverType = receiverAttribute?.ConstructorArguments.Length > 0
                ? receiverAttribute.ConstructorArguments[0].Value as ITypeSymbol : null;
            if (receiverAttribute != null && receiverType == null)
                diagnostics.Add(Diagnostic.Create(InvalidGlobal, GetLocation(typeSymbol),
                    "NativeReceiver must specify a CLR receiver type."));
            if (receiverType != null && receiverType.SpecialType is not (SpecialType.System_String or
                SpecialType.System_Boolean or SpecialType.System_Double or SpecialType.System_Int64 or SpecialType.System_UInt64))
                diagnostics.Add(Diagnostic.Create(InvalidGlobal, GetLocation(typeSymbol),
                    "NativeReceiver supports string, bool, double, long and ulong."));

            var typeName = typeAttribute.ConstructorArguments.Length > 0
                ? typeAttribute.ConstructorArguments[0].Value as string
                : null;
            if (string.IsNullOrWhiteSpace(typeName))
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    "NativeType requires a non-empty type name."));
                typeName = typeSymbol.Name;
            }

            var packageAttribute = typeSymbol.GetAttributes().FirstOrDefault(
                attribute => attribute.AttributeClass?.ToDisplayString() == NativePackageAttribute);
            var isPackage = packageAttribute != null;
            var extensible = IsExtensible(typeSymbol);
            if (isPackage && (plain || extensible))
                diagnostics.Add(Diagnostic.Create(InvalidGlobal, GetLocation(typeSymbol),
                    "NativePackage requires a ScriptObject class without IDynamicExtensible."));
            else if (!plain && extensible)
                diagnostics.Add(Diagnostic.Create(RedundantExtension, GetLocation(typeSymbol)));
            var packageImportPath = packageAttribute?.ConstructorArguments.Length > 0
                ? packageAttribute.ConstructorArguments[0].Value as string
                : null;
            if (isPackage && string.IsNullOrWhiteSpace(packageImportPath))
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    "NativePackage requires a non-empty import path."));
            }
            if (isPackage && receiverType != null)
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    "Native packages cannot declare NativeReceiver."));
            }
            if (isPackage && IsReservedInfrastructureName(typeName!))
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidGlobal,
                    GetLocation(typeSymbol),
                    $"Native package type name '{typeName}' conflicts with an engine infrastructure Type."));
            }

            var exports = new List<ExportModel>();
            var fields = new List<InstanceFieldModel>();
            var staticExports = new List<ExportModel>();
            var staticConstants = new List<ConstantModel>();
            var exportedNames = new HashSet<string>(StringComparer.Ordinal);
            var staticExportedNames = new HashSet<string>(StringComparer.Ordinal);
            var adapterNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in typeSymbol.GetMembers())
            {
                var exportAttributes = member.GetAttributes();
                var regularExportAttribute = exportAttributes
                    .FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == ExportAttribute);
                var receiverExportAttribute = exportAttributes
                    .FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == ReceiverExportAttribute);
                var exportAttribute = receiverExportAttribute ?? regularExportAttribute;
                if (exportAttribute == null || member is IMethodSymbol { MethodKind: MethodKind.Constructor })
                {
                    continue;
                }
                if (plain && member.IsStatic && exportAttribute.NamedArguments.Any(p => p.Key == "Writable" && p.Value.Value is true))
                {
                    diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                        "Plain NativeType static exports do not support Writable."));
                    continue;
                }
                if (regularExportAttribute != null && receiverExportAttribute != null)
                {
                    diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                        "A member cannot use both Export and ReceiverExport."));
                    continue;
                }
                var isReceiverExport = receiverExportAttribute != null;
                if (isReceiverExport && receiverType == null)
                {
                    diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                        "ReceiverExport requires NativeReceiver."));
                    continue;
                }
                if (isReceiverExport && !member.IsStatic)
                {
                    diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                        "ReceiverExport requires a static CLR Core method."));
                    continue;
                }
                if (receiverType != null)
                {
                    if (!isReceiverExport)
                    {
                        if (member is IFieldSymbol { IsStatic: true } staticField)
                        {
                            var constant = ParseConstant(staticField, exportAttribute);
                            if (constant == null || exportAttribute.NamedArguments.Any(
                                pair => pair.Key is "DynamicAdapter" or "IsGetter" or "IsSetter"))
                            {
                                diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                                    "Static value-type constants require a public static readonly or const field of a supported numeric, Boolean or string type."));
                                continue;
                            }
                            if (!staticExportedNames.Add(constant.ScriptName))
                                diagnostics.Add(Diagnostic.Create(DuplicateExport, GetLocation(member), typeName, constant.ScriptName));
                            else staticConstants.Add(constant);
                            continue;
                        }
                        var staticExport = member is IMethodSymbol { IsStatic: true } staticCore
                            ? ParseExport(typeSymbol, staticCore, exportAttribute, adapterPrefix: "__Static_") : null;
                        if (staticExport == null || !staticExport.CanDirectCall || staticExport.TakesThisObject ||
                            !ConfigureValueReceiverExport(typeSymbol, staticExport, exportAttribute) ||
                            staticExport.IsGetter || staticExport.IsSetter)
                        {
                            diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                                "Static value-type exports require a public static Core and a compatible dynamic adapter."));
                            continue;
                        }
                        if (!staticExportedNames.Add(staticExport.ScriptName) ||
                            staticExport.DynamicAdapter == null && (!adapterNames.Add(staticExport.AdapterMethodName) ||
                                typeSymbol.GetMembers(staticExport.AdapterMethodName).Length != 0))
                            diagnostics.Add(Diagnostic.Create(DuplicateExport, GetLocation(member), typeName, staticExport.ScriptName));
                        else
                        {
                            staticExports.Add(staticExport);
                            methods?.Add(staticExport, (IMethodSymbol)member);
                        }
                        continue;
                    }
                    if (!member.IsStatic)
                    {
                        diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                            "Native receiver members require ReceiverExport on a static CLR Core method."));
                        continue;
                    }
                    var export = member is IMethodSymbol valueMethod
                        ? ParseExport(typeSymbol, valueMethod, exportAttribute, adapterPrefix: "__Value_", receiverType: receiverType)
                        : null;
                    if (export == null || !export.CanDirectCall ||
                        export.Parameters.Any(parameter => parameter.IsOptional) ||
                        !ConfigureValueReceiverExport(typeSymbol, export, exportAttribute) ||
                        export.DynamicAdapter == null && export.ReceiverType != receiverType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                    {
                        diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                            $"Value-receiver export '{member.ToDisplayString()}' requires a public static Core method, exact arity, and a compatible DynamicAdapter when specified."));
                        continue;
                    }
                    if (exports.Any(existing => existing.ScriptName == export.ScriptName &&
                        (existing.DynamicAdapter == null || export.DynamicAdapter == null ||
                            existing.DynamicAdapter != export.DynamicAdapter || existing.IsGetter || existing.IsGetter != export.IsGetter ||
                            existing.Writable != export.Writable || existing.Enumerable != export.Enumerable ||
                            existing.ReceiverType == export.ReceiverType &&
                            existing.Parameters.Select(parameter => parameter.Kind).SequenceEqual(export.Parameters.Select(parameter => parameter.Kind)))))
                    {
                        diagnostics.Add(Diagnostic.Create(DuplicateExport, GetLocation(member), typeName, export.ScriptName));
                        continue;
                    }
                    if (export.DynamicAdapter == null &&
                        (!adapterNames.Add(export.AdapterMethodName) || typeSymbol.GetMembers(export.AdapterMethodName).Length != 0))
                    {
                        diagnostics.Add(Diagnostic.Create(DuplicateExport, GetLocation(member), typeName, export.ScriptName));
                        continue;
                    }
                    exports.Add(export);
                    methods?.Add(export, (IMethodSymbol)member);
                    continue;
                }

                if (member is IMethodSymbol methodSymbol &&
                    methodSymbol.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet &&
                    !methodSymbol.IsStatic &&
                    !methodSymbol.IsImplicitlyDeclared)
                {
                    if (methodSymbol.Parameters.Any(IsThisObjectParameter))
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidExport,
                            GetLocation(member),
                            $"Instance export '{member.ToDisplayString()}' cannot declare a thisObject parameter."));
                        continue;
                    }

                    var isGetter = exportAttribute.NamedArguments.Any(
                        pair => pair.Key == "IsGetter" && pair.Value.Value is true);
                    var isSetter = exportAttribute.NamedArguments.Any(
                        pair => pair.Key == "IsSetter" && pair.Value.Value is true);
                    if (methodSymbol.MethodKind == MethodKind.PropertyGet && (!isGetter || isSetter))
                    {
                        diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                            "An exported CLR property getter requires IsGetter = true."));
                        continue;
                    }
                    var export = ParseExport(
                        typeSymbol,
                        methodSymbol,
                        exportAttribute,
                        adapterPrefix: isGetter ? "__Get_" : isSetter ? "__Set_" : "",
                        exactSetter: plain && isSetter);
                    if (export != null && ConfigureNativeAccessorExport(export, isGetter, isSetter) &&
                        ConfigureObjectDynamicAdapter(typeSymbol, export, exportAttribute, allowGetter: preservesRuntimeSurface))
                    {
                        if (plain && (!export.CanDirectCall || export.Writable || export.DynamicAdapter != null))
                        {
                            diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(member),
                                "Plain NativeType instance exports must be public and cannot use Writable or a ScriptObject DynamicAdapter."));
                            continue;
                        }
                        if (plain && InheritsExport(methodSymbol, export, diagnostics)) continue;
                        var sameName = exports.Where(candidate =>
                            candidate.ScriptName == export.ScriptName).ToList();
                        var canPair = sameName.Count == 1 &&
                            (sameName[0].IsGetter && export.IsSetter ||
                                sameName[0].IsSetter && export.IsGetter) &&
                            sameName[0].Writable == export.Writable &&
                            sameName[0].Enumerable == export.Enumerable;
                        var canOverload = !export.IsGetter && !export.IsSetter &&
                            export.DynamicAdapter != null && sameName.Count != 0 &&
                            sameName.All(candidate =>
                                !candidate.IsGetter && !candidate.IsSetter &&
                                candidate.DynamicAdapter == export.DynamicAdapter &&
                                candidate.Writable == export.Writable &&
                                candidate.Enumerable == export.Enumerable &&
                                !candidate.Parameters.Select(parameter => parameter.Kind)
                                    .SequenceEqual(export.Parameters.Select(parameter => parameter.Kind)));
                        if ((exportedNames.Add(export.ScriptName) || canPair || canOverload) &&
                            (export.DynamicAdapter != null || adapterNames.Add(export.AdapterMethodName)) &&
                            !fields.Any(field => field.ScriptName == export.ScriptName))
                        {
                            exports.Add(export);
                            methods?.Add(export, methodSymbol);
                        }
                        else
                        {
                            diagnostics.Add(Diagnostic.Create(
                                DuplicateExport,
                                GetLocation(member),
                                typeName,
                                export.ScriptName));
                        }
                    }
                    else
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidExport,
                            GetLocation(member),
                            $"Method '{member.ToDisplayString()}' has an unsupported Aurora export signature."));
                    }
                }
                else if (member is IFieldSymbol fieldSymbol &&
                    !fieldSymbol.IsStatic &&
                    !fieldSymbol.IsConst &&
                    !fieldSymbol.IsImplicitlyDeclared)
                {
                    var field = ParseInstanceField(fieldSymbol, exportAttribute);
                    if (field != null && !exportAttribute.NamedArguments.Any(
                        pair => pair.Key is "IsGetter" or "IsSetter" or "DynamicAdapter"))
                    {
                        if (exportedNames.Add(field.ScriptName))
                        {
                            fields.Add(field);
                        }
                        else
                        {
                            diagnostics.Add(Diagnostic.Create(
                                DuplicateExport,
                                GetLocation(member),
                                typeName,
                                field.ScriptName));
                        }
                    }
                    else
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidExport,
                            GetLocation(member),
                            $"Field '{member.ToDisplayString()}' must be a public instance field of a supported scalar or NativeType."));
                    }
                }
                else if (member is IMethodSymbol staticMethodSymbol &&
                    staticMethodSymbol.MethodKind == MethodKind.Ordinary &&
                    staticMethodSymbol.IsStatic &&
                    !staticMethodSymbol.IsImplicitlyDeclared)
                {
                    var export = ParseExport(
                        typeSymbol,
                        staticMethodSymbol,
                        exportAttribute,
                        adapterPrefix: "__Static_");
                    if (export != null && !exportAttribute.NamedArguments.Any(
                        pair => pair.Key is "IsGetter" or "IsSetter") &&
                        ConfigureObjectDynamicAdapter(typeSymbol, export, exportAttribute))
                    {
                        var sameName = staticExports.Where(candidate =>
                            candidate.ScriptName == export.ScriptName).ToList();
                        var canOverload = export.DynamicAdapter != null && sameName.Count != 0 &&
                            sameName.All(candidate =>
                                candidate.DynamicAdapter == export.DynamicAdapter &&
                                candidate.Writable == export.Writable &&
                                candidate.Enumerable == export.Enumerable &&
                                !candidate.Parameters.Select(parameter => parameter.Kind)
                                    .SequenceEqual(export.Parameters.Select(parameter => parameter.Kind)));
                        if ((staticExportedNames.Add(export.ScriptName) || canOverload) &&
                            (export.DynamicAdapter != null || adapterNames.Add(export.AdapterMethodName)))
                        {
                            staticExports.Add(export);
                            methods?.Add(export, staticMethodSymbol);
                        }
                        else
                        {
                            diagnostics.Add(Diagnostic.Create(
                                DuplicateExport,
                                GetLocation(member),
                                typeName,
                                export.ScriptName));
                        }
                    }
                    else
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidExport,
                            GetLocation(member),
                            $"Method '{member.ToDisplayString()}' has an unsupported Aurora export signature."));
                    }
                }
                else if (member is IFieldSymbol staticFieldSymbol &&
                    staticFieldSymbol.IsStatic &&
                    !staticFieldSymbol.IsImplicitlyDeclared)
                {
                    var constant = ParseConstant(staticFieldSymbol, exportAttribute);
                    if (constant != null)
                    {
                        if (staticExportedNames.Add(constant.ScriptName))
                        {
                            staticConstants.Add(constant);
                        }
                        else
                        {
                            diagnostics.Add(Diagnostic.Create(
                                DuplicateExport,
                                GetLocation(member),
                                typeName,
                                constant.ScriptName));
                        }
                    }
                    else
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidExport,
                            GetLocation(member),
                            $"Field '{member.ToDisplayString()}' must be public static readonly or const with a supported scalar or NativeType."));
                    }
                }
                else
                {
                    diagnostics.Add(Diagnostic.Create(
                        InvalidExport,
                        GetLocation(member),
                        $"Member '{member.ToDisplayString()}' must be an instance method, instance field, static method, or static readonly field."));
                }
            }

            var constructor = SelectConstructor(typeSymbol, diagnostics, typeName!);
            if (preservesRuntimeSurface && (isPackage || fields.Count != 0))
                diagnostics.Add(Diagnostic.Create(InvalidGlobal, GetLocation(typeSymbol),
                    "Existing engine objects retain their native storage and support prototype members, not generated fields or package registration."));
            if (preservesRuntimeSurface && exports.Any(setter => setter.IsSetter &&
                !exports.Any(getter => getter.IsGetter && getter.ScriptName == setter.ScriptName)))
                diagnostics.Add(Diagnostic.Create(InvalidGlobal, GetLocation(typeSymbol),
                    "An engine object's prototype setter requires a matching exported getter."));
            var requiresNativePrototype = receiverType == null && scriptObjectBase != null &&
                exports.Any(static export => !export.IsGetter && !export.IsSetter);
            if (requiresNativePrototype && !preservesRuntimeSurface)
            {
                foreach (var candidate in typeSymbol.InstanceConstructors.Where(static candidate =>
                    !candidate.IsImplicitlyDeclared && !candidate.IsStatic))
                {
                    if (!UsesGeneratedNativePrototype(candidate, cancellationToken))
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidGlobal,
                            GetLocation(candidate),
                            $"Constructor '{candidate.ToDisplayString()}' must explicitly call base(NativePrototype)."));
                    }
                }
            }
            var factoryName = receiverAttribute?.NamedArguments.FirstOrDefault(pair => pair.Key == "Constructor").Value.Value as string;
            ExportModel? factory = null;
            if (factoryName != null)
            {
                factory = staticExports.FirstOrDefault(export => export.CoreMethodName == factoryName);
                var factoryMethod = typeSymbol.GetMembers(factoryName).OfType<IMethodSymbol>()
                    .FirstOrDefault(method => method.IsStatic && method.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == ExportAttribute));
                if (receiverType == null || factory == null || factoryMethod == null ||
                    !SymbolEqualityComparer.Default.Equals(factoryMethod.ReturnType, receiverType))
                    diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(typeSymbol),
                        "NativeReceiver.Constructor must name an exported static Core returning the receiver type."));
            }
            if (receiverType != null && constructor != null)
                diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(typeSymbol),
                    "Value-receiver types cannot export a constructor."));
            if (plain && constructor?.DynamicAdapter != null)
                diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(typeSymbol),
                    "A plain NativeType constructor cannot use a ScriptObject DynamicAdapter."));
            if (plain && typeSymbol.IsAbstract && constructor != null)
                diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(typeSymbol),
                    "An abstract NativeType cannot export a constructor."));
            var hasUserConstructor = typeSymbol.InstanceConstructors.Any(
                static candidate => !candidate.IsImplicitlyDeclared);
            var generateConstructor = scriptObjectBase != null && !hasUserConstructor;
            if (isPackage)
            {
                generateConstructor = false;
                if (constructor != null || fields.Count != 0 || exports.Count != 0)
                {
                    diagnostics.Add(Diagnostic.Create(
                        InvalidGlobal,
                        GetLocation(typeSymbol),
                        "Native packages cannot export constructors, instance fields, or instance methods."));
                }
            }
            var generateTypedDocumentFactory = !typeSymbol.IsAbstract && ImplementsTypedDocument(typeSymbol) &&
                !HasCreateTypedDocumentFactory(typeSymbol) &&
                !HasParameterlessConstructor(typeSymbol) &&
                !generateConstructor;

            exports.Sort(static (left, right) =>
                string.Compare(left.ScriptName, right.ScriptName, StringComparison.Ordinal));
            fields.Sort(static (left, right) =>
                string.Compare(left.ScriptName, right.ScriptName, StringComparison.Ordinal));
            staticExports.Sort(static (left, right) =>
                string.Compare(left.ScriptName, right.ScriptName, StringComparison.Ordinal));
            staticConstants.Sort(static (left, right) =>
                string.Compare(left.ScriptName, right.ScriptName, StringComparison.Ordinal));

            return new NativeObjectModel(
                typeSymbol.ContainingNamespace.ToDisplayString(),
                typeSymbol.Name,
                typeSymbol.ToDisplayString(),
                typeSymbol.DeclaredAccessibility == Accessibility.Public,
                GetConstructorAccessibility(typeSymbol),
                generateConstructor,
                generateTypedDocumentFactory,
                typeName!,
                ResolveOverrideAccessibility(scriptObjectBase, compilation),
                exports,
                fields,
                staticExports,
                staticConstants,
                constructor,
                receiverType == null && !isPackage,
                diagnostics,
                receiverType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                factory,
                isPackage,
                preservesRuntimeSurface,
                plain,
                plain && extensible && !HasExtensibleNativeBase(typeSymbol));
        }

        private static bool IsExtensible(INamedTypeSymbol type) =>
            type.AllInterfaces.Any(i => IsType(i, "AuroraScript.Hosting.IDynamicExtensible"));

        private static bool HasExtensibleNativeBase(INamedTypeSymbol type)
        {
            for (var parent = type.BaseType; parent != null; parent = parent.BaseType)
                if (IsPlainNative(parent) && IsExtensible(parent)) return true;
            return false;
        }

        // One base declaration owns the adapter and its argument contract. A virtual
        // call on that declaration already dispatches to the most derived override.
        private static bool InheritsExport(IMethodSymbol method, ExportModel export, List<Diagnostic> diagnostics)
        {
            for (var parent = method.OverriddenMethod; parent != null; parent = parent.OverriddenMethod)
            {
                if (!IsPlainNative(parent.ContainingType)) continue;
                var attribute = parent.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ExportAttribute);
                if (attribute == null) continue;
                var inherited = ParseExport(parent.ContainingType, parent, attribute, exactSetter: export.IsSetter);
                if (inherited == null || inherited.ScriptName != export.ScriptName ||
                    inherited.Enumerable != export.Enumerable || inherited.EffectiveFailure != export.EffectiveFailure ||
                    !SymbolEqualityComparer.Default.Equals(method.ReturnType, parent.ReturnType) ||
                    export.IsGetter != attribute.NamedArguments.Any(p => p.Key == "IsGetter" && p.Value.Value is true) ||
                    export.IsSetter != attribute.NamedArguments.Any(p => p.Key == "IsSetter" && p.Value.Value is true) ||
                    !inherited.Parameters.Select(p => (p.Coercion, p.DefaultLiteral)).SequenceEqual(
                        export.Parameters.Select(p => (p.Coercion, p.DefaultLiteral))))
                    diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(method),
                        $"Override '{method}' must preserve the export contract of '{parent}'."));
                return true;
            }
            return false;
        }

        private static bool ImplementsTypedDocument(INamedTypeSymbol typeSymbol)
        {
            return typeSymbol.AllInterfaces.Any(
                iface => iface.ToDisplayString() == TypedDocumentInterface);
        }

        private static bool HasCreateTypedDocumentFactory(INamedTypeSymbol typeSymbol)
        {
            return typeSymbol.GetMembers("CreateTypedDocument")
                .OfType<IMethodSymbol>()
                .Any(method =>
                    method.IsStatic &&
                    method.Parameters.Length == 0 &&
                    method.DeclaredAccessibility == Accessibility.Public);
        }

        private static bool HasParameterlessConstructor(INamedTypeSymbol typeSymbol)
        {
            return typeSymbol.InstanceConstructors.Any(
                constructor => constructor.Parameters.Length == 0 && !constructor.IsStatic);
        }

        private static InstanceFieldModel? ParseInstanceField(
            IFieldSymbol fieldSymbol,
            AttributeData exportAttribute)
        {
            if (fieldSymbol.DeclaredAccessibility != Accessibility.Public)
            {
                return null;
            }
            if (fieldSymbol.IsReadOnly && exportAttribute.NamedArguments.Any(
                    pair => pair.Key == "Writable" && pair.Value.Value is true))
            {
                return null;
            }

            var kind = ResolveParameterKind(fieldSymbol.Type);
            if (kind == ParameterKind.Object && !IsNativeReference(fieldSymbol.Type)) return null;
            if (kind is ParameterKind.Unsupported or
                ParameterKind.Datum or
                ParameterKind.NumberParams or
                ParameterKind.DatumParams)
            {
                return null;
            }

            var scriptName = exportAttribute.ConstructorArguments.Length > 0
                ? exportAttribute.ConstructorArguments[0].Value as string
                : null;
            if (string.IsNullOrWhiteSpace(scriptName))
            {
                scriptName = InferScriptName(fieldSymbol.Name);
            }

            return new InstanceFieldModel(
                scriptName!,
                fieldSymbol.Name,
                fieldSymbol.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                kind,
                fieldSymbol.IsReadOnly || exportAttribute.NamedArguments.Any(
                    pair => pair.Key == "Writable" && pair.Value.Value is false),
                !exportAttribute.NamedArguments.Any(pair => pair.Key == "Enumerable") ||
                    exportAttribute.NamedArguments.Any(pair => pair.Key == "Enumerable" && pair.Value.Value is true));
        }

        private static ConstructorModel? SelectConstructor(
            INamedTypeSymbol typeSymbol,
            List<Diagnostic> diagnostics,
            string typeName)
        {
            var marked = typeSymbol.InstanceConstructors
                .Where(constructor => constructor.GetAttributes().Any(
                    attribute => attribute.AttributeClass?.ToDisplayString() == ExportAttribute))
                .ToList();
            if (marked.Count > 1)
            {
                diagnostics.Add(Diagnostic.Create(
                    DuplicateExport,
                    GetLocation(typeSymbol),
                    typeName,
                    "constructor"));
                return null;
            }

            if (marked.Count == 0)
            {
                return null;
            }
            var selected = marked[0];
            var exportAttribute = selected.GetAttributes().First(
                attribute => attribute.AttributeClass?.ToDisplayString() == ExportAttribute);
            if (exportAttribute.NamedArguments.Any(pair =>
                    pair.Key is "IsGetter" or "IsSetter" or "Writable" or "Enumerable"))
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidExport,
                    GetLocation(selected),
                    "Export member options are not valid on a constructor."));
                return null;
            }
            var adapterArgument = exportAttribute.NamedArguments.FirstOrDefault(pair => pair.Key == "DynamicAdapter");
            if (adapterArgument.Key != null)
            {
                var adapter = adapterArgument.Value.Value as string;
                if (string.IsNullOrWhiteSpace(adapter) || !typeSymbol.GetMembers(adapter!).OfType<IMethodSymbol>()
                    .Any(IsCompatibleObjectDynamicAdapter))
                {
                    diagnostics.Add(Diagnostic.Create(InvalidExport, GetLocation(selected),
                        "Constructor DynamicAdapter must name a compatible static Datum adapter."));
                    return null;
                }
                return new ConstructorModel(Array.Empty<ParameterModel>(), adapter);
            }
            if (selected.DeclaredAccessibility != Accessibility.Public)
            {
                diagnostics.Add(Diagnostic.Create(
                    InvalidExport,
                    GetLocation(selected),
                    $"Constructor '{selected.ToDisplayString()}' must be public for native direct calls."));
                return null;
            }

            var parameters = new List<ParameterModel>();
            for (var index = 0; index < selected.Parameters.Length; index++)
            {
                var parameter = selected.Parameters[index];
                if (parameter.RefKind != RefKind.None ||
                    IsScriptContext(parameter.Type) ||
                    IsThisObjectParameter(parameter))
                {
                    diagnostics.Add(Diagnostic.Create(
                        InvalidExport,
                        GetLocation(selected),
                        $"Constructor '{selected.ToDisplayString()}' has an unsupported NativeType signature."));
                    return null;
                }

                var kind = ResolveParameterKind(parameter);
                if (kind == ParameterKind.Unsupported)
                {
                    diagnostics.Add(Diagnostic.Create(
                        InvalidExport,
                        GetLocation(selected),
                        $"Constructor '{selected.ToDisplayString()}' has an unsupported NativeType signature."));
                    return null;
                }

                string? defaultLiteral = null;
                if (parameter.HasExplicitDefaultValue)
                {
                    defaultLiteral = FormatDefaultLiteral(parameter);
                    if (defaultLiteral == null)
                    {
                        diagnostics.Add(Diagnostic.Create(
                            InvalidExport,
                            GetLocation(selected),
                            $"Constructor '{selected.ToDisplayString()}' has an unsupported default value."));
                        return null;
                    }
                }

                parameters.Add(new ParameterModel(
                    index,
                    $"arg{index}",
                    kind,
                    ParseCoercion(parameter),
                    defaultLiteral,
                    parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    IsNativeReference(parameter.Type)));
            }

            return new ConstructorModel(parameters);
        }

        private static INamedTypeSymbol? FindScriptObjectBase(INamedTypeSymbol typeSymbol)
        {
            for (var current = typeSymbol.BaseType; current != null; current = current.BaseType)
            {
                if (string.Equals(
                        current.ToDisplayString(),
                        "AuroraScript.Runtime.Types.ScriptObject",
                        StringComparison.Ordinal))
                {
                    return current;
                }
            }

            return null;
        }

        /// <summary>
        /// C# forces an override of a <c>protected internal</c> member to be declared
        /// <c>protected</c> unless the declaring assembly grants internal access.
        /// </summary>
        private static string ResolveOverrideAccessibility(
            INamedTypeSymbol? scriptObjectBase,
            Compilation compilation)
        {
            var runtimeAssembly = scriptObjectBase?.ContainingAssembly;
            if (runtimeAssembly == null ||
                SymbolEqualityComparer.Default.Equals(runtimeAssembly, compilation.Assembly) ||
                runtimeAssembly.GivesAccessTo(compilation.Assembly))
            {
                return "protected internal";
            }

            return "protected";
        }

        private static bool ConfigureValueReceiverExport(INamedTypeSymbol type, ExportModel export, AttributeData attribute)
        {
            export.DynamicAdapter = attribute.NamedArguments.FirstOrDefault(pair => pair.Key == "DynamicAdapter").Value.Value as string;
            export.IsGetter = attribute.NamedArguments.Any(pair => pair.Key == "IsGetter" && pair.Value.Value is true);
            export.IsSetter = attribute.NamedArguments.Any(pair => pair.Key == "IsSetter" && pair.Value.Value is true);
            export.Writable = attribute.NamedArguments.Any(pair => pair.Key == "Writable" && pair.Value.Value is true);
            export.Enumerable = attribute.NamedArguments.Any(pair => pair.Key == "Enumerable" && pair.Value.Value is true);
            if (export.IsSetter || export.IsGetter && export.Writable ||
                export.IsGetter && (export.Parameters.Count != 0 || export.TakesContext || export.ReturnKind == ReturnKind.Void))
                return false;
            if (export.DynamicAdapter == null) return true;
            if (string.IsNullOrWhiteSpace(export.DynamicAdapter)) return false;
            foreach (var adapter in type.GetMembers(export.DynamicAdapter!).OfType<IMethodSymbol>())
            {
                var parameters = adapter.Parameters;
                if (!adapter.IsStatic || !adapter.ReturnsVoid || adapter.TypeParameters.Length != 0 ||
                    parameters.Length != (export.IsGetter ? 2 : 4)) continue;
                var receiver = export.IsGetter ? 0 : 1;
                if (!IsType(parameters[receiver].Type, "AuroraScript.Runtime.Types.ScriptObject") ||
                    parameters[receiver].RefKind != RefKind.None ||
                    parameters[parameters.Length - 1].RefKind != RefKind.Ref ||
                    !IsType(parameters[parameters.Length - 1].Type, "AuroraScript.Runtime.ScriptDatum")) continue;
                if (!export.IsGetter && (!IsScriptContext(parameters[0].Type) ||
                    parameters[0].RefKind != RefKind.None || parameters[2].RefKind != RefKind.None ||
                    !IsType(parameters[2].Type, "System.Span<AuroraScript.Runtime.ScriptDatum>"))) continue;
                return true;
            }
            return false;
        }

        private static bool UsesGeneratedNativePrototype(
            IMethodSymbol constructor,
            System.Threading.CancellationToken cancellationToken)
        {
            foreach (var syntaxReference in constructor.DeclaringSyntaxReferences)
            {
                if (syntaxReference.GetSyntax(cancellationToken) is not ConstructorDeclarationSyntax declaration ||
                    declaration.Initializer == null ||
                    declaration.Initializer.ThisOrBaseKeyword.ValueText != "base")
                {
                    continue;
                }

                var arguments = declaration.Initializer.ArgumentList.Arguments;
                if (arguments.Count == 1 &&
                    arguments[0].Expression is IdentifierNameSyntax identifier &&
                    identifier.Identifier.ValueText == "NativePrototype")
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ConfigureNativeAccessorExport(
            ExportModel export,
            bool isGetter,
            bool isSetter)
        {
            export.IsGetter = isGetter;
            export.IsSetter = isSetter;
            if ((isGetter || isSetter) && export.Writable)
            {
                return false;
            }
            if (isGetter == isSetter)
            {
                return !isGetter;
            }
            if (export.TakesContext || export.TakesThisObject)
            {
                return false;
            }
            return isGetter
                ? export.Parameters.Count == 0 && export.ReturnKind != ReturnKind.Void
                : export.Parameters.Count == 1 && !export.Parameters[0].IsOptional &&
                    export.Parameters[0].Kind is not (ParameterKind.NumberParams or ParameterKind.DatumParams) &&
                    export.ReturnKind == ReturnKind.Void;
        }

        private static bool ConfigureObjectDynamicAdapter(
            INamedTypeSymbol type,
            ExportModel export,
            AttributeData attribute,
            bool allowGetter = false)
        {
            export.DynamicAdapter = attribute.NamedArguments
                .FirstOrDefault(pair => pair.Key == "DynamicAdapter").Value.Value as string;
            if (export.DynamicAdapter == null)
            {
                return true;
            }
            if (export.IsGetter && !allowGetter || string.IsNullOrWhiteSpace(export.DynamicAdapter))
            {
                return false;
            }
            foreach (var adapter in type.GetMembers(export.DynamicAdapter).OfType<IMethodSymbol>())
            {
                if (IsCompatibleObjectDynamicAdapter(adapter)) return true;
            }
            return false;
        }

        private static bool IsCompatibleObjectDynamicAdapter(IMethodSymbol adapter)
        {
            var parameters = adapter.Parameters;
            return adapter.IsStatic && adapter.ReturnsVoid && adapter.TypeParameters.Length == 0 &&
                    parameters.Length == 4 && IsScriptContext(parameters[0].Type) &&
                    parameters[0].RefKind == RefKind.None &&
                    IsType(parameters[1].Type, "AuroraScript.Runtime.Types.ScriptObject") &&
                    parameters[1].RefKind == RefKind.None &&
                    IsType(parameters[2].Type, "System.Span<AuroraScript.Runtime.ScriptDatum>") &&
                    parameters[2].RefKind == RefKind.None &&
                    IsType(parameters[3].Type, "AuroraScript.Runtime.ScriptDatum") &&
                    parameters[3].RefKind == RefKind.Ref;
        }

        private static void ExecuteNativeObjects(
            SourceProductionContext context,
            ImmutableArray<NativeObjectModel?> models)
        {
            var typeNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models)
            {
                if (model == null)
                {
                    continue;
                }
                foreach (var diagnostic in model.Diagnostics)
                {
                    context.ReportDiagnostic(diagnostic);
                }
                if (model.Diagnostics.Any(static diagnostic =>
                        diagnostic.Severity == DiagnosticSeverity.Error))
                {
                    continue;
                }
                if (!typeNames.Add(model.TypeName))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidGlobal,
                        Location.None,
                        $"Native type '{model.TypeName}' is declared more than once."));
                    continue;
                }

                context.AddSource(
                    $"{model.Namespace.Replace('.', '_')}.{model.ClassName}.NativeType.g.cs",
                    SourceText.From(GenerateNativeObjectSource(model), Encoding.UTF8));
            }
        }

        /// <summary>
        /// Emits assembly metadata that lets the script compiler bind proven
        /// receivers straight to CLR fields, instance methods, and constructors.
        /// </summary>
        private static void EmitNativeObjectCatalog(
            SourceProductionContext context,
            ImmutableArray<NativeObjectModel?> models)
        {
            var builder = new StringBuilder();
            builder.AppendLine("// <auto-generated />");
            builder.AppendLine("#nullable disable");
            builder.AppendLine("#pragma warning disable CS1591");

            var count = 0;
            var typeNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models)
            {
                if (model == null ||
                    !model.IsPublic ||
                    model.Diagnostics.Any(static diagnostic =>
                        diagnostic.Severity == DiagnosticSeverity.Error) ||
                    !typeNames.Add(model.TypeName))
                {
                    continue;
                }

                if (model.HasNativeInstances || model.ReceiverType != null)
                {
                    builder.Append("[assembly: global::AuroraScript.Hosting.AuroraGeneratedNativeObjectAttribute(");
                    builder.Append('"').Append(EscapeString(model.TypeName)).Append("\", ");
                    builder.Append("typeof(global::").Append(model.TypeDisplayName).Append("), ");
                    var directConstructor = model.Constructor != null && model.Constructor.DynamicAdapter == null &&
                        !model.Constructor.Parameters.Any(static parameter =>
                            parameter.Kind is ParameterKind.NumberParams or ParameterKind.DatumParams);
                    AppendCatalogKinds(
                        builder,
                        directConstructor ? model.Constructor?.Parameters : null,
                        static parameter => GetCatalogKind(parameter.Kind));
                    builder.Append(", ");
                    builder.Append(directConstructor ? "true" : "false");
                    if (model.ReceiverType != null)
                        builder.Append(", ReceiverType = typeof(").Append(model.ReceiverType).Append(')');
                    if (model.Factory != null)
                        builder.Append(", FactoryMemberName = \"").Append(EscapeString(model.Factory.ScriptName)).Append('"');
                    builder.AppendLine(")]");
                    count++;

                    foreach (var field in model.Fields)
                    {
                        builder.Append("[assembly: global::AuroraScript.Hosting.AuroraGeneratedNativeFieldAttribute(");
                        builder.Append('"').Append(EscapeString(model.TypeName)).Append("\", ");
                        builder.Append('"').Append(EscapeString(field.ScriptName)).Append("\", ");
                        builder.Append("typeof(global::").Append(model.TypeDisplayName).Append("), ");
                        builder.Append('"').Append(EscapeString(field.FieldName)).Append("\", ");
                        builder.Append("global::AuroraScript.Hosting.AuroraExportValueKind.")
                            .Append(GetCatalogKind(field.Kind)).Append(", ");
                        builder.Append(field.IsReadOnly ? "true" : "false");
                        if (model.IsPlain && !field.Enumerable) builder.Append(", Enumerable = false");
                        builder.AppendLine(")]");
                        count++;
                    }

                    foreach (var export in model.Exports)
                    {
                        if (!export.CanDirectCall || export.Writable || !export.IsInstance && model.ReceiverType == null)
                        {
                            continue;
                        }

                        builder.Append("[assembly: global::AuroraScript.Hosting.AuroraGeneratedNativeMethodAttribute(");
                        builder.Append('"').Append(EscapeString(model.TypeName)).Append("\", ");
                        builder.Append('"').Append(EscapeString(export.ScriptName)).Append("\", ");
                        builder.Append("typeof(global::").Append(model.TypeDisplayName).Append("), ");
                        builder.Append('"').Append(EscapeString(export.CoreMethodName)).Append("\", ");
                        builder.Append("global::AuroraScript.Hosting.AuroraExportValueKind.")
                            .Append(GetCatalogKind(export.ReturnKind)).Append(", ");
                        AppendCatalogKinds(
                            builder,
                            export.Parameters,
                            static parameter => GetCatalogKind(parameter.Kind));
                        builder.Append(", ");
                        builder.Append(export.TakesContext ? "true" : "false");
                        builder.Append(", IsGetter = ").Append(export.IsGetter ? "true" : "false");
                        builder.Append(", IsSetter = ").Append(export.IsSetter ? "true" : "false");
                        if (model.IsPlain)
                        {
                            builder.Append(", AdapterName = \"__Aurora_").Append(export.AdapterMethodName).Append('"');
                            if (export.Enumerable) builder.Append(", Enumerable = true");
                        }
                        if (model.ReceiverType != null)
                            builder.Append(", ReceiverType = typeof(").Append(export.ReceiverType).Append(')');
                        if (export.DynamicAdapter != null && !export.Parameters.Any(static parameter =>
                            parameter.Kind is ParameterKind.NumberParams or ParameterKind.DatumParams))
                        {
                            builder.Append(", UseDynamicForExtraArguments = true");
                        }
                        builder.AppendLine(")]");
                        count++;
                    }
                }

                foreach (var export in model.StaticExports)
                {
                    if (!export.IsPublic || export.Writable)
                    {
                        continue;
                    }

                    builder.Append("[assembly: global::AuroraScript.Hosting.AuroraGeneratedExportAttribute(");
                    builder.Append('"').Append(EscapeString(model.TypeName)).Append("\", ");
                    builder.Append('"').Append(EscapeString(export.ScriptName)).Append("\", ");
                    builder.Append("typeof(global::").Append(model.TypeDisplayName).Append("), ");
                    builder.Append('"').Append(EscapeString(export.CoreMethodName)).Append("\", ");
                    builder.Append("global::AuroraScript.Hosting.AuroraExportValueKind.")
                        .Append(GetCatalogKind(export.ReturnKind)).Append(", ");
                    AppendCatalogKinds(
                        builder,
                        export.Parameters,
                        static parameter => GetCatalogKind(parameter.Kind));
                    builder.Append(", ");
                    builder.Append(export.TakesContext ? "true" : "false").Append(", ");
                    builder.Append(export.TakesThisObject ? "true" : "false");
                    if (!export.CanDirectCall)
                    {
                        builder.Append(", DeclarationOnly = true");
                    }
                    if (export.DynamicAdapter != null &&
                        !export.Parameters.Any(static parameter => parameter.Kind == ParameterKind.DatumSpan))
                    {
                        builder.Append(", UseDynamicForExtraArguments = true");
                    }
                    builder.AppendLine(")]");
                    count++;
                }

                foreach (var constant in model.StaticConstants)
                {
                    if (constant.Writable) continue;
                    builder.Append("[assembly: global::AuroraScript.Hosting.AuroraGeneratedConstantAttribute(");
                    builder.Append('"').Append(EscapeString(model.TypeName)).Append("\", ");
                    builder.Append('"').Append(EscapeString(constant.ScriptName)).Append("\", ");
                    builder.Append("typeof(global::").Append(model.TypeDisplayName).Append("), ");
                    builder.Append('"').Append(EscapeString(constant.FieldName)).AppendLine("\")]");
                    count++;
                }
            }

            if (count != 0)
            {
                context.AddSource(
                    "NativeTypeCatalog.g.cs",
                    SourceText.From(builder.ToString(), Encoding.UTF8));
            }
        }

        private static void AppendCatalogKinds(
            StringBuilder builder,
            IReadOnlyList<ParameterModel>? parameters,
            Func<ParameterModel, string> selector)
        {
            builder.Append("new global::AuroraScript.Hosting.AuroraExportValueKind[] { ");
            for (var i = 0; parameters != null && i < parameters.Count; i++)
            {
                if (i != 0)
                {
                    builder.Append(", ");
                }
                builder.Append("global::AuroraScript.Hosting.AuroraExportValueKind.")
                    .Append(selector(parameters[i]));
            }
            builder.Append(" }");
        }

        private static void AppendStaticConstants(StringBuilder builder, NativeObjectModel model, string prefix)
        {
            foreach (var constant in model.StaticConstants)
            {
                builder.Append(prefix).Append("Define(\"").Append(EscapeString(constant.ScriptName))
                    .Append("\", ").Append(constant.DatumFactory).Append('(').Append(constant.FieldName)
                    .Append("), writeable: ").Append(constant.Writable ? "true" : "false")
                    .Append(", enumerable: ").Append(constant.Enumerable ? "true" : "false").AppendLine(");");
            }
        }

        private static string GenerateNativeObjectSource(NativeObjectModel model)
        {
            var builder = new StringBuilder();
            builder.AppendLine("// <auto-generated />");
            builder.AppendLine("#nullable disable");
            builder.AppendLine("#pragma warning disable CS0108, CS1591");
            builder.AppendLine("using System;");
            builder.AppendLine("using System.Runtime.InteropServices;");
            builder.AppendLine("using AuroraScript;");
            builder.AppendLine("using AuroraScript.Core;");
            builder.AppendLine("using AuroraScript.Runtime;");
            builder.AppendLine("using AuroraScript.Runtime.Types;");
            builder.AppendLine();
            builder.AppendLine($"namespace {model.Namespace}");
            builder.AppendLine("{");
            builder.Append("    partial class ").Append(model.ClassName);
            if (model.HasNativeInstances && !model.PreservesRuntimeSurface)
            {
                builder.Append(" : IAuroraNativeInstance");
            }
            builder.AppendLine();
            builder.AppendLine("    {");
            if (model.IsPackage)
            {
                AppendStaticExportAdapters(builder, model);
                builder.AppendLine("        public static void RegisterPackage(ScriptObject module)");
                builder.AppendLine("        {");
                AppendStaticConstants(builder, model, "            module.");
                foreach (var export in model.StaticExports
                    .GroupBy(static export => export.ScriptName)
                    .Select(static group => group.First()))
                {
                    builder.Append("            module.Define(\"")
                        .Append(EscapeString(export.ScriptName))
                        .Append("\", ScriptDatum.FromBonding(")
                        .Append(export.DynamicAdapter ?? export.AdapterMethodName)
                        .Append("), writeable: ").Append(export.Writable ? "true" : "false")
                        .Append(", enumerable: ").Append(export.Enumerable ? "true" : "false").AppendLine(");");
                }
                if (!model.StaticConstants.Any(static constant => constant.Writable) &&
                    !model.StaticExports.Any(static export => export.Writable))
                {
                    builder.AppendLine("            module.Frozen();");
                }
                builder.AppendLine("        }");
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString();
            }
            if (model.ReceiverType != null)
            {
                if (model.Exports.Count != 0)
                {
                    builder.AppendLine("        internal static ScriptObject NativePrototype => NativePrototypeHolder.Value;");
                    builder.AppendLine();
                    builder.AppendLine("        private static class NativePrototypeHolder");
                    builder.AppendLine("        {");
                    builder.AppendLine("            internal static readonly ScriptObject Value = CreateNativePrototype();");
                    builder.AppendLine("        }");
                    builder.AppendLine();
                    builder.AppendLine("        private static ScriptObject CreateNativePrototype()");
                    builder.AppendLine("        {");
                    builder.AppendLine("            var prototype = new ScriptObject();");
                    builder.AppendLine("            RegisterNativeMembers(prototype);");
                    if (!model.Exports.Any(static export => export.Writable))
                        builder.AppendLine("            prototype.Frozen();");
                    builder.AppendLine("            return prototype;");
                    builder.AppendLine("        }");
                    builder.AppendLine();
                }
                builder.AppendLine("        internal static void RegisterNativeMembers(ScriptObject prototype)");
                builder.AppendLine("        {");
                foreach (var export in model.Exports.GroupBy(export => export.ScriptName).Select(group => group.First()))
                {
                    builder.Append("            prototype.Define(\"").Append(EscapeString(export.ScriptName))
                        .Append("\", ScriptDatum.").Append(export.IsGetter ? "FromBondingGetter" : "FromBonding")
                        .Append('(').Append(export.DynamicAdapter ?? export.AdapterMethodName)
                        .Append("), writeable: ").Append(export.Writable ? "true" : "false")
                        .Append(", enumerable: ").Append(export.Enumerable ? "true" : "false").AppendLine(");");
                }
                builder.AppendLine("        }");
                foreach (var export in model.Exports.Where(export => export.DynamicAdapter == null))
                {
                    builder.Append("        public static void ").Append(export.AdapterMethodName).Append('(');
                    builder.AppendLine(export.IsGetter
                        ? "ScriptObject thisObject, ref ScriptDatum result)"
                        : "ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)");
                    builder.AppendLine("        {");
                    var wrapper = model.ReceiverType switch
                    {
                        "bool" => "BooleanValue",
                        "double" => "NumberValue",
                        "long" => "Int64Value",
                        "ulong" => "UInt64Value",
                        _ => "StringValue"
                    };
                    builder.Append("            if (thisObject is not ").Append(wrapper).AppendLine(" self)");
                    builder.AppendLine("            {");
                    AppendFailureReturn(builder, export, indent: "                ");
                    builder.AppendLine("            }");
                    AppendParameterCoercion(builder, export);
                    AppendCoreInvocation(builder, export, model.ReceiverType == "double" ? "self.DoubleValue" : "self.Value");
                    builder.AppendLine("        }");
                }
                if (model.Factory != null || model.StaticExports.Count != 0 || model.StaticConstants.Count != 0)
                {
                    builder.AppendLine("        public static readonly ScriptType Type = new NativeConstructor();");
                    builder.AppendLine("        public static void Register(ScriptObject target, bool writeable = false, bool enumerable = false)");
                    builder.AppendLine("        {");
                    builder.Append("            target.Define(\"").Append(EscapeString(model.TypeName)).AppendLine("\", Type, writeable, enumerable);");
                    builder.AppendLine("        }");
                    AppendStaticExportAdapters(builder, model);
                    AppendNativeConstructor(builder, model);
                }
                builder.AppendLine("    }");
                builder.AppendLine("}");
                return builder.ToString();
            }
            if (model.HasNativeInstances && !model.PreservesRuntimeSurface && !model.IsPlain)
            {
                builder.AppendLine("        private static readonly ScriptDatum NativeTypeName = ScriptDatum.FromString(\"" +
                    EscapeString(model.TypeName) + "\");");
            }
            var prototypeExports = model.Exports
                .Where(export => !model.IsPlain && (model.PreservesRuntimeSurface || !export.IsGetter && !export.IsSetter))
                .GroupBy(static export => export.ScriptName)
                .Select(static group => group.OrderBy(static export => export.IsSetter).First())
                .ToList();
            if (prototypeExports.Count != 0)
            {
                builder.AppendLine("        internal static ScriptObject NativePrototype => NativePrototypeHolder.Value;");
                builder.AppendLine();
                builder.AppendLine("        private static class NativePrototypeHolder");
                builder.AppendLine("        {");
                builder.AppendLine("            internal static readonly ScriptObject Value = CreateNativePrototype();");
                builder.AppendLine("        }");
                builder.AppendLine();
                builder.AppendLine("        private static ScriptObject CreateNativePrototype()");
                builder.AppendLine("        {");
                builder.AppendLine("            var prototype = new ScriptObject();");
                builder.AppendLine("            RegisterNativeMembers(prototype);");
                if (!prototypeExports.Any(static export => export.Writable))
                    builder.AppendLine("            prototype.Frozen();");
                builder.AppendLine("            return prototype;");
                builder.AppendLine("        }");
                builder.AppendLine();
                builder.AppendLine("        internal static void RegisterNativeMembers(ScriptObject prototype)");
                builder.AppendLine("        {");
                foreach (var export in prototypeExports)
                {
                    var setter = model.Exports.FirstOrDefault(candidate =>
                        candidate.ScriptName == export.ScriptName && candidate.IsSetter);
                    if (export.IsGetter && setter != null)
                    {
                        builder.Append("            prototype.Define(\"").Append(EscapeString(export.ScriptName))
                            .Append("\", ScriptDatum.FromBondingAccessor(")
                            .Append(export.AdapterMethodName).Append("Prototype, ")
                            .Append(setter.AdapterMethodName).Append("Prototype), writeable: false, enumerable: ")
                            .Append(export.Enumerable ? "true" : "false").AppendLine(");");
                        continue;
                    }
                    builder.Append("            prototype.Define(\"").Append(EscapeString(export.ScriptName))
                        .Append(export.IsGetter ? "\", ScriptDatum.FromBondingGetter(" : "\", ScriptDatum.FromBonding(")
                        .Append(export.IsGetter ? export.AdapterMethodName + "Prototype" : export.DynamicAdapter ?? export.AdapterMethodName)
                        .Append("), writeable: ").Append(export.Writable ? "true" : "false")
                        .Append(", enumerable: ").Append(export.Enumerable ? "true" : "false").AppendLine(");");
                }
                builder.AppendLine("        }");
                builder.AppendLine();
                foreach (var getter in prototypeExports.Where(static export => export.IsGetter))
                {
                    builder.Append("        private static void ").Append(getter.AdapterMethodName)
                        .AppendLine("Prototype(ScriptObject self, ref ScriptDatum result)");
                    builder.AppendLine("        {");
                    builder.Append("            ").Append(getter.DynamicAdapter ?? getter.AdapterMethodName)
                        .AppendLine("(null, self, Span<ScriptDatum>.Empty, ref result);");
                    builder.AppendLine("        }");
                }
                foreach (var setter in model.Exports.Where(export => model.PreservesRuntimeSurface && export.IsSetter))
                {
                    builder.Append("        private static void ").Append(setter.AdapterMethodName)
                        .AppendLine("Prototype(ScriptContext ctx, ScriptObject self, ScriptDatum value)");
                    builder.AppendLine("        {");
                    builder.AppendLine("            DatumBuffer1 args = default;");
                    builder.AppendLine("            args[0] = value;");
                    builder.AppendLine("            ScriptDatum result = default;");
                    builder.Append("            ").Append(setter.DynamicAdapter ?? setter.AdapterMethodName)
                        .AppendLine("(ctx, self, args, ref result);");
                    builder.AppendLine("        }");
                }
            }
            builder.AppendLine("        public static readonly ScriptType Type = new NativeConstructor();");
            builder.AppendLine();
            if (model.GenerateConstructor)
            {
                builder.Append("        ").Append(model.ConstructorAccessibility)
                    .Append(' ').Append(model.ClassName)
                    .AppendLine(prototypeExports.Count != 0 ? "() : base(NativePrototype)" : "()");
                builder.AppendLine("        {");
                builder.AppendLine("        }");
                builder.AppendLine();
            }

            if (model.GenerateTypedDocumentFactory)
            {
                builder.AppendLine("        private readonly struct __AuroraTypedDocumentConstruction");
                builder.AppendLine("        {");
                builder.AppendLine("        }");
                builder.AppendLine();
                builder.Append("        private ").Append(model.ClassName)
                    .AppendLine(prototypeExports.Count != 0
                        ? "(__AuroraTypedDocumentConstruction _) : base(NativePrototype)"
                        : "(__AuroraTypedDocumentConstruction _)");
                builder.AppendLine("        {");
                builder.AppendLine("        }");
                builder.AppendLine();
                builder.Append("        public static ").Append(model.ClassName)
                    .Append(" CreateTypedDocument() => new ").Append(model.ClassName)
                    .AppendLine("(default(__AuroraTypedDocumentConstruction));");
                builder.AppendLine();
            }

            builder.AppendLine("        public static void Register(ScriptObject target, bool writeable = false, bool enumerable = false)");
            builder.AppendLine("        {");
            builder.AppendLine("            target.Define(\"" + EscapeString(model.TypeName) +
                "\", Type, writeable, enumerable);");
            builder.AppendLine("        }");
            builder.AppendLine();
            if (model.IsPlain)
            {
                AppendPlainMembers(builder, model);
            }
            else if (model.HasNativeInstances && !model.PreservesRuntimeSurface)
            {
                builder.AppendLine("        " + model.OverrideAccessibility +
                    " override ScriptDatum TypeOfValue => NativeTypeName;");
                builder.AppendLine();
                if (model.Fields.Count != 0 ||
                    model.Exports.Any(static export => export.IsGetter || export.IsSetter))
                {
                    AppendNativePropertyAccess(builder, model);
                }
            }
            if (model.HasNativeInstances && !model.IsPlain)
                AppendNativeMembers(builder, model);

            foreach (var export in model.Exports)
            {
                if (export.DynamicAdapter != null)
                {
                    continue;
                }
                builder.AppendLine(model.IsPlain
                    ? "        private static void __Aurora_" + export.AdapterMethodName + "(ScriptContext ctx, object thisObject, Span<ScriptDatum> args, ref ScriptDatum result)"
                    : "        public static void " + export.AdapterMethodName + "(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)");
                builder.AppendLine("        {");
                builder.AppendLine("            if (thisObject is not " + model.ClassName + " self)");
                builder.AppendLine("            {");
                AppendFailureReturn(builder, export, indent: "                ");
                builder.AppendLine("            }");
                AppendParameterCoercion(builder, export);
                AppendCoreInvocation(builder, export);
                builder.AppendLine("        }");
                builder.AppendLine();
            }
            AppendStaticExportAdapters(builder, model);

            AppendNativeConstructor(builder, model);
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString();
        }

        private static void AppendStaticExportAdapters(StringBuilder builder, NativeObjectModel model)
        {
            foreach (var export in model.StaticExports.Where(export => export.DynamicAdapter == null))
            {
                builder.AppendLine("        public static void " + export.AdapterMethodName + "(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)");
                builder.AppendLine("        {");
                AppendParameterCoercion(builder, export);
                AppendCoreInvocation(builder, export);
                builder.AppendLine("        }");
                builder.AppendLine();
            }

        }

        private static void AppendNativePropertyAccess(StringBuilder builder, NativeObjectModel model)
        {
            builder.AppendLine("        " + model.OverrideAccessibility +
                " override ScriptDatum GetPropertyDatum(ScriptContext ctx, string key)");
            builder.AppendLine("        {");
            if (model.Fields.Count != 0 || model.Exports.Any(static export => export.IsGetter || export.IsSetter))
            {
                builder.AppendLine("            switch (key)");
                builder.AppendLine("            {");
                foreach (var field in model.Fields)
                {
                    builder.Append("                case \"").Append(EscapeString(field.ScriptName)).AppendLine("\":");
                    builder.Append("                    return ");
                    builder.AppendLine(GetFieldReadExpression(field) + ";");
                }
                foreach (var group in model.Exports
                    .Where(static export => export.IsGetter || export.IsSetter)
                    .GroupBy(export => export.ScriptName))
                {
                    var getter = group.FirstOrDefault(export => export.IsGetter);
                    builder.Append("                case \"").Append(EscapeString(group.Key)).AppendLine("\":");
                    if (getter != null)
                    {
                        builder.AppendLine("                {");
                        builder.AppendLine("                    var result = default(ScriptDatum);");
                        builder.Append("                    ").Append(getter.AdapterMethodName)
                            .AppendLine("(ctx, this, Span<ScriptDatum>.Empty, ref result);");
                        builder.AppendLine("                    return result;");
                        builder.AppendLine("                }");
                    }
                    else
                    {
                        builder.AppendLine("                    return ScriptDatum.Null;");
                    }
                }
                builder.AppendLine("            }");
            }
            builder.AppendLine("            return base.GetPropertyDatum(ctx, key);");
            builder.AppendLine("        }");
            builder.AppendLine();

            builder.AppendLine("        " + model.OverrideAccessibility +
                " override void SetPropertyDatum(ScriptContext ctx, string key, ScriptDatum value)");
            builder.AppendLine("        {");
            var writable = model.Fields.Where(static field => !field.IsReadOnly).ToList();
            var setters = model.Exports.Where(static export => export.IsSetter).ToList();
            if (writable.Count != 0 || setters.Count != 0)
            {
                builder.AppendLine("            switch (key)");
                builder.AppendLine("            {");
                foreach (var field in writable)
                {
                    builder.Append("                case \"").Append(EscapeString(field.ScriptName)).AppendLine("\":");
                    builder.AppendLine("                    EnsureWritable();");
                    AppendFieldWrite(builder, field);
                    builder.AppendLine("                    return;");
                }
                foreach (var setter in setters)
                {
                    builder.Append("                case \"").Append(EscapeString(setter.ScriptName)).AppendLine("\":");
                    builder.AppendLine("                {");
                    builder.AppendLine("                    var result = default(ScriptDatum);");
                    builder.AppendLine("                    EnsureWritable();");
                    builder.Append("                    ").Append(setter.DynamicAdapter ?? setter.AdapterMethodName)
                        .AppendLine("(ctx, this, MemoryMarshal.CreateSpan(ref value, 1), ref result);");
                    builder.AppendLine("                    return;");
                    builder.AppendLine("                }");
                }
                builder.AppendLine("            }");
            }
            // Read-only fields and getter-only names are protected by IsNativeMember.
            builder.AppendLine("            base.SetPropertyDatum(ctx, key, value);");
            builder.AppendLine("        }");
            builder.AppendLine();

            builder.AppendLine("        " + model.OverrideAccessibility +
                " override bool DeletePropertyValue(ScriptContext ctx, string key)");
            builder.AppendLine("        {");
            foreach (var field in model.Fields)
            {
                builder.AppendLine("            if (key == \"" + EscapeString(field.ScriptName) + "\")");
                builder.AppendLine("            {");
                builder.AppendLine("                return false;");
                builder.AppendLine("            }");
            }
            foreach (var export in model.Exports
                .Where(static export => export.IsGetter || export.IsSetter)
                .GroupBy(export => export.ScriptName)
                .Select(group => group.First()))
            {
                builder.AppendLine("            if (key == \"" + EscapeString(export.ScriptName) + "\")");
                builder.AppendLine("            {");
                builder.AppendLine("                return false;");
                builder.AppendLine("            }");
            }
            builder.AppendLine("            return base.DeletePropertyValue(ctx, key);");
            builder.AppendLine("        }");
            builder.AppendLine();
        }

        private static void AppendNativeMembers(StringBuilder builder, NativeObjectModel model)
        {
            // An own slot must never hide a member bound directly by the compiler.
            var names = model.Fields.Select(static field => field.ScriptName)
                .Concat(model.Exports.Where(static export => !export.Writable)
                    .Select(static export => export.ScriptName))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (names.Length != 0)
            {
                builder.AppendLine("        " + model.OverrideAccessibility +
                    " override bool IsNativeMember(string key)");
                builder.AppendLine("        {");
                builder.AppendLine("            return key switch");
                builder.AppendLine("            {");
                foreach (var name in names)
                    builder.AppendLine("                \"" + EscapeString(name) + "\" => true,");
                builder.AppendLine("                _ => false");
                builder.AppendLine("            };");
                builder.AppendLine("        }");
            }

            if (model.PreservesRuntimeSurface) return;
            var keys = model.Fields.Where(static field => field.Enumerable)
                .Select(static field => field.ScriptName)
                .Concat(model.Exports.Where(static export =>
                    export.Enumerable && (export.IsGetter || export.IsSetter))
                    .Select(static export => export.ScriptName))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (keys.Length == 0) return;

            builder.AppendLine("        private static readonly ScriptDatum[] __nativeKeys = new ScriptDatum[]");
            builder.AppendLine("        {");
            foreach (var key in keys)
                builder.AppendLine("            ScriptDatum.FromString(\"" + EscapeString(key) + "\"),");
            builder.AppendLine("        };");
            builder.AppendLine("        " + model.OverrideAccessibility +
                " override ScriptDatum[] NativeEnumerableKeys => __nativeKeys;");
            builder.AppendLine();
        }

        private static void AppendNativeConstructor(StringBuilder builder, NativeObjectModel model)
        {
            builder.AppendLine("        private sealed class NativeConstructor : ScriptType");
            builder.AppendLine("        {");
            builder.AppendLine("            public NativeConstructor() : base(\"" +
                EscapeString(model.TypeName) + "\", " +
                (model.ReceiverType != null && model.Factory != null &&
                    model.TypeName is "String" or "Number" or "Boolean" ? "true" : "false") + ")");
            builder.AppendLine("            {");
            AppendStaticConstants(builder, model, "                ");
            foreach (var export in model.StaticExports
                .GroupBy(static export => export.ScriptName)
                .Select(static group => group.First()))
            {
                builder.Append("                Define(\"")
                    .Append(EscapeString(export.ScriptName))
                    .Append("\", ScriptDatum.FromBonding(")
                    .Append(export.DynamicAdapter ?? export.AdapterMethodName)
                    .Append("), writeable: ").Append(export.Writable ? "true" : "false")
                    .Append(", enumerable: ").Append(export.Enumerable ? "true" : "false").AppendLine(");");
            }
            if ((!model.PreservesRuntimeSurface || model.StaticExports.Count != 0 || model.StaticConstants.Count != 0) &&
                !model.StaticConstants.Any(static constant => constant.Writable) &&
                !model.StaticExports.Any(static export => export.Writable))
                builder.AppendLine("                Frozen();");
            builder.AppendLine("            }");
            builder.AppendLine();
            builder.AppendLine("            public override void Construct(ScriptContext ctx, Span<ScriptDatum> args, ref ScriptDatum result)");
            builder.AppendLine("            {");
            if (model.Constructor?.DynamicAdapter != null)
            {
                builder.Append("                ").Append(model.Constructor.DynamicAdapter)
                    .AppendLine("(ctx, this, args, ref result);");
            }
            else if (model.Factory != null)
            {
                builder.Append("                ").Append(model.Factory.DynamicAdapter ?? model.Factory.AdapterMethodName)
                    .AppendLine("(ctx, this, args, ref result);");
            }
            else if (model.Constructor == null)
            {
                builder.AppendLine("                throw new AuroraRuntimeException(\"Type '" +
                    EscapeString(model.TypeName) + "' is not constructible.\");");
            }
            else
            {
                var export = new ExportModel(
                    "new",
                    model.ClassName,
                    "Construct",
                    model.ClassName,
                    canDirectCall: false,
                    HostExportFailure.ReturnNull,
                    ReturnKind.Object,
                    model.Constructor.Parameters,
                    takesContext: false,
                    takesThisObject: false);
                AppendParameterCoercion(builder, export);
                builder.Append(model.IsPlain ? "                result = ctx.Engine.ToNativeDatum(new " :
                    "                ScriptDatum.WriteObject(ref result, new ");
                builder.Append(model.ClassName);
                builder.Append('(');
                for (var i = 0; i < model.Constructor.Parameters.Count; i++)
                {
                    if (i != 0)
                    {
                        builder.Append(", ");
                    }
                    builder.Append(model.Constructor.Parameters[i].VariableName);
                }
                builder.AppendLine("));");
            }
            builder.AppendLine("            }");
            builder.AppendLine("        }");
        }

        private static void AppendPlainMembers(StringBuilder builder, NativeObjectModel model)
        {
            if (model.OwnsExtensions)
            {
                builder.AppendLine("        [global::System.NonSerialized] private object __auroraExtensions;");
                builder.AppendLine("        private static ref object __GetExtensionSlot(object receiver)");
                builder.AppendLine("            => ref ((" + model.ClassName + ")receiver).__auroraExtensions;");
            }
            foreach (var field in model.Fields)
            {
                builder.Append("        private static void __AuroraField_").Append(field.FieldName)
                    .AppendLine("(ScriptContext ctx, object receiver, Span<ScriptDatum> args, ref ScriptDatum result)");
                builder.AppendLine("        {");
                builder.AppendLine("            var self = (" + model.ClassName + ")receiver;");
                if (!field.IsReadOnly)
                {
                    builder.AppendLine("            if (!args.IsEmpty)");
                    builder.AppendLine("            {");
                    builder.AppendLine("                var value = args[0];");
                    AppendFieldWrite(builder, field, "self");
                    builder.AppendLine("                return;");
                    builder.AppendLine("            }");
                }
                builder.AppendLine("            result = " + GetFieldReadExpression(field, "self") + ";");
                builder.AppendLine("        }");
            }
        }

        private static string GetFieldReadExpression(InstanceFieldModel field, string receiver = "this")
        {
            return field.Kind switch
            {
                ParameterKind.Int8 or ParameterKind.UInt8 or ParameterKind.Int16 or ParameterKind.UInt16 or
                ParameterKind.UInt32 or ParameterKind.Float32 or ParameterKind.Number or ParameterKind.Int32 => "ScriptDatum.FromNumber(" + receiver + "." + field.FieldName + ")",
                ParameterKind.NativeObject => "TypeCheckOps.FromNativeExport(" + receiver + "." + field.FieldName + ", ctx)",
                ParameterKind.Object => "ScriptDatum.FromObject(" + receiver + "." + field.FieldName + ")",
                ParameterKind.Boolean => "ScriptDatum.FromBoolean(" + receiver + "." + field.FieldName + ")",
                ParameterKind.String => "ScriptDatum.FromString(" + receiver + "." + field.FieldName + ")",
                _ => "ScriptDatum.Null"
            };
        }

        private static void AppendFieldWrite(StringBuilder builder, InstanceFieldModel field, string receiver = "this")
        {
            var expression = field.Kind switch
            {
                ParameterKind.Number => "TypeCheckOps.CheckFloat64Value(value)",
                ParameterKind.Int8 or ParameterKind.UInt8 or ParameterKind.Int16 or ParameterKind.UInt16 or
                ParameterKind.UInt32 or ParameterKind.Float32 => CheckedNumericReader(field.Kind) + "(value)",
                ParameterKind.Int32 => "TypeCheckOps.CheckInt32Value(value)",
                ParameterKind.NativeObject => "TypeCheckOps.GetNativeReference<" + field.ClrType + ">(value, ctx)",
                ParameterKind.Object => "TypeCheckOps.GetNullableNativeObject<" + field.ClrType + ">(value)",
                ParameterKind.Boolean => "TypeCheckOps.CheckBoolean(value).Boolean",
                ParameterKind.String => "TypeCheckOps.GetStringValue(TypeCheckOps.CheckString(value))",
                _ => throw new InvalidOperationException("Unsupported native field type.")
            };
            builder.AppendLine("                    " + receiver + "." + field.FieldName + " = " + expression + ";");
        }

        private static bool IsReservedInfrastructureName(string typeName)
        {
            return typeName is "Math" or "JSON" or "TDoc" or "console" or "Conv8" or "Env" or "HotPatch"
                or "String" or "Number" or "Boolean" or "Object" or "Array" or "Date" or "Error"
                or "HashMap" or "Regex" or "Proxy" or "StringBuffer" or "Path"
                or "Int8Array" or "UInt8Array" or "Int16Array" or "UInt16Array"
                or "Int32Array" or "UInt32Array" or "Int64Array" or "UInt64Array"
                or "Float32Array" or "Float64Array" or "BooleanArray" or "Int64" or "UInt64";
        }

        private sealed class NativeObjectModel
        {
            public NativeObjectModel(
                string namespaceName,
                string className,
                string typeDisplayName,
                bool isPublic,
                string constructorAccessibility,
                bool generateConstructor,
                bool generateTypedDocumentFactory,
                string typeName,
                string overrideAccessibility,
                IReadOnlyList<ExportModel> exports,
                IReadOnlyList<InstanceFieldModel> fields,
                IReadOnlyList<ExportModel> staticExports,
                IReadOnlyList<ConstantModel> staticConstants,
                ConstructorModel? constructor,
                bool hasNativeInstances,
                IReadOnlyList<Diagnostic> diagnostics,
                string? receiverType = null,
                ExportModel? factory = null,
                bool isPackage = false,
                bool preservesRuntimeSurface = false,
                bool isPlain = false,
                bool ownsExtensions = false)
            {
                Namespace = namespaceName;
                ClassName = className;
                TypeDisplayName = typeDisplayName;
                IsPublic = isPublic;
                ConstructorAccessibility = constructorAccessibility;
                GenerateConstructor = generateConstructor;
                GenerateTypedDocumentFactory = generateTypedDocumentFactory;
                TypeName = typeName;
                OverrideAccessibility = overrideAccessibility;
                Exports = exports;
                Fields = fields;
                StaticExports = staticExports;
                StaticConstants = staticConstants;
                Constructor = constructor;
                HasNativeInstances = hasNativeInstances;
                Diagnostics = diagnostics;
                ReceiverType = receiverType;
                Factory = factory;
                IsPackage = isPackage;
                PreservesRuntimeSurface = preservesRuntimeSurface;
                IsPlain = isPlain;
                OwnsExtensions = ownsExtensions;
            }

            public string Namespace { get; }
            public string ClassName { get; }
            public string TypeDisplayName { get; }
            public bool IsPublic { get; }
            public string ConstructorAccessibility { get; }
            public bool GenerateConstructor { get; }
            public bool GenerateTypedDocumentFactory { get; }
            public string TypeName { get; }
            public string OverrideAccessibility { get; }
            public IReadOnlyList<ExportModel> Exports { get; }
            public IReadOnlyList<InstanceFieldModel> Fields { get; }
            public IReadOnlyList<ExportModel> StaticExports { get; }
            public IReadOnlyList<ConstantModel> StaticConstants { get; }
            public ConstructorModel? Constructor { get; }
            public bool HasNativeInstances { get; }
            public IReadOnlyList<Diagnostic> Diagnostics { get; }
            public string? ReceiverType { get; }
            public ExportModel? Factory { get; }
            public bool IsPackage { get; }
            public bool PreservesRuntimeSurface { get; }
            public bool IsPlain { get; }
            public bool OwnsExtensions { get; }
        }

        private sealed class InstanceFieldModel
        {
            public InstanceFieldModel(
                string scriptName,
                string fieldName,
                string clrType,
                ParameterKind kind,
                bool isReadOnly,
                bool enumerable)
            {
                ScriptName = scriptName;
                FieldName = fieldName;
                ClrType = clrType;
                Kind = kind;
                IsReadOnly = isReadOnly;
                Enumerable = enumerable;
            }

            public string ScriptName { get; }
            public string FieldName { get; }
            public string ClrType { get; }
            public ParameterKind Kind { get; }
            public bool IsReadOnly { get; }
            public bool Enumerable { get; }
        }

        private sealed class ConstructorModel
        {
            public ConstructorModel(IReadOnlyList<ParameterModel> parameters, string? dynamicAdapter = null)
            {
                Parameters = parameters;
                DynamicAdapter = dynamicAdapter;
            }

            public IReadOnlyList<ParameterModel> Parameters { get; }
            public string? DynamicAdapter { get; }
        }
    }
}
