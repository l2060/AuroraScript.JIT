#nullable enable
using AuroraScript.Compiler;
using AuroraScript.Compiler.Backend;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AuroraScript.Hosting.Generators;

public sealed partial class AuroraExportGenerator
{
    private const string Documentation = "AuroraScript.Hosting.ScriptDocAttribute";

    // The first two lines are the output path and the overwrite flag. Remaining lines
    // come from evaluated MSBuild items, not a recursive directory search.
    internal static string GenerateDeclarations(string[] input)
    {
        IEnumerable<string> Items(string prefix) => input.Skip(2)
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Select(line => line[prefix.Length..]);

        if (!LanguageVersionFacts.TryParse(Items("language=").SingleOrDefault(), out var language))
            throw new InvalidOperationException("Invalid C# language version.");
        var options = new CSharpParseOptions(language, preprocessorSymbols: Items("define=").Distinct());
        var compilation = CSharpCompilation.Create("AuroraNativeDeclarations",
            Items("source=").Distinct().Select(path =>
            {
                using var stream = File.OpenRead(path);
                return CSharpSyntaxTree.ParseText(SourceText.From(stream), options, path);
            }),
            Items("reference=").Distinct().Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

        var syntaxError = compilation.GetParseDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (syntaxError != null) throw new InvalidOperationException(syntaxError.ToString());
        var attribute = compilation.GetTypeByMetadataName(NativeTypeAttribute)
            ?? throw new InvalidOperationException("Cannot resolve AuroraScript.Hosting.NativeTypeAttribute. Check the project references.");
        var methods = new Dictionary<ExportModel, IMethodSymbol>();
        var models = new Dictionary<INamedTypeSymbol, NativeObjectModel>(SymbolEqualityComparer.Default);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in SourceTypes(compilation.Assembly.GlobalNamespace))
        {
            var marker = type.GetAttributes().FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute));
            if (marker == null) continue;
            var model = ParseNativeObject(type, marker, compilation, default, methods);
            var error = model.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (error != null) throw new InvalidOperationException(error.ToString());
            // NativePackage types are imported explicitly and have no global binding.
            if (model.IsPackage || !model.IsPublic) continue;
            if (!IsName(model.TypeName) || Symbols.FromSpan(model.TypeName) != null)
                throw new InvalidOperationException($"Invalid native type name '{model.TypeName}'.");
            if (!names.Add(model.TypeName))
                throw new InvalidOperationException($"Duplicate native type '{model.TypeName}'.");
            models.Add(type, model);
        }

        var declarations = new List<NativeApiType>();
        foreach (var (type, model) in models.OrderBy(p => p.Value.TypeName, StringComparer.Ordinal))
        {
            var members = new List<NativeApiMember>();
            if (model.Constructor is { DynamicAdapter: null } ctor &&
                !ctor.Parameters.Any(p => p.Kind is ParameterKind.NumberParams or ParameterKind.DatumParams))
            {
                var method = type.InstanceConstructors.Single(m => FindAttribute(m, ExportAttribute) != null);
                members.Add(Signature(method, "constructor", ctor.Parameters.Count, false, constructor: true));
            }

            var fields = new List<NativeApiMember>();
            var instance = new List<ExportModel>();
            for (var owner = type; owner != null; owner = owner.BaseType)
            {
                if (!models.TryGetValue(owner, out var current)) continue;
                foreach (var field in current.Fields)
                {
                    var symbol = owner.GetMembers(field.FieldName).OfType<IFieldSymbol>().Single();
                    fields.Add(Field(symbol, field.ScriptName, symbol.Type, field.IsReadOnly));
                }
                instance.AddRange(current.Exports.Where(e => e.CanDirectCall && !e.Writable &&
                    (e.IsInstance || current.ReceiverType != null)));
                if (!model.IsPlain) break;
            }
            members.AddRange(fields.OrderBy(f => f.Name, StringComparer.Ordinal));
            foreach (var getter in instance.Where(e => e.IsGetter).OrderBy(e => e.ScriptName, StringComparer.Ordinal))
            {
                var method = methods[getter];
                members.Add(Field(method, getter.ScriptName, method.ReturnType,
                    !instance.Any(e => e.IsSetter && e.ScriptName == getter.ScriptName)));
            }
            foreach (var method in instance.Where(e => !e.IsGetter && !e.IsSetter).OrderBy(e => e.ScriptName, StringComparer.Ordinal))
                members.Add(Signature(methods[method], method.ScriptName, method.Parameters.Count, false));

            foreach (var field in model.StaticConstants.Where(f => !f.Writable))
            {
                var symbol = type.GetMembers(field.FieldName).OfType<IFieldSymbol>().Single();
                members.Add(Field(symbol, field.ScriptName, symbol.Type, true, Constant(symbol, compilation)));
            }
            foreach (var method in model.StaticExports.Where(e => e.IsPublic && !e.Writable))
                members.Add(Signature(methods[method], method.ScriptName, method.Parameters.Count, true));

            declarations.Add(new NativeApiType(model.TypeName, members.ToArray(), Doc(type)));
        }
        Console.WriteLine($"AuroraScript: {declarations.Count} native types -> {input[0]}");
        return new NativeApi(declarations.ToArray()).Declarations();
    }

    private static IEnumerable<INamedTypeSymbol> SourceTypes(INamespaceOrTypeSymbol scope)
    {
        foreach (var member in scope.GetMembers())
        {
            if (member is INamedTypeSymbol type) yield return type;
            if (member is INamespaceOrTypeSymbol child)
                foreach (var nested in SourceTypes(child)) yield return nested;
        }
    }

    private static AttributeData? FindAttribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == name);

    private static string? Doc(ISymbol symbol) => FindAttribute(symbol, Documentation)?.ConstructorArguments[0].Value as string;

    private static bool IsName(string name) => name.Length > 0 && !char.IsAsciiDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or >= '\u4e00' and <= '\u9fbb');

    private static string CheckedName(string name) => IsName(name) ? name :
        throw new InvalidOperationException($"Invalid native member name '{name}'.");

    private static NativeApiMember Field(ISymbol symbol, string name, ITypeSymbol type, bool readOnly, string? literal = null) =>
        new(CheckedName(name), readOnly ? "const" : "var", symbol is IFieldSymbol { IsStatic: true },
            ScriptTypeName(type), Array.Empty<NativeApiParameter>(), Doc(symbol), ConstantLiteral: literal);

    private static string? Constant(IFieldSymbol field, Compilation compilation)
    {
        if (field.HasConstantValue) return NativeLiteral.FormatScalar(field.ConstantValue);
        if (field.ContainingType.StaticConstructors.Any(c => !c.IsImplicitlyDeclared)) return null;
        // A static readonly initializer may call arbitrary host code. Only emit values
        // proven by the compiler, including the implicit conversion to the field type.
        if (field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer: { } init } &&
            compilation.GetSemanticModel(init.SyntaxTree).GetOperation(init) is IFieldInitializerOperation initializer &&
            initializer.Value.ConstantValue is { HasValue: true } value && field.Type.SpecialType != SpecialType.None)
            return NativeLiteral.FormatScalar(value.Value);
        return null;
    }

    private static NativeApiMember Signature(IMethodSymbol method, string name, int count, bool isStatic, bool constructor = false)
    {
        var parameters = new NativeApiParameter[count];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var p = method.Parameters[method.Parameters.Length - count + i];
            var id = p.Name;
            if (!IsName(id) || Symbols.FromSpan(id) != null) id = "arg" + i;
            while (!used.Add(id)) id += "_";
            var array = p.Type as IArrayTypeSymbol;
            var rest = array != null || p.Type is INamedTypeSymbol { IsGenericType: true, Name: "ReadOnlySpan" };
            parameters[i] = new NativeApiParameter(id, ScriptTypeName(array?.ElementType ?? p.Type), rest,
                p.HasExplicitDefaultValue ? NativeLiteral.FormatDefault(p.ExplicitDefaultValue) : null, Doc(p));
        }
        var returns = method.GetReturnTypeAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == Documentation);
        return new NativeApiMember(CheckedName(name), constructor ? "constructor" : "func", isStatic,
            constructor ? null : ScriptTypeName(method.ReturnType), parameters, Doc(method),
            returns?.ConstructorArguments[0].Value as string);
    }

    private static string? ScriptTypeName(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Error)
            throw new InvalidOperationException($"Cannot resolve '{type.Name}' in an exported signature.");
        if (type.ToDisplayString() == "AuroraScript.Runtime.Types.ScriptObject") return "Object";
        if (type.BaseType?.ToDisplayString() == "AuroraScript.Runtime.Types.ScriptPackedArray" &&
            type.Name.StartsWith("Script", StringComparison.Ordinal)) return type.Name["Script".Length..];
        if (FindAttribute(type, NativeTypeAttribute) is { } native && FindAttribute(type, NativeReceiverAttribute) == null)
            return native.ConstructorArguments[0].Value as string;
        return type.SpecialType switch
        {
            SpecialType.System_Void => "void",
            SpecialType.System_SByte => "int8",
            SpecialType.System_Byte => "uint8",
            SpecialType.System_Int16 => "int16",
            SpecialType.System_UInt16 => "uint16",
            SpecialType.System_Int32 => "int32",
            SpecialType.System_UInt32 => "uint32",
            SpecialType.System_Int64 => "int64",
            SpecialType.System_UInt64 => "uint64",
            SpecialType.System_Single => "float32",
            SpecialType.System_Double => "float64",
            SpecialType.System_Boolean => "Boolean",
            SpecialType.System_String => "String",
            _ => null
        };
    }
}
