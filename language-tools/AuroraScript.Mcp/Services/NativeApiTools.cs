using AuroraScript.Compiler;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend;
using AuroraScript.Source;
using AuroraScript.Compiler.GlobalDeclarations;
using System.Text;

namespace AuroraScript.Mcp;

internal static class NativeApiTools
{
    internal static string Generate(JsonObject args)
    {
        var index = Read(args);
        var types = Types(index).OrderBy(t => t.Name.Value, StringComparer.Ordinal).Select(FromSyntax).ToArray();
        return new NativeApi(types).Declarations();
    }

    internal static JsonObject Write(JsonObject args, string source)
    {
        var path = ReadRequiredString(args, "outputPath");
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("outputPath must be absolute.");
        path = Path.GetFullPath(path);
        if (Directory.Exists(path)) path = Path.Combine(path, "native.global.as");
        if (!Path.GetExtension(path).Equals(".as", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("outputPath must be a .as file path or existing directory.");
        var overwrite = args["overwrite"]?.GetValue<bool>() ?? false;
        if (File.Exists(path))
        {
            if (File.ReadAllText(path) == source) return Receipt(false);
            if (!overwrite) throw new ArgumentException("The target contains different content. Use a dedicated file or explicitly set overwrite=true to replace the entire file.");
        }

        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        // Complete the write before replacing the target. A concurrent create
        // must also respect the caller's overwrite policy.
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            using (var writer = new StreamWriter(stream))
                writer.Write(source);
            File.Move(temp, path, overwrite);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        return Receipt(true);

        JsonObject Receipt(bool changed) => new() { ["outputPath"] = path, ["changed"] = changed };
    }

    internal static JsonObject Lookup(JsonObject args)
    {
        var index = Read(args);
        if (args["name"] == null)
            return new() { ["types"] = new JsonArray(Types(index).Select(t => t.Name.Value)
                .Order(StringComparer.Ordinal).Select(n => JsonValue.Create(n)).ToArray()) };
        var name = ReadRequiredString(args, "name");
        if (!index.TryGet(name, out var info) || info.Symbol is not AmbientDeclaration type)
            throw new ArgumentException($"Unknown native type '{name}'.");
        var members = new JsonArray();
        foreach (var member in type.Members)
        {
            var signature = FromSyntax(member);
            var parameters = new JsonArray();
            foreach (var p in member.Parameters)
            {
                var parameter = new JsonObject
                {
                    ["name"] = p.Name.Value, ["type"] = p.DeclaredType?.DisplayName, ["rest"] = p.IsSpreadOperator
                };
                if (member.Documentation?.Parameter(p.Name.Value) is { } description)
                    parameter["description"] = description;
                if (p.Initializer != null)
                    parameter["defaultValue"] = JsonLiteral(NativeLiteral.Read(p.Initializer));
                parameters.Add(parameter);
            }
            var item = new JsonObject
            {
                ["name"] = signature.Name, ["kind"] = signature.Kind, ["isStatic"] = member.IsStatic,
                ["type"] = signature.Type, ["parameters"] = parameters, ["signature"] = Signature(signature),
                ["description"] = signature.Description, ["returns"] = signature.Returns,
                ["lineNumber"] = member.Name.Range.StartLine
            };
            if (member.HasConstantValue) item["value"] = JsonLiteral(member.ConstantValue);
            members.Add(item);
        }
        return new() { ["name"] = name, ["description"] = type.Documentation?.Summary, ["members"] = members,
            ["fileName"] = info.FilePath, ["lineNumber"] = type.Name.Range.StartLine };
    }

    private static JsonNode? JsonLiteral(object? value) => value switch
    {
        null => null,
        bool flag => flag,
        string text => text,
        int i => i,
        uint u => u,
        // JSON clients often parse numbers as binary64. Preserve all 64 bits.
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ulong ul => ul.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double n when double.IsFinite(n) => n,
        double n => NativeLiteral.Format(n),
        _ => throw new ArgumentException("Unsupported native literal.")
    };

    private static IEnumerable<AmbientDeclaration> Types(GlobalDeclarationIndex index) =>
        index.Modules.SelectMany(m => m.AmbientDeclarations);

    private static GlobalDeclarationIndex Read(JsonObject args, string key = "source", bool allowDiagnostics = false)
    {
        var builder = new GlobalDeclarationWorkspaceIndexBuilder(includeDocumentation: true);
        var pathKey = key + "Path";
        var workspace = key == "source" && args["rootDirectory"] != null;
        if ((args[key] != null ? 1 : 0) + (args[pathKey] != null ? 1 : 0) + (workspace ? 1 : 0) != 1)
            throw new ArgumentException($"Supply exactly one of {key}, {pathKey}" +
                (key == "source" ? " or rootDirectory." : "."));
        if (workspace)
        {
            var root = Path.GetFullPath(ReadRequiredString(args, "rootDirectory"));
            if (!Directory.Exists(root)) throw new ArgumentException($"Script directory '{root}' does not exist.");
            foreach (var path in GlobalDeclarationScanner.EnumerateWorkspaceScriptFiles(root, ".as"))
            {
                if (GlobalDeclarationScanner.TryReadGlobalDeclarationSource(new FileSource(root, path, Encoding.UTF8), out var text))
                    builder.AddFile(path, text);
            }
        }
        else if (args[pathKey] != null)
        {
            var path = Path.GetFullPath(ReadRequiredString(args, pathKey));
            if (!Path.GetExtension(path).Equals(".as", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new ArgumentException($"Expected an existing .as file for {pathKey}.");
            builder.AddFile(path, File.ReadAllText(path));
        }
        else builder.AddFile("native.global.as", ReadRequiredString(args, key));

        var index = builder.ToIndex();
        if (!allowDiagnostics)
        {
            if (index.Diagnostics.Count != 0) throw new ArgumentException(index.Diagnostics[0].Message);
            if (index.Modules.Count == 0) throw new ArgumentException("No @global() declarations found.");
        }
        return index;
    }

    internal static JsonObject Validate(JsonObject args)
    {
        var index = Read(args, allowDiagnostics: true);
        var diagnostics = ScriptCompilerService.ToDiagnosticsJson(index.Diagnostics);
        var differences = new JsonArray();
        if (diagnostics.Count == 0 && index.Modules.Count == 0)
            diagnostics.Add(new JsonObject { ["code"] = "AS1100", ["stage"] = "parsing", ["severity"] = "error",
                ["message"] = "Expected a file beginning with @global();",
                ["fileName"] = args["sourcePath"]?.ToString() ?? "native.global.as", ["lineNumber"] = 1, ["columnNumber"] = 1 });
        var compare = diagnostics.Count == 0 && (args["expected"] != null || args["expectedPath"] != null);
        if (compare)
        {
            var actual = Types(index).ToDictionary(t => t.Name.Value, StringComparer.Ordinal);
            foreach (var type in Types(Read(args, "expected")))
            {
                if (!actual.Remove(type.Name.Value, out var declaration))
                    differences.Add(new JsonObject { ["kind"] = "missingType", ["type"] = type.Name.Value });
                else
                    CompareMembers(FromSyntax(type), declaration, differences);
            }
            foreach (var extra in actual.Values)
                differences.Add(new JsonObject { ["kind"] = "extraType", ["type"] = extra.Name.Value,
                    ["lineNumber"] = extra.Name.Range.StartLine });
        }
        return new() { ["valid"] = diagnostics.Count == 0 && differences.Count == 0, ["compared"] = compare,
            ["diagnostics"] = diagnostics, ["differences"] = differences };
    }

    private static void CompareMembers(NativeApiType type, AmbientDeclaration declaration, JsonArray differences)
    {
        // Reserve exact matches before pairing edits so reordering or removing one
        // overload cannot cause a cascade of mismatches in the rest of its group.
        var actual = declaration.Members.GroupBy(m => (m.Name.Value, m.IsStatic, m.Kind == AmbientMemberKind.Constructor))
            .ToDictionary(g => g.Key, g => g.Select(m => (Signature: FromSyntax(m), m.Name.Range)).ToList());
        foreach (var group in type.Members.GroupBy(m => (m.Name, m.IsStatic, m.Kind == "constructor")))
        {
            if (!actual.Remove(group.Key, out var remaining)) remaining = [];
            var unmatched = new List<NativeApiMember>();
            foreach (var expected in group)
            {
                var i = remaining.FindIndex(m => Matches(expected, m.Signature));
                if (i >= 0) remaining.RemoveAt(i);
                else unmatched.Add(expected);
            }
            foreach (var expected in unmatched)
            {
                if (remaining.Count == 0)
                    Report("missingMember", expected, null, declaration.Name.Range);
                else
                {
                    var i = Math.Max(0, remaining.FindIndex(m => SameParameters(expected, m.Signature)));
                    Report("signatureMismatch", expected, remaining[i].Signature, remaining[i].Range);
                    remaining.RemoveAt(i);
                }
            }
            foreach (var extra in remaining)
                Report("extraMember", null, extra.Signature, extra.Range);
        }
        foreach (var extra in actual.Values.SelectMany(g => g))
            Report("extraMember", null, extra.Signature, extra.Range);

        static bool SameParameters(NativeApiMember a, NativeApiMember b) =>
            a.Parameters.Length == b.Parameters.Length && a.Parameters.Zip(b.Parameters)
                .All(p => p.First.Type == p.Second.Type && p.First.Rest == p.Second.Rest);

        static bool Matches(NativeApiMember a, NativeApiMember b) =>
            a.Kind == b.Kind && a.Type == b.Type && a.ConstantLiteral == b.ConstantLiteral && SameParameters(a, b) &&
            a.Parameters.Zip(b.Parameters).All(p =>
                p.First.DefaultLiteral == p.Second.DefaultLiteral);

        void Report(string kind, NativeApiMember? expected, NativeApiMember? observed, SourceSpan location)
        {
            var member = (expected ?? observed)!;
            differences.Add(new JsonObject
            {
                ["kind"] = kind, ["type"] = type.Name, ["member"] = member.Name, ["isStatic"] = member.IsStatic,
                ["expected"] = Signature(expected), ["actual"] = Signature(observed),
                ["lineNumber"] = location.StartLine, ["columnNumber"] = location.StartColumn
            });
        }
    }

    private static NativeApiType FromSyntax(AmbientDeclaration type) =>
        new(type.Name.Value, type.Members.Select(FromSyntax).ToArray(), type.Documentation?.Summary);

    private static NativeApiMember FromSyntax(AmbientMemberDeclaration member) =>
        new(member.Name.Value, member.Kind switch
        {
            AmbientMemberKind.Const => "const", AmbientMemberKind.Var => "var",
            AmbientMemberKind.Function => "func", AmbientMemberKind.Constructor => "constructor",
            _ => throw new InvalidOperationException()
        }, member.IsStatic, member.ReturnType?.DisplayName,
            member.Parameters.Select(p => new NativeApiParameter(p.Name.Value, p.DeclaredType?.DisplayName, p.IsSpreadOperator,
                p.Initializer == null ? null : NativeLiteral.Format(p.Initializer),
                member.Documentation?.Parameter(p.Name.Value))).ToArray(),
            member.Documentation?.Summary, member.Documentation?.Returns,
            member.HasConstantValue ? NativeLiteral.Format(member.ConstantValue) : null);

    private static string? Signature(NativeApiMember? member)
    {
        if (member == null) return null;
        var text = new StringBuilder();
        member.AppendTo(text);
        return text.ToString();
    }
}
