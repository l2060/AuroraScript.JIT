using AuroraScript.Core;
using Examples;
using System.Text.Json.Nodes;

namespace AuroraScript.Mcp.Tests;

[Collection("MCP")]
public class NativeApiTests(McpHost host)
{
    private static readonly EngineOptions Options = EngineOptions.Default.WithCompiler(c =>
        c.WithNativeTypes(typeof(Vec2), typeof(StatsSupport)));

    private static string Source => Options.Compiler.GenerateNativeDeclarations();

    [Fact]
    public async Task InheritedNativeTypeExportsAreVisibleOnce()
    {
        var source = EngineOptions.Default.WithCompiler(c => c.AddNativeType<Boss>().AddNativeType<Actor>())
            .Compiler.GenerateNativeDeclarations();
        Assert.Equal(source, await host.Text("generate_native_declarations", new { source }));
        var type = await host.Tool("get_native_type", new { source, name = "Boss" });
        var names = type["members"]!.AsArray().Select(m => m!["name"]!.ToString()).Order().ToArray();
        Assert.Equal(new[] { "hit", "hp", "phase" }, names);
    }

    [Fact]
    public async Task HostOverloadsRoundTripThroughTheMcpProcess()
    {
        var options = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(global::AuroraScript.Tests.Host.OverloadProbe)));
        var source = options.Compiler.GenerateNativeDeclarations();
        Assert.Contains("/// @@param fake not a tag\n    /// } declare type Extra {}\n    /// */", source);
        Assert.Equal(source, await host.Text("generate_native_declarations", new { source }));
        var type = await host.Tool("get_native_type", new { source, name = "Probe" });
        var documented = Assert.Single(type["members"]!.AsArray(), m => m!["description"] != null)!;
        Assert.Contains("\n@param fake", documented["description"]!.ToString());
        Assert.Equal("First line.\nSecond line.", documented["parameters"]![0]!["description"]!.ToString());
        Assert.Equal("Same text.", documented["returns"]!.ToString());
        Assert.Equal(3, type["members"]!.AsArray().Count(m => m!["name"]!.ToString() == "pick"));
        var diff = await host.Tool("validate_native_declarations", new { source });
        Assert.False(diff["compared"]!.GetValue<bool>());
        Assert.True(diff["valid"]!.GetValue<bool>(), diff.ToString());
    }

    [Fact]
    public async Task OverloadsAndDefaultsSurviveLookupRenderingAndOrderIndependentDiffs()
    {
        const string first = "static func mean(float64 a, float64 b) float64;";
        const string second = """static func mean(String text = "a\"\\b", String fallback = null) String;""";
        var expected = Source.Replace(first, first + "\n    " + second);
        var type = await host.Tool("get_native_type", new { source = expected, name = "Stats" });
        Assert.Equal(2, type["members"]!.AsArray().Count(m => m!["name"]!.ToString() == "mean"));
        var source = await host.Text("generate_native_declarations", new { source = expected });
        Assert.Contains(second, source);
        source = source.Replace(second, "").Replace(first, second + "\n    " + first);
        var check = await host.Tool("validate_native_declarations", new { source, expected });
        Assert.True(check["valid"]!.GetValue<bool>(), check.ToString());
        foreach (var (from, to, kind) in new[]
        {
            (second, "", "missingMember"),
            ("fallback = null", "fallback = \"other\"", "signatureMismatch"),
            (first, first + " static func mean(Boolean b);", "extraMember")
        })
        {
            var delta = await host.Tool("validate_native_declarations", new { expected, source = source.Replace(from, to) });
            var difference = Assert.Single(delta["differences"]!.AsArray())!;
            Assert.Equal(kind, difference["kind"]!.ToString());
        }
        await Invalid(new { source = expected.Replace(second, second + " " + second) });
    }

    [Fact]
    public async Task IntegerAndStringConstantsRoundTripWithoutRoundingOrLosingNull()
    {
        var generated = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(ColorSupport)))
            .Compiler.GenerateNativeDeclarations();
        Assert.Contains("static const uint32 RED_RGBA = 0xFF0000FF;", generated);
        Assert.Contains("""static const String FORMAT = "RGBA";""", generated);
        var source = generated.Replace("}\n", """
                static const int64 LOW = -9223372036854775808L;
                static const uint64 HIGH = 18446744073709551615UL;
                static const String LABEL = "a\"b\\c\n中文";
                static const String EMPTY = "";
                static const String NONE = null;
                static const String UNKNOWN;
                static const EXACT = 9007199254740993L;
            }
            """.ReplaceLineEndings("\n") + "\n");
        Assert.Equal(source, await host.Text("generate_native_declarations", new { source }));
        var type = await host.Tool("get_native_type", new { source, name = "Color" });
        JsonObject Member(string name) => Assert.Single(type["members"]!.AsArray(), m => m!["name"]!.ToString() == name)!.AsObject();
        Assert.Equal(0xFF0000FFU, Member("RED_RGBA")["value"]!.GetValue<uint>());
        Assert.Equal("-9223372036854775808", Member("LOW")["value"]!.GetValue<string>());
        Assert.Equal("18446744073709551615", Member("HIGH")["value"]!.GetValue<string>());
        Assert.Equal("a\"b\\c\n中文", Member("LABEL")["value"]!.GetValue<string>());
        Assert.Equal("", Member("EMPTY")["value"]!.GetValue<string>());
        Assert.True(Member("NONE").ContainsKey("value"));
        Assert.Null(Member("NONE")["value"]);
        Assert.False(Member("UNKNOWN").ContainsKey("value"));
        Assert.Equal("9007199254740993", Member("EXACT")["value"]!.GetValue<string>());
        var equivalent = await host.Tool("validate_native_declarations", new { source = source.Replace("0xFF0000FF", "4278190335"), expected = source });
        Assert.True(equivalent["valid"]!.GetValue<bool>(), equivalent.ToString());
        var changed = source.Replace("51615UL", "51614UL").Replace(" = null;", ";");
        var diff = await host.Tool("validate_native_declarations", new { source = changed, expected = source });
        Assert.Equal(2, diff["differences"]!.AsArray().Count);
    }

    [Fact]
    public async Task ExportedConstantValuesSurviveLookupAndComparison()
    {
        const string pi = "static const float64 PI = 3.141592653589793;";
        Assert.Contains(pi, Source);
        var source = Source.Replace(pi, pi + "\n    static const Boolean DISABLED = false;\n    static const Number LIMIT = Number.NEGATIVE_INFINITY;");
        Assert.Equal(source, await host.Text("generate_native_declarations", new { source }));
        var stats = await host.Tool("get_native_type", new { source, name = "Stats" });
        JsonNode Member(string name) => Assert.Single(stats["members"]!.AsArray(), m => m!["name"]!.ToString() == name)!;
        Assert.Equal(Math.PI, Member("PI")["value"]!.GetValue<double>());
        Assert.Equal(pi, Member("PI")["signature"]!.ToString());
        Assert.False(Member("DISABLED")["value"]!.GetValue<bool>());
        Assert.Equal("Number.NEGATIVE_INFINITY", Member("LIMIT")["value"]!.ToString());

        foreach (var actual in new[] { "static const float64 PI = 3;", "static const float64 PI;" })
        {
            var diff = await host.Tool("validate_native_declarations", new { source = Source.Replace(pi, actual), expected = Source });
            var change = Assert.Single(diff["differences"]!.AsArray())!;
            Assert.Equal(pi, change["expected"]!.ToString());
            Assert.Equal(actual, change["actual"]!.ToString());
        }
    }

    [Fact]
    public async Task TextMatchesHostAndCompilesAgainstSelectedTypes()
    {
        var reverse = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(StatsSupport), typeof(Vec2)));
        Assert.Equal(Source, reverse.Compiler.GenerateNativeDeclarations());
        var source = await host.Text("generate_native_declarations", new { source = Source });
        Assert.Equal(Options.Compiler.GenerateNativeDeclarations(), source);
        Assert.Contains("constructor(float64 x, float64 y);", source);
        Assert.Contains("static func restCount(...values) float64;", source);
        Assert.DoesNotContain("ScriptContext", source);
        var memory = ScriptSources.Memory("mem://native/");
        memory.Add("global.as", "@global(); declare const APP_VERSION; declare type Action(arg) void;");
        memory.Add("native.global.as", source);
        memory.Add("main.as", "@module(TEST); export func run() Number { const Vec2 p = new Vec2(3,4); return p.length(); }");
        var engine = new AuroraEngine(Options.WithCompiler(c => c.SourceResolver = memory));
        await engine.BuildAsync("main.as");
        var check = await host.Tool("validate_native_declarations", new { source, expected = Source });
        Assert.True(check["valid"]!.GetValue<bool>(), check.ToString());
    }

    [Fact]
    public async Task WorkspaceChecksDuplicatesAcrossGlobalFiles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var rootDirectory = directory.FullName;
            var manual = Path.Combine(rootDirectory, "global.as");
            const string globals = "@global(); declare const APP_VERSION;";
            File.WriteAllText(manual, globals);
            File.WriteAllText(Path.Combine(rootDirectory, "main.as"), "@module(TEST); export func run(){ return APP_VERSION; }");
            await host.Tool("generate_native_declarations", new { source = Source, outputPath = rootDirectory });
            Assert.Equal(globals, File.ReadAllText(manual));
            Assert.True(File.Exists(Path.Combine(rootDirectory, "native.global.as")));
            var types = await host.Tool("get_native_type", new { rootDirectory });
            Assert.Equal(["Stats", "Vec2"], types["types"]!.AsArray().Select(t => t!.ToString()));
            Assert.Equal(Source, await host.Text("generate_native_declarations", new { rootDirectory }));
            var check = await host.Tool("build_workspace", new { rootDirectory });
            Assert.True(check["success"]!.GetValue<bool>(), check.ToString());
            File.AppendAllText(manual, "\ndeclare type Vec2 { Number x; }");
            var duplicate = await host.Tool("validate_native_declarations", new { rootDirectory });
            Assert.False(duplicate["valid"]!.GetValue<bool>());
            var conflict = await host.Tool("build_workspace", new { rootDirectory });
            Assert.False(conflict["success"]!.GetValue<bool>());
            Assert.Contains("Duplicate global declaration 'Vec2'", conflict["diagnostics"]![0]!["message"]!.ToString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task ManualCommentsAndStructuredTagsShareOneMemberDescription()
    {
        const string source = """
            @global();
            // Manual type.
            declare type Sample {
                // Read a value.
                /// @param input Sample input.
                static func read(Number input) Number; // Measured in seconds.
                // Detached.

                var Number rate;
            }
            """;
        var type = await host.Tool("get_native_type", new { source, name = "Sample" });
        Assert.Equal("Manual type.", type["description"]!.ToString());
        var read = type["members"]![0]!;
        Assert.Equal("Read a value.\nMeasured in seconds.", read["description"]!.ToString());
        Assert.Equal("Sample input.", read["parameters"]![0]!["description"]!.ToString());
        Assert.Null(type["members"]![1]!["description"]);
    }

    [Fact]
    public async Task LookupReportsOnlySelectedTypesAndVisibleParameters()
    {
        var list = await host.Tool("get_native_type", new { source = Source });
        Assert.Equal(["Stats", "Vec2"], list["types"]!.AsArray().Select(t => t!.ToString()));
        var vec = await host.Tool("get_native_type", new { source = Source, name = "Vec2" });
        Assert.Equal("Two-dimensional vector.", vec["description"]!.ToString());
        var lengths = vec["members"]!.AsArray().Where(m => m!["name"]!.ToString() == "length").ToArray();
        Assert.Equal(2, lengths.Length);
        Assert.Single(lengths, m => m!["isStatic"]!.GetValue<bool>());
        var stats = await host.Tool("get_native_type", new { source = Source, name = "Stats" });
        JsonNode Member(string name) => stats["members"]!.AsArray().Single(m => m!["name"]!.ToString() == name)!;
        Assert.Contains("arithmetic mean", Member("mean")["description"]!.ToString());
        Assert.Equal("First value.", Member("mean")["parameters"]![0]!["description"]!.ToString());
        Assert.Equal("The midpoint of the two values.", Member("mean")["returns"]!.ToString());
        Assert.Empty(Member("hasEngine")["parameters"]!.AsArray());
        Assert.Single(Member("sameThis")["parameters"]!.AsArray());
        Assert.True(Member("restCount")["parameters"]![0]!["rest"]!.GetValue<bool>());
        Assert.Null(Member("echo")["type"]);
    }

    [Fact]
    public async Task ComparesContractsIndependentOfSpellingOrderAndOtherGlobals()
    {
        var source = Options.Compiler.GenerateNativeDeclarations()
            .Replace("var float64 x;", "float64 y;").Replace("var float64 y;", "float64 x;")
            .Replace("constructor(float64 x, float64 y);", "constructor(float64 a,float64 b);")
            + "\ndeclare func log(value);\ndeclare var total;\ndeclare type Action(arg) void;";
        var check = await host.Tool("validate_native_declarations", new { source, expected = Source });
        Assert.True(check["valid"]!.GetValue<bool>(), check.ToString());

        source = source.Replace("float64 y;", "const float64 y;").Replace("func length() float64;", "func size() float64;")
            .Replace("...values", "values").Replace("float64 a,float64 b", "float64 a,String b")
            .Replace("static func length(float64 x, float64 y) float64;", "static func length(float64 x, float64 y) String;")
            + "\ndeclare type Extra {}";
        var result = await host.Tool("validate_native_declarations", new { source, expected = Source });
        Assert.False(result["valid"]!.GetValue<bool>());
        var changes = result["differences"]!.AsArray();
        Assert.Contains(changes, c => c!["kind"]!.ToString() == "extraType" && c["type"]!.ToString() == "Extra");
        Assert.Contains(changes, c => c!["kind"]!.ToString() == "missingMember" && c["member"]!.ToString() == "length");
        Assert.Contains(changes, c => c!["kind"]!.ToString() == "extraMember" && c["member"]!.ToString() == "size");
        foreach (var member in new[] { "constructor", "length", "y", "restCount", "restAfter" })
        {
            var diff = Assert.Single(changes, c => c!["kind"]!.ToString() == "signatureMismatch" && c["member"]!.ToString() == member)!;
            Assert.NotEqual(diff["expected"]!.ToString(), diff["actual"]!.ToString());
            Assert.True(diff["lineNumber"]!.GetValue<int>() > 0);
        }
    }

    [Theory]
    [InlineData("@module(TEST);")]
    [InlineData("@global(); declare type Vec2 {var x; var x;}")]
    [InlineData("@global(); declare type Vec2 {")]
    public async Task SyntaxErrorsDoNotReportSpuriousMissingMembers(string source)
    {
        var result = await host.Tool("validate_native_declarations", new { expected = Source, source });
        Assert.False(result["valid"]!.GetValue<bool>());
        Assert.NotEmpty(result["diagnostics"]!.AsArray());
        Assert.Empty(result["differences"]!.AsArray());
    }

    [Fact]
    public async Task ExplicitPathProducesIdempotentFilesAndRequiresOverwriteForChanges()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var sourcePath = Path.Combine(directory.FullName, "host.as");
            var outputPath = Path.Combine(directory.FullName, "scripts", "native.global.as");
            File.WriteAllText(sourcePath, Source);
            var created = await host.Tool("generate_native_declarations", new { sourcePath, outputPath });
            Assert.True(created["changed"]!.GetValue<bool>());
            Assert.Equal(Options.Compiler.GenerateNativeDeclarations(), File.ReadAllText(outputPath));
            var repeat = await host.Tool("generate_native_declarations", new { sourcePath, outputPath = Path.GetDirectoryName(outputPath) });
            Assert.Equal(outputPath, repeat["outputPath"]!.ToString());
            Assert.False(repeat["changed"]!.GetValue<bool>());
            File.WriteAllText(outputPath, "@global();");
            var check = await host.Tool("validate_native_declarations", new { expectedPath = sourcePath, sourcePath = outputPath });
            Assert.Equal(2, check["differences"]!.AsArray().Count);
            await Invalid(new { sourcePath, outputPath });
            Assert.Equal("@global();", File.ReadAllText(outputPath));
            await host.Tool("generate_native_declarations", new { sourcePath, outputPath, overwrite = true });
            var valid = await host.Tool("validate_native_declarations", new { expectedPath = sourcePath, sourcePath = outputPath });
            Assert.True(valid["valid"]!.GetValue<bool>());
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(outputPath)!));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task RejectsIncompleteOrUnsafeInputs()
    {
        await Invalid(new { });
        await Invalid(new { source = Source, sourcePath = "host.as" });
        await Invalid(new { source = Source, rootDirectory = Path.GetTempPath() });
        await Invalid(new { source = Source, outputPath = "relative.as" });
        await Invalid(new { source = Source, outputPath = Path.Combine(Path.GetTempPath(), "invalid.txt") });
        await Invalid(new { source = "@module(TEST);" });
        await Invalid(new { source = "@global(); declare type Invalid {" });
        var empty = EngineOptions.Default.Compiler.GenerateNativeDeclarations();
        Assert.Equal("@global();\n", await host.Text("generate_native_declarations", new { source = empty }));
    }

    private Task<JsonNode> Invalid(object arguments) => host.Request("tools/call",
        new { name = "aurora_generate_native_declarations", arguments }, expectError: true);
}
