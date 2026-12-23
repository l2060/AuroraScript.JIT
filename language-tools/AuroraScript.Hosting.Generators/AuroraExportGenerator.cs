using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace AuroraScript.Hosting.Generators
{
    internal enum HostParamCoercion
    {
        Weak,
        Exact,
        Strict
    }

    internal enum HostExportFailure
    {
        Default,
        ReturnNaN,
        ReturnNull,
        Throw
    }

    [Generator]
    public sealed partial class AuroraExportGenerator : IIncrementalGenerator
    {
        private const string NativeTypeAttribute = "AuroraScript.Hosting.NativeTypeAttribute";
        private const string NativeReceiverAttribute = "AuroraScript.Hosting.NativeReceiverAttribute";
        private const string NativePackageAttribute = "AuroraScript.Hosting.NativePackageAttribute";
        private const string TypedDocumentInterface = "AuroraScript.Runtime.Serialization.INativeTypedDocument";
        private const string ExportAttribute = "AuroraScript.Hosting.ExportAttribute";
        private const string ReceiverExportAttribute = "AuroraScript.Hosting.ReceiverExportAttribute";
        private const string ParamAttribute = "AuroraScript.Hosting.AuroraParamAttribute";
        private static readonly DiagnosticDescriptor InvalidGlobal = new(
            "AURORAEXP001",
            "Invalid Aurora builtin global",
            "{0}",
            "AuroraScript.Hosting",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);
        private static readonly DiagnosticDescriptor InvalidExport = new(
            "AURORAEXP002",
            "Invalid Aurora export",
            "{0}",
            "AuroraScript.Hosting",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);
        private static readonly DiagnosticDescriptor DuplicateExport = new(
            "AURORAEXP003",
            "Duplicate Aurora export",
            "Global '{0}' exports script member '{1}' more than once",
            "AuroraScript.Hosting",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor RedundantExtension = new(
            "AURORAEXP004",
            "Redundant dynamic extension",
            "ScriptObject already owns dynamic properties. IDynamicExtensible has no effect.",
            "AuroraScript.Hosting",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var nativeTypes = context.SyntaxProvider.ForAttributeWithMetadataName(
                NativeTypeAttribute,
                static (node, _) => node is TypeDeclarationSyntax,
                static (context, cancellationToken) => ParseNativeObject(context, cancellationToken));
            var allNativeTypes = nativeTypes.Collect();

            context.RegisterSourceOutput(
                allNativeTypes,
                static (productionContext, models) => ExecuteNativeObjects(productionContext, models));
            context.RegisterSourceOutput(
                allNativeTypes,
                static (productionContext, models) =>
                    EmitNativeObjectCatalog(productionContext, models));
        }

        private static ExportModel? ParseExport(
            INamedTypeSymbol containingType,
            IMethodSymbol methodSymbol,
            AttributeData exportAttribute,
            string adapterPrefix = "",
            ITypeSymbol? receiverType = null,
            bool exactSetter = false)
        {
            if (methodSymbol.TypeParameters.Length != 0 ||
                methodSymbol.ReturnsByRef ||
                methodSymbol.ReturnsByRefReadonly ||
                !HasValidEnumArgument<HostExportFailure>(
                    exportAttribute,
                    constructorIndex: 1,
                    namedArgument: "Failure"))
            {
                return null;
            }

            var scriptName = exportAttribute.ConstructorArguments.Length > 0
                ? exportAttribute.ConstructorArguments[0].Value as string
                : null;
            if (string.IsNullOrWhiteSpace(scriptName))
            {
                scriptName = InferScriptName(methodSymbol.Name);
            }

            var failure = ParseFailure(exportAttribute, methodSymbol.ReturnType);
            var start = 0;
            var takesContext = false;
            var takesThisObject = false;
            if (methodSymbol.Parameters.Length > 0 &&
                IsScriptContext(methodSymbol.Parameters[0].Type))
            {
                takesContext = true;
                start = 1;
            }
            if (receiverType != null)
            {
                if (receiverType.SpecialType == SpecialType.System_Double && start < methodSymbol.Parameters.Length &&
                    methodSymbol.Parameters[start].Type.SpecialType is SpecialType.System_Int32 or SpecialType.System_UInt32)
                    receiverType = methodSymbol.Parameters[start].Type;
                if (!methodSymbol.IsStatic || start >= methodSymbol.Parameters.Length ||
                    methodSymbol.Parameters[start].RefKind != RefKind.None ||
                    methodSymbol.Parameters[start].IsOptional || methodSymbol.Parameters[start].IsParams ||
                    takesContext && (methodSymbol.Parameters[0].RefKind != RefKind.None || methodSymbol.Parameters[0].IsOptional) ||
                    !SymbolEqualityComparer.Default.Equals(methodSymbol.Parameters[start].Type, receiverType))
                    return null;
                start++;
            }
            else if (start < methodSymbol.Parameters.Length &&
                IsThisObjectParameter(methodSymbol.Parameters[start]))
            {
                takesThisObject = true;
                start++;
            }

            var parameters = new List<ParameterModel>();
            for (var index = start; index < methodSymbol.Parameters.Length; index++)
            {
                var parameter = methodSymbol.Parameters[index];
                if (IsScriptContext(parameter.Type) ||
                    IsThisObjectParameter(parameter) ||
                    parameter.RefKind != RefKind.None)
                {
                    return null;
                }

                // A static export can consume the entire script argument list as a borrowed span.
                var parameterKind = methodSymbol.IsStatic && receiverType == null &&
                    index == start && parameter.IsParams &&
                    IsType(parameter.Type, "System.ReadOnlySpan<AuroraScript.Runtime.ScriptDatum>")
                    ? ParameterKind.DatumSpan : ResolveParameterKind(parameter);
                // 64-bit inputs use an explicit adapter for dynamic conversion semantics.
                if (parameterKind == ParameterKind.Unsupported && !parameter.IsOptional &&
                    exportAttribute.NamedArguments.Any(pair => pair.Key == "DynamicAdapter" && pair.Value.Value is string))
                {
                    parameterKind = parameter.Type.SpecialType switch
                    {
                        SpecialType.System_Int64 => ParameterKind.Int64,
                        SpecialType.System_UInt64 => ParameterKind.UInt64,
                        _ => parameterKind
                    };
                }
                if (parameterKind == ParameterKind.Unsupported)
                {
                    return null;
                }

                var coercion = exactSetter ? HostParamCoercion.Exact : ParseCoercion(parameter);
                var parameterAttribute = parameter.GetAttributes()
                    .FirstOrDefault(data =>
                        data.AttributeClass?.ToDisplayString() == ParamAttribute);
                if ((parameter.IsParams && parameterAttribute != null) ||
                    (parameterAttribute != null &&
                        !HasValidEnumArgument<HostParamCoercion>(
                            parameterAttribute,
                            constructorIndex: 0,
                            namedArgument: "Coercion")))
                {
                    return null;
                }
                var scriptIndex = index - start;
                string? defaultLiteral = null;
                if (parameter.HasExplicitDefaultValue)
                {
                    defaultLiteral = FormatDefaultLiteral(parameter);
                    if (defaultLiteral == null)
                    {
                        return null;
                    }
                }
                parameters.Add(new ParameterModel(
                    scriptIndex,
                    $"arg{scriptIndex}",
                    parameterKind,
                    coercion,
                    defaultLiteral,
                    parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    IsNativeReference(parameter.Type)));
            }

            var returnKind = ResolveReturnKind(methodSymbol.ReturnType);
            if (returnKind == ReturnKind.Unsupported)
            {
                return null;
            }

            var hasParams = parameters.Count != 0 &&
                parameters[parameters.Count - 1].Kind is
                    ParameterKind.NumberParams or ParameterKind.DatumParams;
            var isPublic = containingType.DeclaredAccessibility == Accessibility.Public &&
                methodSymbol.DeclaredAccessibility == Accessibility.Public;
            var canDirectCall = isPublic && (!hasParams || !methodSymbol.IsStatic);

            return new ExportModel(
                scriptName!,
                methodSymbol.Name,
                adapterPrefix + BuildAdapterName(scriptName!),
                containingType.ToDisplayString(),
                canDirectCall,
                failure,
                returnKind,
                parameters,
                takesContext,
                takesThisObject,
                isInstance: !methodSymbol.IsStatic)
            {
                IsPublic = isPublic,
                ReceiverType = receiverType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                CorePropertyName = methodSymbol.MethodKind == MethodKind.PropertyGet
                    ? methodSymbol.AssociatedSymbol?.Name : null,
                Writable = exportAttribute.NamedArguments.Any(pair => pair.Key == "Writable" && pair.Value.Value is true),
                Enumerable = exportAttribute.NamedArguments.Any(pair => pair.Key == "Enumerable" && pair.Value.Value is true)
            };
        }

        private static ConstantModel? ParseConstant(
            IFieldSymbol fieldSymbol,
            AttributeData exportAttribute)
        {
            if (!fieldSymbol.IsStatic || !(fieldSymbol.IsReadOnly || fieldSymbol.IsConst) ||
                fieldSymbol.DeclaredAccessibility != Accessibility.Public)
                return null;

            var factory = fieldSymbol.Type.SpecialType switch
            {
                SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or
                SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
                SpecialType.System_Single or SpecialType.System_Double => "ScriptDatum.FromNumber",
                SpecialType.System_Int64 => "ScriptDatum.FromInt64",
                SpecialType.System_UInt64 => "ScriptDatum.FromUInt64",
                SpecialType.System_Boolean => "ScriptDatum.FromBoolean",
                SpecialType.System_String => "TypeCheckOps.FromNullableString",
                _ when IsPlainNative(fieldSymbol.Type) => "TypeCheckOps.FromNativeExport",
                _ when IsNativeReference(fieldSymbol.Type) => "ScriptDatum.FromObject",
                _ => null
            };
            if (factory == null) return null;

            var scriptName = exportAttribute.ConstructorArguments.Length > 0
                ? exportAttribute.ConstructorArguments[0].Value as string
                : null;
            if (string.IsNullOrWhiteSpace(scriptName))
            {
                scriptName = fieldSymbol.Name;
            }

            return new ConstantModel(
                scriptName!,
                fieldSymbol.Name,
                factory,
                exportAttribute.NamedArguments.Any(pair => pair.Key == "Writable" && pair.Value.Value is true),
                exportAttribute.NamedArguments.Any(pair => pair.Key == "Enumerable" && pair.Value.Value is true));
        }

        private static string GetCatalogKind(ParameterKind kind) => kind.ToString();
        private static string GetCatalogKind(ReturnKind kind) => kind.ToString();

        private static string CheckedNumericReader(ParameterKind kind) => kind switch
        {
            ParameterKind.Float32 => "TypeCheckOps.CheckSingle",
            ParameterKind.Int8 => "NarrowInteger<sbyte>.Read",
            ParameterKind.UInt8 => "NarrowInteger<byte>.Read",
            ParameterKind.Int16 => "NarrowInteger<short>.Read",
            ParameterKind.UInt16 => "NarrowInteger<ushort>.Read",
            ParameterKind.UInt32 => "TypeCheckOps.CheckUInt32Value",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        private static void AppendParameterCoercion(StringBuilder builder, ExportModel export)
        {
            foreach (var parameter in export.Parameters)
            {
                if (parameter.IsOptional)
                {
                    AppendOptionalCoercion(builder, export, parameter);
                    continue;
                }

                switch (parameter.Kind)
                {
                    case ParameterKind.Number:
                        AppendNumberCoercion(builder, export, parameter);
                        break;
                    case ParameterKind.NumberParams:
                        AppendNumberParamsCoercion(builder, export, parameter);
                        break;
                    case ParameterKind.DatumSpan:
                        builder.Append("            global::System.ReadOnlySpan<global::AuroraScript.Runtime.ScriptDatum> ")
                            .Append(parameter.VariableName).AppendLine(" = args;");
                        break;
                    case ParameterKind.DatumParams:
                        AppendDatumParamsCoercion(builder, parameter);
                        break;
                    case ParameterKind.Float32:
                    case ParameterKind.Int8:
                    case ParameterKind.UInt8:
                    case ParameterKind.Int16:
                    case ParameterKind.UInt16:
                    case ParameterKind.UInt32:
                        builder.AppendLine("            if ((uint)" + parameter.Index + " >= (uint)args.Length)");
                        builder.AppendLine("            {");
                        AppendFailureReturn(builder, export, indent: "                ");
                        builder.AppendLine("            }");
                        builder.AppendLine("            var " + parameter.VariableName + " = " +
                            CheckedNumericReader(parameter.Kind) + "(args[" + parameter.Index + "]);");
                        break;
                    case ParameterKind.Int32:
                        AppendInt32Coercion(builder, export, parameter);
                        break;
                    case ParameterKind.Boolean:
                        AppendBooleanCoercion(builder, export, parameter);
                        break;
                    case ParameterKind.String:
                        AppendStringCoercion(builder, export, parameter);
                        break;
                    case ParameterKind.Object:
                    case ParameterKind.NativeObject:
                        AppendObjectCoercion(builder, export, parameter);
                        break;
                    case ParameterKind.Datum:
                        AppendDatumCoercion(builder, export, parameter);
                        break;
                }
            }
        }

        private static void AppendOptionalCoercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            builder.AppendLine(
                "            " + parameter.ClrTypeDisplayName + " " +
                parameter.VariableName + " = " + parameter.DefaultLiteral + ";");
            builder.AppendLine("            if ((uint)" + parameter.Index + " < (uint)args.Length)");
            builder.AppendLine("            {");
            switch (parameter.Kind)
            {
                case ParameterKind.Number:
                    builder.AppendLine("                if (args.TryGetNumber(" + parameter.Index + ", out var " + parameter.VariableName + "Specified))");
                    builder.AppendLine("                {");
                    builder.AppendLine("                    " + parameter.VariableName + " = " + parameter.VariableName + "Specified;");
                    builder.AppendLine("                }");
                    break;
                case ParameterKind.Float32:
                case ParameterKind.Int8:
                case ParameterKind.UInt8:
                case ParameterKind.Int16:
                case ParameterKind.UInt16:
                case ParameterKind.UInt32:
                    builder.AppendLine("                " + parameter.VariableName + " = " +
                        CheckedNumericReader(parameter.Kind) + "(args[" + parameter.Index + "]);");
                    break;
                case ParameterKind.Int32:
                    builder.AppendLine("                if (args.TryGetInt32(" + parameter.Index + ", out var " + parameter.VariableName + "Specified))");
                    builder.AppendLine("                {");
                    builder.AppendLine("                    " + parameter.VariableName + " = " + parameter.VariableName + "Specified;");
                    builder.AppendLine("                }");
                    break;
                case ParameterKind.Boolean:
                    builder.AppendLine("                if (args.TryGetBoolean(" + parameter.Index + ", out var " + parameter.VariableName + "Specified))");
                    builder.AppendLine("                {");
                    builder.AppendLine("                    " + parameter.VariableName + " = " + parameter.VariableName + "Specified;");
                    builder.AppendLine("                }");
                    break;
                case ParameterKind.String:
                    builder.AppendLine("                if (args.TryGetString(" + parameter.Index + ", out var " + parameter.VariableName + "Specified))");
                    builder.AppendLine("                {");
                    builder.AppendLine("                    " + parameter.VariableName + " = " + parameter.VariableName + "Specified;");
                    builder.AppendLine("                }");
                    break;
                case ParameterKind.NativeObject:
                    builder.AppendLine("                " + parameter.VariableName + " = TypeCheckOps.GetNativeReference<" +
                        parameter.ClrTypeDisplayName + ">(args[" + parameter.Index + "], ctx);");
                    break;
                case ParameterKind.Object when parameter.NativeReference:
                    builder.AppendLine("                " + parameter.VariableName + " = TypeCheckOps.GetNullableNativeObject<" +
                        parameter.ClrTypeDisplayName + ">(args[" + parameter.Index + "]);");
                    break;
                case ParameterKind.Object:
                    builder.AppendLine(
                        "                if (ScriptDatum.TryGetScriptObject(in args[" +
                        parameter.Index + "], out var " + parameter.VariableName +
                        "SpecifiedObject) && " + parameter.VariableName +
                        "SpecifiedObject is " + parameter.ClrTypeDisplayName + " " +
                        parameter.VariableName + "Specified)");
                    builder.AppendLine("                {");
                    builder.AppendLine("                    " + parameter.VariableName + " = " + parameter.VariableName + "Specified;");
                    builder.AppendLine("                }");
                    break;
                case ParameterKind.Datum:
                    builder.AppendLine("                args.TryGetRef(" + parameter.Index + ", ref " + parameter.VariableName + ");");
                    break;
                default:
                    AppendFailureReturn(builder, export, indent: "                ");
                    break;
            }
            builder.AppendLine("            }");
        }

        private static void AppendNumberCoercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            switch (parameter.Coercion)
            {
                case HostParamCoercion.Exact:
                    builder.AppendLine("            if ((uint)" + parameter.Index + " >= (uint)args.Length)");
                    builder.AppendLine("            {");
                    AppendFailureReturn(builder, export, indent: "                ");
                    builder.AppendLine("            }");
                    builder.AppendLine("            var " + parameter.VariableName + "Datum = args[" + parameter.Index + "];");
                    builder.AppendLine("            var " + parameter.VariableName + " = TypeCheckOps.CheckFloat64Value(" + parameter.VariableName + "Datum);");
                    break;

                case HostParamCoercion.Strict:
                    builder.AppendLine("            if (!args.TryGetStrictNumber(" + parameter.Index + ", out var " + parameter.VariableName + "))");
                    builder.AppendLine("            {");
                    AppendFailureReturn(builder, export, indent: "                ");
                    builder.AppendLine("            }");
                    break;

                default:
                    builder.AppendLine("            if (!args.TryGetNumber(" + parameter.Index + ", out var " + parameter.VariableName + "))");
                    builder.AppendLine("            {");
                    AppendFailureReturn(builder, export, indent: "                ");
                    builder.AppendLine("            }");
                    break;
            }
        }

        private static void AppendNumberParamsCoercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            var countName = parameter.VariableName + "Count";
            var indexName = parameter.VariableName + "Index";
            builder.AppendLine("            var " + countName + " = 0;");
            builder.AppendLine("            for (var " + indexName + " = " + parameter.Index + "; " + indexName + " < args.Length; " + indexName + "++)");
            builder.AppendLine("            {");
            builder.AppendLine("                if (!args.TryGetNumber(" + indexName + ", out _))");
            builder.AppendLine("                {");
            builder.AppendLine("                    break;");
            builder.AppendLine("                }");
            builder.AppendLine("                " + countName + "++;");
            builder.AppendLine("            }");
            builder.AppendLine("            if (" + countName + " == 0)");
            builder.AppendLine("            {");
            AppendFailureReturn(builder, export, indent: "                ");
            builder.AppendLine("            }");
            builder.AppendLine("            var " + parameter.VariableName + " = new double[" + countName + "];");
            builder.AppendLine("            for (var " + indexName + " = 0; " + indexName + " < " + countName + "; " + indexName + "++)");
            builder.AppendLine("            {");
            builder.AppendLine("                args.TryGetNumber(" + parameter.Index + " + " + indexName + ", out " + parameter.VariableName + "[" + indexName + "]);");
            builder.AppendLine("            }");
        }

        private static void AppendDatumParamsCoercion(
            StringBuilder builder,
            ParameterModel parameter)
        {
            builder.AppendLine(
                "            var " + parameter.VariableName +
                " = args.Slice(" + parameter.Index + ").ToArray();");
        }

        private static void AppendBooleanCoercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            if (parameter.Coercion == HostParamCoercion.Exact)
            {
                builder.AppendLine("            if ((uint)" + parameter.Index + " >= (uint)args.Length)");
                builder.AppendLine("            {");
                AppendFailureReturn(builder, export, indent: "                ");
                builder.AppendLine("            }");
                builder.AppendLine("            var " + parameter.VariableName + "Datum = args[" + parameter.Index + "];");
                builder.AppendLine("            TypeCheckOps.CheckBoolean(" + parameter.VariableName + "Datum);");
                builder.AppendLine("            var " + parameter.VariableName + " = " + parameter.VariableName + "Datum.Boolean;");
                return;
            }

            builder.AppendLine("            if (!args.TryGetBoolean(" + parameter.Index + ", out var " + parameter.VariableName + "))");
            builder.AppendLine("            {");
            AppendFailureReturn(builder, export, indent: "                ");
            builder.AppendLine("            }");
        }

        private static void AppendInt32Coercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            if (parameter.Coercion == HostParamCoercion.Exact)
            {
                builder.AppendLine("            if ((uint)" + parameter.Index + " >= (uint)args.Length)");
                builder.AppendLine("            {");
                AppendFailureReturn(builder, export, indent: "                ");
                builder.AppendLine("            }");
                builder.AppendLine("            var " + parameter.VariableName + "Datum = args[" + parameter.Index + "];");
                builder.AppendLine("            var " + parameter.VariableName + " = TypeCheckOps.CheckInt32Value(" + parameter.VariableName + "Datum);");
                return;
            }

            builder.AppendLine("            if (!args.TryGetInt32(" + parameter.Index + ", out var " + parameter.VariableName + "))");
            builder.AppendLine("            {");
            AppendFailureReturn(builder, export, indent: "                ");
            builder.AppendLine("            }");
        }

        private static void AppendStringCoercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            if (parameter.Coercion == HostParamCoercion.Exact)
            {
                builder.AppendLine("            if ((uint)" + parameter.Index + " >= (uint)args.Length)");
                builder.AppendLine("            {");
                AppendFailureReturn(builder, export, indent: "                ");
                builder.AppendLine("            }");
                builder.AppendLine("            var " + parameter.VariableName + "Datum = args[" + parameter.Index + "];");
                builder.AppendLine("            var " + parameter.VariableName + " = TypeCheckOps.CheckStringValue(" + parameter.VariableName + "Datum);");
                return;
            }

            builder.AppendLine("            if (!args.TryGetString(" + parameter.Index + ", out var " + parameter.VariableName + "))");
            builder.AppendLine("            {");
            AppendFailureReturn(builder, export, indent: "                ");
            builder.AppendLine("            }");
        }

        private static void AppendObjectCoercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            if (parameter.NativeReference || parameter.Kind == ParameterKind.NativeObject)
            {
                builder.AppendLine("            if ((uint)" + parameter.Index + " >= (uint)args.Length)");
                builder.AppendLine("            {");
                AppendFailureReturn(builder, export, indent: "                ");
                builder.AppendLine("            }");
                var plain = parameter.Kind == ParameterKind.NativeObject;
                builder.AppendLine("            var " + parameter.VariableName + " = TypeCheckOps." +
                    (plain ? "GetNativeReference<" : "GetNullableNativeObject<") +
                    parameter.ClrTypeDisplayName + ">(args[" + parameter.Index + "]" + (plain ? ", ctx" : "") + ");");
                return;
            }
            builder.AppendLine(
                "            if ((uint)" + parameter.Index +
                " >= (uint)args.Length || !ScriptDatum.TryGetScriptObject(in args[" +
                parameter.Index + "], out var " + parameter.VariableName +
                "Object) || " + parameter.VariableName + "Object is not " +
                parameter.ClrTypeDisplayName + " " + parameter.VariableName + ")");
            builder.AppendLine("            {");
            AppendFailureReturn(builder, export, indent: "                ");
            builder.AppendLine("            }");
        }

        private static void AppendDatumCoercion(
            StringBuilder builder,
            ExportModel export,
            ParameterModel parameter)
        {
            builder.AppendLine("            var " + parameter.VariableName + " = default(ScriptDatum);");
            builder.AppendLine("            if (!args.TryGetRef(" + parameter.Index + ", ref " + parameter.VariableName + "))");
            builder.AppendLine("            {");
            AppendFailureReturn(builder, export, indent: "                ");
            builder.AppendLine("            }");
        }

        private static void AppendFailure(StringBuilder builder, ExportModel export, string indent)
        {
            switch (export.EffectiveFailure)
            {
                case HostExportFailure.ReturnNaN:
                    builder.AppendLine(indent + "ScriptDatum.WriteAsNumber(ref result, double.NaN);");
                    break;
                case HostExportFailure.ReturnNull:
                    builder.AppendLine(indent + "ScriptDatum.MarkAsNull(ref result);");
                    break;
                case HostExportFailure.Throw:
                    builder.AppendLine(indent + "throw new AuroraRuntimeException(\"Type check failed while invoking " +
                        EscapeString(export.ScriptName) + ".\");");
                    break;
            }
        }

        private static void AppendFailureReturn(StringBuilder builder, ExportModel export, string indent)
        {
            AppendFailure(builder, export, indent);
            if (export.EffectiveFailure != HostExportFailure.Throw)
            {
                builder.AppendLine(indent + "return;");
            }
        }

        private static void AppendCoreInvocation(StringBuilder builder, ExportModel export, string? valueReceiver = null)
        {
            var argumentNames = new List<string>();
            if (export.TakesContext)
            {
                argumentNames.Add("ctx");
            }
            if (valueReceiver != null)
            {
                argumentNames.Add(valueReceiver);
            }
            if (export.TakesThisObject)
            {
                argumentNames.Add("thisObject");
            }
            for (var i = 0; i < export.Parameters.Count; i++)
            {
                argumentNames.Add(export.Parameters[i].VariableName);
            }
            var argumentList = string.Join(", ", argumentNames);
            var callee = export.IsInstance
                ? "self." + export.CoreMethodName
                : export.CoreMethodName;
            if (export.ReturnKind == ReturnKind.Void)
            {
                builder.AppendLine("            " + callee + "(" + argumentList + ");");
                return;
            }

            var invocation = export.CorePropertyName == null
                ? callee + "(" + argumentList + ")"
                : "self.@" + export.CorePropertyName;
            builder.Append("            var coreResult = " + invocation + ";");
            builder.AppendLine();
            switch (export.ReturnKind)
            {
                case ReturnKind.Float32:
                case ReturnKind.Number:
                case ReturnKind.Int8:
                case ReturnKind.UInt8:
                case ReturnKind.Int16:
                case ReturnKind.UInt16:
                case ReturnKind.UInt32:
                case ReturnKind.Int32:
                    builder.AppendLine("            ScriptDatum.WriteAsNumber(ref result, coreResult);");
                    break;
                case ReturnKind.Boolean:
                    builder.AppendLine("            ScriptDatum.WriteAsBoolean(ref result, coreResult);");
                    break;
                case ReturnKind.Int64:
                    builder.AppendLine("            ScriptDatum.WriteAsInt64(ref result, coreResult);");
                    break;
                case ReturnKind.UInt64:
                    builder.AppendLine("            ScriptDatum.WriteAsUInt64(ref result, coreResult);");
                    break;
                case ReturnKind.String:
                    builder.AppendLine("            ScriptDatum.WriteAsString(ref result, coreResult);");
                    break;
                case ReturnKind.Object:
                    builder.AppendLine("            ScriptDatum.WriteObject(ref result, coreResult);");
                    break;
                case ReturnKind.NativeObject:
                    builder.AppendLine("            result = TypeCheckOps.FromNativeExport(coreResult, ctx);");
                    break;
                case ReturnKind.Datum:
                    builder.AppendLine("            result = coreResult;");
                    break;
            }
        }

        private static HostExportFailure ParseFailure(AttributeData exportAttribute, ITypeSymbol returnType)
        {
            var failureValue = GetConstructorEnum<HostExportFailure>(
                exportAttribute,
                argumentIndex: 1);
            var namedFailure = GetNamedEnum<HostExportFailure>(
                exportAttribute,
                "Failure");
            if (namedFailure != HostExportFailure.Default)
            {
                failureValue = namedFailure;
            }

            if (failureValue != HostExportFailure.Default)
            {
                return failureValue;
            }

            return ResolveReturnKind(returnType) switch
            {
                ReturnKind.Float32 or ReturnKind.Number => HostExportFailure.ReturnNaN,
                ReturnKind.Int8 or ReturnKind.UInt8 or ReturnKind.Int16 or ReturnKind.UInt16 or
                ReturnKind.UInt32 or ReturnKind.Int32 => HostExportFailure.ReturnNaN,
                ReturnKind.Void => HostExportFailure.ReturnNull,
                _ => HostExportFailure.ReturnNull
            };
        }

        private static HostParamCoercion ParseCoercion(IParameterSymbol parameter)
        {
            var attribute = parameter.GetAttributes()
                .FirstOrDefault(data => data.AttributeClass?.ToDisplayString() == ParamAttribute);
            if (attribute == null)
            {
                return HostParamCoercion.Weak;
            }

            var coercion = GetConstructorEnum<HostParamCoercion>(
                attribute,
                argumentIndex: 0);
            var namedCoercion = GetNamedEnum<HostParamCoercion>(
                attribute,
                "Coercion");
            return namedCoercion != default ? namedCoercion : coercion;
        }

        private static ParameterKind ResolveParameterKind(IParameterSymbol parameter)
        {
            if (parameter.IsParams &&
                parameter.Type is IArrayTypeSymbol arrayType &&
                arrayType.ElementType.SpecialType == SpecialType.System_Double)
            {
                return ParameterKind.NumberParams;
            }
            if (parameter.IsParams &&
                parameter.Type is IArrayTypeSymbol datumArray &&
                IsType(datumArray.ElementType, "AuroraScript.Runtime.ScriptDatum"))
            {
                return ParameterKind.DatumParams;
            }

            return ResolveParameterKind(parameter.Type);
        }

        private static ParameterKind ResolveParameterKind(ITypeSymbol typeSymbol)
        {
            switch (typeSymbol.SpecialType)
            {
                case SpecialType.System_Double:
                    return ParameterKind.Number;
                case SpecialType.System_Single: return ParameterKind.Float32;
                case SpecialType.System_SByte: return ParameterKind.Int8;
                case SpecialType.System_Byte: return ParameterKind.UInt8;
                case SpecialType.System_Int16: return ParameterKind.Int16;
                case SpecialType.System_UInt16: return ParameterKind.UInt16;
                case SpecialType.System_UInt32: return ParameterKind.UInt32;
                case SpecialType.System_Int32:
                    return ParameterKind.Int32;
                case SpecialType.System_Boolean:
                    return ParameterKind.Boolean;
                case SpecialType.System_String:
                    return ParameterKind.String;
            }

            if (IsScriptObjectType(typeSymbol))
            {
                return ParameterKind.Object;
            }
            if (IsPlainNative(typeSymbol)) return ParameterKind.NativeObject;

            if (typeSymbol.ToDisplayString() == "AuroraScript.Runtime.ScriptDatum")
            {
                return ParameterKind.Datum;
            }

            return ParameterKind.Unsupported;
        }

        private static ReturnKind ResolveReturnKind(ITypeSymbol typeSymbol)
        {
            if (typeSymbol.SpecialType == SpecialType.System_Void)
            {
                return ReturnKind.Void;
            }

            switch (typeSymbol.SpecialType)
            {
                case SpecialType.System_Double:
                    return ReturnKind.Number;
                case SpecialType.System_Single: return ReturnKind.Float32;
                case SpecialType.System_SByte: return ReturnKind.Int8;
                case SpecialType.System_Byte: return ReturnKind.UInt8;
                case SpecialType.System_Int16: return ReturnKind.Int16;
                case SpecialType.System_UInt16: return ReturnKind.UInt16;
                case SpecialType.System_UInt32: return ReturnKind.UInt32;
                case SpecialType.System_Int32:
                    return ReturnKind.Int32;
                case SpecialType.System_Int64:
                    return ReturnKind.Int64;
                case SpecialType.System_UInt64:
                    return ReturnKind.UInt64;
                case SpecialType.System_Boolean:
                    return ReturnKind.Boolean;
                case SpecialType.System_String:
                    return ReturnKind.String;
            }

            if (IsScriptObjectType(typeSymbol))
            {
                return ReturnKind.Object;
            }
            if (IsPlainNative(typeSymbol)) return ReturnKind.NativeObject;

            if (typeSymbol.ToDisplayString() == "AuroraScript.Runtime.ScriptDatum")
            {
                return ReturnKind.Datum;
            }

            return ReturnKind.Unsupported;
        }

        private static bool IsScriptContext(ITypeSymbol typeSymbol)
        {
            return IsType(typeSymbol, "AuroraScript.Runtime.ScriptContext");
        }

        private static bool IsThisObjectParameter(IParameterSymbol parameter)
        {
            return string.Equals(parameter.Name, "thisObject", StringComparison.Ordinal) &&
                IsType(parameter.Type, "AuroraScript.Runtime.Types.ScriptObject");
        }

        private static bool IsType(ITypeSymbol typeSymbol, string displayName)
        {
            return string.Equals(typeSymbol.ToDisplayString(), displayName, StringComparison.Ordinal);
        }

        private static bool IsNativeReference(ITypeSymbol type) => IsScriptObjectType(type) &&
            type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == NativeTypeAttribute);

        // The marker is generated in this same compilation and cannot be queried yet.
        private static bool IsPlainNative(ITypeSymbol type) =>
            type.TypeKind == TypeKind.Class && !IsScriptObjectType(type) &&
            type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == NativeTypeAttribute);

        private static bool IsScriptObjectType(ITypeSymbol typeSymbol)
        {
            for (var current = typeSymbol as INamedTypeSymbol;
                current != null;
                current = current.BaseType)
            {
                if (IsType(current, "AuroraScript.Runtime.Types.ScriptObject"))
                {
                    return true;
                }
            }
            return false;
        }

        private static string InferScriptName(string methodName)
        {
            if (methodName.EndsWith("Core", StringComparison.Ordinal) && methodName.Length > 4)
            {
                methodName = methodName.Substring(0, methodName.Length - 4);
            }

            if (methodName.Length == 0)
            {
                return methodName;
            }

            if (methodName.Length == 1)
            {
                return methodName.ToLowerInvariant();
            }

            return char.ToLowerInvariant(methodName[0]) + methodName.Substring(1);
        }

        private static string BuildAdapterName(string scriptName)
        {
            var builder = new StringBuilder(scriptName.Length);
            for (var i = 0; i < scriptName.Length; i++)
            {
                var character = scriptName[i];
                if (character == '_' ||
                    char.IsLetter(character) ||
                    (i != 0 && char.IsDigit(character)))
                {
                    builder.Append(char.ToUpperInvariant(character));
                }
                else
                {
                    builder.Append('_');
                    builder.Append(((int)character).ToString("X4"));
                }
            }
            return builder.ToString();
        }

        private static TEnum GetNamedEnum<TEnum>(AttributeData attribute, string name)
            where TEnum : struct
        {
            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key != name || argument.Value.Value == null)
                {
                    continue;
                }

                if (argument.Value.Value is TEnum typed)
                {
                    return typed;
                }

                var value = Convert.ToInt32(argument.Value.Value);
                if (Enum.IsDefined(typeof(TEnum), value))
                {
                    return (TEnum)Enum.ToObject(typeof(TEnum), value);
                }
            }

            return default;
        }

        private static TEnum GetConstructorEnum<TEnum>(
            AttributeData attribute,
            int argumentIndex)
            where TEnum : struct
        {
            if ((uint)argumentIndex >=
                (uint)attribute.ConstructorArguments.Length)
            {
                return default;
            }

            var value = attribute.ConstructorArguments[argumentIndex].Value;
            if (value is TEnum typed)
            {
                return typed;
            }

            if (value != null)
            {
                var numericValue = Convert.ToInt32(value);
                if (Enum.IsDefined(typeof(TEnum), numericValue))
                {
                    return (TEnum)Enum.ToObject(
                        typeof(TEnum),
                        numericValue);
                }
            }

            return default;
        }

        private static bool HasValidEnumArgument<TEnum>(
            AttributeData attribute,
            int constructorIndex,
            string namedArgument)
            where TEnum : struct
        {
            if ((uint)constructorIndex <
                (uint)attribute.ConstructorArguments.Length)
            {
                var value = attribute.ConstructorArguments[constructorIndex].Value;
                if (value != null &&
                    !Enum.IsDefined(typeof(TEnum), Convert.ToInt32(value)))
                {
                    return false;
                }
            }

            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key == namedArgument &&
                    argument.Value.Value != null &&
                    !Enum.IsDefined(
                        typeof(TEnum),
                        Convert.ToInt32(argument.Value.Value)))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsPartialClass(INamedTypeSymbol typeSymbol)
        {
            foreach (var syntaxReference in typeSymbol.DeclaringSyntaxReferences)
            {
                if (syntaxReference.GetSyntax() is ClassDeclarationSyntax classDeclaration &&
                    classDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword))
                {
                    return true;
                }
            }

            return false;
        }

        private static Location GetLocation(ISymbol symbol)
        {
            return symbol.Locations.FirstOrDefault(static location => location.IsInSource)
                ?? Location.None;
        }

        private static string GetConstructorAccessibility(INamedTypeSymbol typeSymbol)
        {
            return typeSymbol.DeclaredAccessibility == Accessibility.Public
                ? "public"
                : "internal";
        }

        private static string EscapeString(string value)
        {
            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"");
        }

        private static string? FormatDefaultLiteral(IParameterSymbol parameter)
        {
            var value = parameter.ExplicitDefaultValue;
            switch (parameter.Type.SpecialType)
            {
                case SpecialType.System_Boolean:
                    return value is true ? "true" : "false";
                case SpecialType.System_SByte:
                case SpecialType.System_Byte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int32:
                    return Convert.ToInt64(value).ToString(
                        System.Globalization.CultureInfo.InvariantCulture);
                case SpecialType.System_Single:
                    var single = Convert.ToSingle(value);
                    if (float.IsNaN(single)) return "float.NaN";
                    if (float.IsPositiveInfinity(single)) return "float.PositiveInfinity";
                    if (float.IsNegativeInfinity(single)) return "float.NegativeInfinity";
                    return single.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "F";
                case SpecialType.System_Double:
                    var number = Convert.ToDouble(value);
                    if (double.IsNaN(number))
                    {
                        return "double.NaN";
                    }
                    if (double.IsPositiveInfinity(number))
                    {
                        return "double.PositiveInfinity";
                    }
                    if (double.IsNegativeInfinity(number))
                    {
                        return "double.NegativeInfinity";
                    }
                    return number.ToString(
                        "R",
                        System.Globalization.CultureInfo.InvariantCulture) + "D";
                case SpecialType.System_String:
                    return value == null ? "null" : "\"" + EscapeString((string)value) + "\"";
            }

            if (value == null)
            {
                if (IsType(parameter.Type, "AuroraScript.Runtime.ScriptDatum"))
                {
                    return "default(global::AuroraScript.Runtime.ScriptDatum)";
                }
                return "null";
            }

            return null;
        }

        private sealed class ConstantModel
        {
            public ConstantModel(
                string scriptName,
                string fieldName,
                string datumFactory,
                bool writable,
                bool enumerable)
            {
                ScriptName = scriptName;
                FieldName = fieldName;
                DatumFactory = datumFactory;
                Writable = writable;
                Enumerable = enumerable;
            }

            public string ScriptName { get; }
            public string FieldName { get; }
            public string DatumFactory { get; }
            public bool Writable { get; }
            public bool Enumerable { get; }
        }

        private sealed class ExportModel
        {
            public ExportModel(
                string scriptName,
                string coreMethodName,
                string adapterMethodName,
                string containingTypeDisplayName,
                bool canDirectCall,
                HostExportFailure failure,
                ReturnKind returnKind,
                IReadOnlyList<ParameterModel> parameters,
                bool takesContext,
                bool takesThisObject,
                bool isInstance = false)
            {
                ScriptName = scriptName;
                CoreMethodName = coreMethodName;
                AdapterMethodName = adapterMethodName;
                ContainingTypeDisplayName = containingTypeDisplayName;
                CanDirectCall = canDirectCall;
                Failure = failure;
                ReturnKind = returnKind;
                Parameters = parameters;
                TakesContext = takesContext;
                TakesThisObject = takesThisObject;
                IsInstance = isInstance;
                EffectiveFailure = failure == HostExportFailure.Default
                    ? ResolveDefaultFailure(returnKind)
                    : failure;
            }

            public string ScriptName { get; }
            public string CoreMethodName { get; }
            public string AdapterMethodName { get; }
            public string ContainingTypeDisplayName { get; }
            public bool CanDirectCall { get; }
            public bool IsPublic { get; set; }
            public HostExportFailure Failure { get; }
            public HostExportFailure EffectiveFailure { get; }
            public ReturnKind ReturnKind { get; }
            public IReadOnlyList<ParameterModel> Parameters { get; }
            public bool TakesContext { get; }
            public bool TakesThisObject { get; }
            public bool IsInstance { get; }
            public string? DynamicAdapter { get; set; }
            public string? ReceiverType { get; set; }
            public string? CorePropertyName { get; set; }
            public bool IsGetter { get; set; }
            public bool IsSetter { get; set; }
            public bool Writable { get; set; }
            public bool Enumerable { get; set; }

            private static HostExportFailure ResolveDefaultFailure(ReturnKind returnKind)
            {
                return returnKind switch
                {
                    ReturnKind.Float32 or ReturnKind.Number => HostExportFailure.ReturnNaN,
                    ReturnKind.Void => HostExportFailure.ReturnNull,
                    _ => HostExportFailure.ReturnNull
                };
            }
        }

        private sealed class ParameterModel
        {
            public ParameterModel(
                int index,
                string variableName,
                ParameterKind kind,
                HostParamCoercion coercion,
                string? defaultLiteral,
                string clrTypeDisplayName,
                bool nativeReference)
            {
                Index = index;
                VariableName = variableName;
                Kind = kind;
                Coercion = coercion;
                DefaultLiteral = defaultLiteral;
                ClrTypeDisplayName = clrTypeDisplayName;
                NativeReference = nativeReference;
            }

            public int Index { get; }
            public string VariableName { get; }
            public ParameterKind Kind { get; }
            public HostParamCoercion Coercion { get; }
            public string? DefaultLiteral { get; }
            public string ClrTypeDisplayName { get; }
            public bool NativeReference { get; }
            public bool IsOptional => DefaultLiteral != null;
        }

        private enum ParameterKind
        {
            Unsupported,
            Number,
            NumberParams,
            DatumParams,
            DatumSpan,
            Float32,
            Int8,
            UInt8,
            Int16,
            UInt16,
            UInt32,
            Int32,
            Int64,
            UInt64,
            Boolean,
            String,
            Object,
            NativeObject,
            Datum
        }

        private enum ReturnKind
        {
            Unsupported,
            Void,
            Number,
            Float32,
            Int8,
            UInt8,
            Int16,
            UInt16,
            UInt32,
            Int32,
            Int64,
            UInt64,
            Boolean,
            String,
            Object,
            NativeObject,
            Datum
        }
    }
}
