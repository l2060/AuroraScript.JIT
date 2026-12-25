using AuroraScript.LanguageServer;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Features.SemanticTokens;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.LanguageServer.Tests;

public sealed class AuroraLanguageServerTests
{
    [Theory]
    [InlineData("syntax")]
    [InlineData("null-operators")]
    [InlineData("switch")]
    [InlineData("loops")]
    [InlineData("destructuring")]
    [InlineData("bitwise-assignment")]
    [InlineData("rethrow")]
    public async Task VisualStudioAcceptsPublishedSyntaxExamples(string topic)
    {
        using var server = AuroraLanguageServerFactory.CreateDefault(visualStudio: true);
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "syntax-examples", topic + ".as"));
        var result = await DidOpen(server, source);
        Assert.Empty(PublishedDiagnostics(result, TestUri));
    }

    [Fact]
    public void EmbeddedRuntimeApiMetadataLoads()
    {
        using var stream = typeof(AuroraLanguageServerFactory).Assembly.GetManifestResourceStream(
            AuroraLanguageServerFactory.RuntimeApiResourceName);
        Assert.NotNull(stream);

        var catalog = BuiltinApiLoader.Load(stream);

        Assert.True(catalog.TryGetGlobal("Math", out var math));
        Assert.True(math.TryGetMember("abs", out var abs));
        Assert.Equal("number", abs.ReturnType);
        Assert.True(catalog.TryGetModule("fs", out var fileSystem));
        Assert.True(fileSystem.TryGetMember("readText", out _));
        Assert.True(catalog.TryGetModule("http", out var http));
        Assert.True(http.TryGetMember("getAsync", out _));
    }

    [Fact]
    public void DefaultBuiltinCatalogFallsBackToEmbeddedRuntimeApiMetadata()
    {
        var catalog = AuroraLanguageServerFactory.LoadDefaultBuiltinCatalog(() => null);

        Assert.True(catalog.TryGetGlobal("Math", out var math));
        Assert.True(math.TryGetMember("abs", out var abs));
        Assert.Equal("number", abs.ReturnType);
    }

    [Fact]
    public async Task InitializeReturnsCoreCapabilities()
    {
        var server = CreateServer();
        var result = await server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject()
        });

        Assert.NotNull(result.Response);
        var capabilities = result.Response!.Result!.AsObject()["capabilities"]!.AsObject();
        Assert.True(capabilities["hoverProvider"]!.GetValue<bool>());
        Assert.NotNull(capabilities["completionProvider"]);
        Assert.NotNull(capabilities["signatureHelpProvider"]);
        Assert.True(capabilities["renameProvider"]!.GetValue<bool>());
        Assert.True(capabilities["documentFormattingProvider"]!.GetValue<bool>());
        Assert.True(capabilities["codeActionProvider"]!.GetValue<bool>());
        Assert.NotNull(capabilities["semanticTokensProvider"]);
    }

    [Theory]
    [InlineData("first arr[0]")]
    [InlineData("first arr [0]")]
    [InlineData("first (arr[0])")]
    [InlineData("result value - 1")]
    public async Task VisualStudioOffersPreferredTDocTypeEditAndDropsStaleActions(string member)
    {
        using var server = AuroraLanguageServerFactory.CreateDefault(visualStudio: true);
        var source = "func f(Int32Array arr, Number value) { return tdoc { readonly " + member + " }; }";
        var notification = await DidOpen(server, source);
        var diagnostic = Assert.Single(PublishedDiagnostics(notification, TestUri))!;
        Assert.Equal("AS2109", diagnostic["code"]!.GetValue<string>());
        Assert.Equal(1, diagnostic["severity"]!.GetValue<int>());
        var offset = source.IndexOf(member, StringComparison.Ordinal);
        var actions = await Actions(offset + 2, "quickfix");
        Assert.Equal(2, actions.Count);
        Assert.True(actions[0]!["isPreferred"]!.GetValue<bool>());
        Assert.Equal("quickfix", actions[0]!["kind"]!.GetValue<string>());
        var edit = Assert.Single(actions[0]!["edit"]!["changes"]![TestUri]!.AsArray())!;
        Assert.Equal("Number ", edit["newText"]!.GetValue<string>());
        Assert.Equal(offset, edit["range"]!["start"]!["character"]!.GetValue<int>());
        Assert.Equal(offset, edit["range"]!["end"]!["character"]!.GetValue<int>());
        Assert.Empty(await Actions(0, "quickfix"));
        Assert.Empty(await Actions(offset, "refactor"));
        var changed = await DidChange(server, TestUri, source.Insert(offset, edit["newText"]!.GetValue<string>()), 2);
        Assert.Empty(PublishedDiagnostics(changed, TestUri));
        Assert.Empty(await Actions(offset, "quickfix"));

        async Task<JsonArray> Actions(int column, string kind)
        {
            var position = new JsonObject { ["line"] = 0, ["character"] = column };
            var response = await server.HandleAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 5, ["method"] = "textDocument/codeAction",
                ["params"] = new JsonObject
                {
                    ["textDocument"] = new JsonObject { ["uri"] = TestUri },
                    ["range"] = new JsonObject { ["start"] = position, ["end"] = position.DeepClone() },
                    ["context"] = new JsonObject
                    {
                        ["only"] = new JsonArray(kind), ["diagnostics"] = new JsonArray(diagnostic.DeepClone())
                    }
                }
            });
            return response.Response!.Result!.AsArray();
        }
    }

    [Fact]
    public async Task DidOpenPublishesReadonlyBuiltinDiagnostics()
    {
        var server = CreateServer();
        var result = await DidOpen(server,
            """
            @module(TEST);
            export func run() {
                Math.PI = 1;
            }
            """);

        var notification = Assert.Single(result.Notifications);
        Assert.Equal("textDocument/publishDiagnostics", notification.Method);
        var diagnostics = notification.Parameters["diagnostics"]!.AsArray();
        var diagnosticNode = Assert.Single(diagnostics);
        Assert.NotNull(diagnosticNode);
        var diagnostic = diagnosticNode!.AsObject();
        Assert.Equal("AURORA-BUILTIN-READONLY", diagnostic["code"]!.GetValue<string>());
        Assert.Contains("Math.PI", diagnostic["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DidOpenRecognizesBuiltinFileSystemImport()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            import fs from 'fs';
            export func run(path) {
                return fs.readText(path);
            }
            """;

        var result = await DidOpen(server, source);

        Assert.Empty(PublishedDiagnostics(result, TestUri));
    }

    [Fact]
    public async Task DependencyDocumentChangesRefreshReferencingDiagnostics()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-diagnostics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var libPath = Path.Combine(root, "lib.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            var libUri = new Uri(libPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                import lib from './lib';
                export func run() {
                    return lib.value;
                }
                """;
            const string lib = "@module(LIB); export const value = 42;";

            var missingResult = await DidOpen(server, mainUri, main);
            var missingDiagnostics = PublishedDiagnostics(missingResult, mainUri);
            var missingDiagnostic = Assert.Single(missingDiagnostics);
            Assert.Contains("Import file not found", missingDiagnostic!.AsObject()["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

            var resolvedResult = await DidOpen(server, libUri, lib);
            Assert.Empty(PublishedDiagnostics(resolvedResult, mainUri));
            Assert.Empty(PublishedDiagnostics(resolvedResult, libUri));

            var missingAgainResult = await DidClose(server, libUri);
            Assert.Empty(PublishedDiagnostics(missingAgainResult, libUri));
            var missingAgainDiagnostics = PublishedDiagnostics(missingAgainResult, mainUri);
            var missingAgainDiagnostic = Assert.Single(missingAgainDiagnostics);
            Assert.Contains("Import file not found", missingAgainDiagnostic!.AsObject()["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HoverReturnsBuiltinMemberMarkdown()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            export func run() {
                return Math.abs(-1);
            }
            """;
        await DidOpen(server, source);

        var result = await Request(server, 2, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "abs")
        });

        var hover = result.Response!.Result!.AsObject();
        var contents = hover["contents"]!.AsObject();
        Assert.Equal("markdown", contents["kind"]!.GetValue<string>());
        var value = contents["value"]!.GetValue<string>();
        Assert.Contains("```aurorascript", value, StringComparison.Ordinal);
        Assert.Contains("static func abs(Number value) Number", value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HoverPublishesClassifiedContentForVisualStudio()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            export func run() {
                return Math.abs(-1);
            }
            """;
        await DidOpen(server, source);

        var result = await Request(server, 2, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "abs")
        });

        var rawContent = result.Response!.Result!.AsObject()["_vs_rawContent"]!.AsObject();
        Assert.Equal("ContainerElement", rawContent["_vs_type"]!.GetValue<string>());
        Assert.Equal(1, rawContent["Style"]!.GetValue<int>());

        var elements = rawContent["Elements"]!.AsArray();
        Assert.NotEmpty(elements);

        var runs = elements[0]!.AsObject()["Runs"]!.AsArray();
        Assert.Equal("ClassifiedTextElement", elements[0]!.AsObject()["_vs_type"]!.GetValue<string>());

        var text = new StringBuilder();
        var classifications = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            var entry = run!.AsObject();
            Assert.Equal("ClassifiedTextRun", entry["_vs_type"]!.GetValue<string>());
            var runText = entry["Text"]!.GetValue<string>();
            text.Append(runText);
            classifications[runText] = entry["ClassificationTypeName"]!.GetValue<string>();
        }

        Assert.DoesNotContain("```", text.ToString(), StringComparison.Ordinal);
        Assert.Equal("keyword", classifications["declare"]);
        Assert.Equal("AuroraScript.Type", classifications["Math"]);
    }

    [Fact]
    public async Task VisualStudioShapeHoverClassifiesFieldsAndInlineMethods()
    {
        var server = AuroraLanguageServerFactory.CreateDefault(visualStudio: true);
        const string source = """
            @module(TEST);
            type point { int32 x; }
            export type AStar {
                int32 width;
                Float64Array costs;
                point start;
                func visit(uint32 index) int64;
                func clear() void;
            }
            func use(AStar astar) { return astar.width; }
            """;
        await DidOpen(server, source);
        var response = await Request(server, 2, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "AStar astar")
        });
        var result = response.Response!.Result!;
        var markdown = result["contents"]!["value"]!.GetValue<string>();
        Assert.Contains("func visit(uint32 index) int64;", markdown);
        Assert.Contains("func clear() void;", markdown);
        var classifications = new Dictionary<string, string>();
        foreach (var line in result["_vs_rawContent"]!["Elements"]!.AsArray())
        foreach (var run in line!["Runs"]!.AsArray())
            classifications[run!["Text"]!.GetValue<string>()] = run["ClassificationTypeName"]!.GetValue<string>();

        foreach (var name in new[] { "AStar", "int32", "Float64Array", "point", "uint32", "int64", "void" })
            Assert.Equal("AuroraScript.Type", classifications[name]);
        Assert.Equal("AuroraScript.FunctionCall", classifications["visit"]);
        Assert.Equal("identifier", classifications["width"]);
        Assert.Equal("identifier", classifications["index"]);
    }

    [Fact]
    public async Task HoverReturnsBuiltinOwnerAndMemberDeclarationMarkdown()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            export func run() {
                console.log("x");
            }
            """;
        await DidOpen(server, source);

        var ownerResult = await Request(server, 23, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "console")
        });
        var ownerValue = ownerResult.Response!.Result!.AsObject()["contents"]!.AsObject()["value"]!.GetValue<string>();
        Assert.Contains("declare type console;", ownerValue, StringComparison.Ordinal);
        Assert.DoesNotContain("console.log", ownerValue, StringComparison.Ordinal);

        var memberResult = await Request(server, 24, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "log")
        });
        var memberValue = memberResult.Response!.Result!.AsObject()["contents"]!.AsObject()["value"]!.GetValue<string>();
        Assert.Contains("static func log(...Object values) void", memberValue, StringComparison.Ordinal);
        Assert.DoesNotContain("readonly func", memberValue, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HoverReturnsScriptFunctionCommentsAtCallSite()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            // Adds two values.
            export func add(left, right) {
                return left + right;
            }
            export func run() {
                return add(1, 2);
            }
            """;
        await DidOpen(server, source);

        var result = await Request(server, 25, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = PositionOfLast(source, "add")
        });

        var contents = result.Response!.Result!.AsObject()["contents"]!.AsObject();
        Assert.Equal("markdown", contents["kind"]!.GetValue<string>());
        var value = contents["value"]!.GetValue<string>();
        Assert.Contains("```aurorascript", value, StringComparison.Ordinal);
        Assert.Contains("func add(left, right)", value, StringComparison.Ordinal);
        Assert.Contains("Adds two values.", value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NumericConstantHoverIncludesValueAndLocalizedMeaning()
    {
        var server = CreateServer();
        await Request(server, 21, "initialize", new JsonObject { ["locale"] = "zh-CN" });
        const string source = "@module(TEST); export func run() => float64.MIN_VALUE;";
        await DidOpen(server, source);
        var result = await Request(server, 22, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "MIN_VALUE")
        });
        var value = result.Response!.Result!["contents"]!["value"]!.GetValue<string>();
        Assert.Contains("float64 MIN_VALUE = -1.7976931348623157E+308", value);
        Assert.Contains("最小有限", value);
    }

    [Fact]
    public async Task InitializeLocaleControlsBuiltinHoverLanguage()
    {
        var server = CreateServer();
        await Request(server, 21, "initialize", new JsonObject
        {
            ["locale"] = "zh-CN"
        });
        const string source =
            """
            @module(TEST);
            export func run() {
                return String.fromCharCode(65);
            }
            """;
        await DidOpen(server, source);

        var result = await Request(server, 22, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "fromCharCode")
        });

        var hover = result.Response!.Result!.AsObject();
        var value = hover["contents"]!.AsObject()["value"]!.GetValue<string>();
        Assert.Contains("根据字符编码创建单字符字符串", value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompletionReturnsBuiltinMembers()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            export func run() {
                Math.
            }
            """;
        await DidOpen(server, source);

        var result = await Request(server, 3, "textDocument/completion", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = new JsonObject { ["line"] = 2, ["character"] = 9 }
        });

        var items = result.Response!.Result!.AsArray();
        Assert.Contains(items, node => node!.AsObject()["label"]!.GetValue<string>() == "abs");
        Assert.Contains(items, node => node!.AsObject()["label"]!.GetValue<string>() == "PI");
    }

    [Fact]
    public async Task NativeOverloadsReachSignatureHelpAndDefinition()
    {
        var server = CreateServer();
        const string globals = """
            @global();
            declare type Probe {
                static func pick(Number n) Number;
                static func pick(String s, Boolean exact = true) String;
            }
            """;
        const string main = """@module(TEST); export func run() { return Probe.pick("name"); }""";
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var globalUri = new Uri(Path.Combine(root, "native.global.as")).AbsoluteUri;
        var mainUri = new Uri(Path.Combine(root, "main.as")).AbsoluteUri;
        await DidOpen(server, globalUri, globals);
        await DidOpen(server, mainUri, main);
        var result = await Request(server, 4, "textDocument/signatureHelp", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = mainUri },
            ["position"] = Position(main, "name")
        });
        var help = result.Response!.Result!.AsObject();
        Assert.Equal(1, help["activeSignature"]!.GetValue<int>());
        Assert.Equal(2, help["signatures"]!.AsArray().Count);
        Assert.Contains("exact = true", help["signatures"]![1]!["label"]!.GetValue<string>());
        var definition = await Request(server, 5, "textDocument/definition", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = mainUri },
            ["position"] = Position(main, "pick")
        });
        var target = definition.Response!.Result!.AsObject();
        Assert.Equal(globalUri, target["uri"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(Position(globals, "pick(String"), target["range"]!["start"]));
    }

    [Fact]
    public async Task SignatureHelpReturnsActiveParameter()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            export func run() {
                return Math.pow(2, 3);
            }
            """;
        await DidOpen(server, source);

        var result = await Request(server, 4, "textDocument/signatureHelp", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "3")
        });

        var signatureHelp = result.Response!.Result!.AsObject();
        Assert.Equal(1, signatureHelp["activeParameter"]!.GetValue<int>());
        var signatureNode = Assert.Single(signatureHelp["signatures"]!.AsArray());
        Assert.NotNull(signatureNode);
        var signature = signatureNode!.AsObject();
        Assert.Equal("static func pow(Number x, Number y) Number", signature["label"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("costs[index]", "costs;", "Float64Array costs")]
    [InlineData("index] = cost", "index = x", "const int32 index")]
    [InlineData("cost; // element", "cost) Boolean", "Number cost")]
    [InlineData("uniformCost =", "uniformCost;", "Boolean uniformCost")]
    [InlineData("minCost)", "minCost;", "Number minCost")]
    [InlineData("minCost =", "minCost;", "Number minCost")]
    [InlineData("cost; // field", "cost) Boolean", "Number cost")]
    [InlineData("astar.minCost =", "astar, int32", "AStar astar")]
    public async Task ResolvesBothSidesOfMemberAndElementAssignments(string use, string declaration, string signature)
    {
        const string source = """
            @module(TEST);
            type AStar { Float64Array costs; Boolean uniformCost; Number minCost; }
            export func setCost(AStar astar, int32 x, Number cost) Boolean {
                const int32 index = x;
                if (index < 0 || cost <= 0) { return false; }
                astar.costs[index] = cost; // element
                astar.uniformCost = false;
                if (cost < astar.minCost) {
                    astar.minCost = cost; // field
                }
                return true;
            }
            """;
        await AssertDefinitionAndHover(source, use, declaration, signature);
    }

    [Theory]
    [InlineData("canWalk) {", "canWalk) Boolean", "Boolean canWalk")]
    [InlineData("index] = 1", "index = toIndex", "const int32 index")]
    [InlineData("index] = 0", "index = toIndex", "const int32 index")]
    [InlineData("walkable[index]", "walkable;", "Int32Array walkable")]
    [InlineData("astar.walkable", "astar, int32 x, int32 y, Boolean", "AStar astar")]
    [InlineData("width: width", "width;", "int32 width")]
    [InlineData("width, walkable:", "width) AStar", "int32 width")]
    public async Task ResolvesAndDocumentsTypedInitializersAndBranches(string use, string declaration, string signature)
    {
        const string source = """
            @module(TEST);
            type AStar { int32 width; Int32Array walkable; }
            func create(int32 width) AStar {
                return new AStar { width: width, walkable: new Int32Array(width) };
            }
            func toIndex(AStar astar, int32 x, int32 y) int32 { return y * astar.width + x; }
            export func setWalkable(AStar astar, int32 x, int32 y, Boolean canWalk) Boolean {
                const int32 index = toIndex(astar, x, y);
                if (index < 0) { return false; }
                if (canWalk) {
                    astar.walkable[index] = 1;
                } else {
                    astar.walkable[index] = 0;
                }
                return true;
            }
            """;
        await AssertDefinitionAndHover(source, use, declaration, signature);
    }

    private static async Task AssertDefinitionAndHover(string source, string use, string declaration, string signature)
    {
        var server = CreateServer();
        await DidOpen(server, source);
        var definition = await Request(server, 2, "textDocument/definition", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = PositionOfLast(source, use)
        });
        var location = Assert.IsType<JsonObject>(definition.Response!.Result);
        Assert.True(JsonNode.DeepEquals(Position(source, declaration), location["range"]!["start"]));

        var hover = await Request(server, 3, "textDocument/hover", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = PositionOfLast(source, use)
        });
        var result = Assert.IsType<JsonObject>(hover.Response!.Result);
        Assert.True(JsonNode.DeepEquals(PositionOfLast(source, use), result["range"]!["start"]));
        Assert.Contains(signature, result["contents"]!["value"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Row active", "Row {")]
    [InlineData("Apply callback", "Apply(")]
    [InlineData("Row input", "Row {")]
    [InlineData("Row;", "Row {")]
    [InlineData("run(active)", "run(Row")]
    public async Task DefinitionResolvesTypedBindingsAndMethodSignatures(string use, string declaration)
    {
        const string source = """
            @module(TEST);
            type Row { Number id; }
            type Apply(Row item) Row;
            type Job { func run(Row input) Row; }
            var Row active = null;
            export func start(Job job) {
                const Apply callback = job.run;
                return job.run(active);
            }
            """;
        var server = CreateServer();
        var uri = new Uri(Path.Combine(Path.GetTempPath(), "typed navigation", "test.as")).AbsoluteUri;
        await DidOpen(server, uri, source);
        var response = await Request(server, 2, "textDocument/definition", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["position"] = PositionOfLast(source, use)
        });
        var location = Assert.IsType<JsonObject>(response.Response!.Result);
        Assert.Equal(uri, location["uri"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(Position(source, declaration), location["range"]!["start"]));
    }

    [Fact]
    public async Task DefinitionReturnsImportedModuleMemberLocation()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var libPath = Path.Combine(root, "lib.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            var libUri = new Uri(libPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                import lib from './lib';
                export func run() {
                    return lib.value;
                }
                """;
            const string lib = "@module(LIB); export const value = 42;";
            File.WriteAllText(libPath, lib);
            await DidOpen(server, libUri, lib);
            await DidOpen(server, mainUri, main);

            var result = await Request(server, 5, "textDocument/definition", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value")
            });

            var location = result.Response!.Result!.AsObject();
            Assert.Equal(libUri, location["uri"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task VisualStudioDefinitionsOpenLocalAndReadOnlyBuiltinFiles()
    {
        var server = AuroraLanguageServerFactory.CreateDefault(visualStudio: true);
        const string source = "@module(TEST); func f() { var n = 3; return Math.abs(n); }";
        await DidOpen(server, source);

        async Task<JsonObject> Definition(string uri, string text, string target)
        {
            var response = await Request(server, 53, "textDocument/definition", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = Position(text, target)
            });
            return response.Response!.Result!.AsObject();
        }

        var local = await Definition(TestUri, source, "n);");
        Assert.True(JsonNode.DeepEquals(Position(source, "n ="), local["range"]!["start"]));
        var math = await Definition(TestUri, source, "abs");
        var uri = new Uri(math["uri"]!.GetValue<string>());
        Assert.True(uri.IsFile);
        Assert.Equal("Math.as", Path.GetFileName(uri.LocalPath));
        Assert.True(File.GetAttributes(uri.LocalPath).HasFlag(FileAttributes.ReadOnly));
        var text = File.ReadAllText(uri.LocalPath);
        Assert.Contains("static func abs(Number value)", text);
        var open = await DidOpen(server, uri.AbsoluteUri, text);
        Assert.Empty(open.Notifications);
        var number = await Definition(uri.AbsoluteUri, text, "Number");
        var numberPath = new Uri(number["uri"]!.GetValue<string>()).LocalPath;
        Assert.Equal("Number.as", Path.GetFileName(numberPath));
        Assert.Contains("declare type Number", File.ReadAllText(numberPath));
    }

    [Fact]
    public void VisualStudioSkipsNumbersBeforeEncodingSemanticTokenDeltas()
    {
        var tokens = new SemanticTokensResult(new[]
        {
            new SemanticToken(1, 2, 1, AuroraSemanticTokenTypes.Variable, 0),
            new SemanticToken(2, 3, 1, AuroraSemanticTokenTypes.Number, 0),
            new SemanticToken(2, 8, 1, AuroraSemanticTokenTypes.Variable, 0)
        });
        var data = AuroraScript.LanguageServer.Protocol.LspMapper.SemanticTokens(tokens, omitNumbers: true)["data"]!.AsArray();
        Assert.Equal(10, data.Count);
        Assert.Equal(1, data[5]!.GetValue<int>());
        Assert.Equal(8, data[6]!.GetValue<int>());
    }

    [Fact]
    public async Task DefinitionReturnsBuiltinVirtualDocumentLocation()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            export func run() {
                return Math.abs(-1);
            }
            """;
        await DidOpen(server, source);

        var definitionResult = await Request(server, 53, "textDocument/definition", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["position"] = Position(source, "abs")
        });

        var location = definitionResult.Response!.Result!.AsObject();
        var uri = location["uri"]!.GetValue<string>();
        Assert.Equal("aurora-builtin:/Math.as", uri);

        var documentResult = await Request(server, 54, "aurora/builtinDocument", new JsonObject
        {
            ["uri"] = uri
        });

        var document = documentResult.Response!.Result!.AsObject();
        Assert.Equal("aurora", document["languageId"]!.GetValue<string>());
        var text = document["text"]!.GetValue<string>();
        Assert.Contains("static func abs(Number value) Number", text, StringComparison.Ordinal);
        Assert.Contains("static const Number PI", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DefinitionReturnsBuiltinTypeReferenceLocationInsideVirtualDocument()
    {
        var server = CreateServer();
        var documentResult = await Request(server, 55, "aurora/builtinDocument", new JsonObject
        {
            ["uri"] = "aurora-builtin:/Math.as"
        });
        var text = documentResult.Response!.Result!.AsObject()["text"]!.GetValue<string>();

        var definitionResult = await Request(server, 56, "textDocument/definition", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = "aurora-builtin:/Math.as" },
            ["position"] = Position(text, "Number")
        });

        var location = definitionResult.Response!.Result!.AsObject();
        Assert.Equal("aurora-builtin:/Number.as", location["uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task DefinitionUsesOpenWorkspaceDocumentsWithoutDiskFile()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-memory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var libPath = Path.Combine(root, "lib.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            var libUri = new Uri(libPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                import lib from './lib';
                export func run() {
                    return lib.value;
                }
                """;
            const string lib = "@module(LIB); export const value = 42;";
            await DidOpen(server, libUri, lib);
            await DidOpen(server, mainUri, main);

            var result = await Request(server, 50, "textDocument/definition", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value")
            });

            var location = result.Response!.Result!.AsObject();
            Assert.Equal(libUri, location["uri"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DidChangeInvalidatesImportedDefinitionLocation()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-change-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var libPath = Path.Combine(root, "lib.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            var libUri = new Uri(libPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                import lib from './lib';
                export func run() {
                    return lib.value;
                }
                """;
            const string firstLib = "@module(LIB); export const value = 1;";
            const string secondLib =
                """
                @module(LIB);
                export const other = 1;
                export const value = 2;
                """;
            await DidOpen(server, libUri, firstLib);
            await DidOpen(server, mainUri, main);

            var firstResult = await Request(server, 51, "textDocument/definition", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value")
            });

            await DidChange(server, libUri, secondLib, version: 2);
            var secondResult = await Request(server, 52, "textDocument/definition", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value")
            });

            Assert.Equal(0, LocationStartLine(firstResult.Response!.Result!));
            Assert.Equal(2, LocationStartLine(secondResult.Response!.Result!));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("func f(o){var {x:item}=o;return item;} func g(item){return item;}", "item", 2)]
    [InlineData("func f(o){var [item]=o;return item;}", "item", 2)]
    [InlineData("var {item}={item:1}; func f(){return item;}", "item", 2)]
    [InlineData("type P{Number item;} func f(){var p=new P{item:1};return p.item;}", "item", 3)]
    public async Task DocumentHighlightUsesBindings(string text, string symbol, int expected)
    {
        var server = CreateServer();
        var uri = new Uri(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".as")).AbsoluteUri;
        await DidOpen(server, uri, text);
        var response = await Request(server, 12, "textDocument/documentHighlight", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["position"] = Position(text, symbol)
        });
        var highlights = response.Response!.Result!.AsArray();
        Assert.Equal(expected, highlights.Count);
        foreach (var item in highlights)
        {
            var range = item!["range"]!;
            int start = range["start"]!["character"]!.GetValue<int>();
            int end = range["end"]!["character"]!.GetValue<int>();
            Assert.Equal(symbol, text[start..end]);
            Assert.True(!text.Contains("func g") || start < text.IndexOf("func g", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ReferencesReturnsImportedExportLocations()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-ref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var libPath = Path.Combine(root, "lib.as");
            var otherPath = Path.Combine(root, "other.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            var libUri = new Uri(libPath).AbsoluteUri;
            var otherUri = new Uri(otherPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                import lib from './lib';
                export func run() { return lib.value; }
                """;
            const string lib = "@module(LIB); export const value = 42;";
            const string other =
                """
                @module(OTHER);
                import lib from './lib';
                export func run() { return lib.value; }
                """;
            File.WriteAllText(libPath, lib);
            await DidOpen(server, libUri, lib);
            await DidOpen(server, mainUri, main);
            await DidOpen(server, otherUri, other);

            var result = await Request(server, 6, "textDocument/references", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value"),
                ["context"] = new JsonObject { ["includeDeclaration"] = true }
            });

            var highlights = await Request(server, 7, "textDocument/documentHighlight", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value")
            });
            Assert.Single(highlights.Response!.Result!.AsArray());
            var locations = result.Response!.Result!.AsArray();
            Assert.Equal(3, locations.Count);
            Assert.Contains(locations, node => node!.AsObject()["uri"]!.GetValue<string>() == libUri);
            Assert.Contains(locations, node => node!.AsObject()["uri"]!.GetValue<string>() == mainUri);
            Assert.Contains(locations, node => node!.AsObject()["uri"]!.GetValue<string>() == otherUri);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ReferencesUseInitializeWorkspaceRootForDiskFiles()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-root-ref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var libPath = Path.Combine(root, "lib.as");
            var otherPath = Path.Combine(root, "other.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            var libUri = new Uri(libPath).AbsoluteUri;
            var otherUri = new Uri(otherPath).AbsoluteUri;
            const string lib = "@module(LIB); export const value = 42;";
            const string main =
                """
                @module(MAIN);
                import lib from './lib';
                export func run() { return lib.value; }
                """;
            const string other =
                """
                @module(OTHER);
                import shared from './lib';
                export func run() { return shared.value; }
                """;
            File.WriteAllText(libPath, lib);
            File.WriteAllText(mainPath, main);
            File.WriteAllText(otherPath, other);

            await Request(server, 61, "initialize", new JsonObject
            {
                ["rootUri"] = new Uri(root).AbsoluteUri
            });
            await DidOpen(server, mainUri, main);

            var result = await Request(server, 62, "textDocument/references", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value"),
                ["context"] = new JsonObject { ["includeDeclaration"] = true }
            });

            var locations = result.Response!.Result!.AsArray();
            Assert.Equal(3, locations.Count);
            Assert.Contains(locations, node => node!.AsObject()["uri"]!.GetValue<string>() == libUri);
            Assert.Contains(locations, node => node!.AsObject()["uri"]!.GetValue<string>() == mainUri);
            Assert.Contains(locations, node => node!.AsObject()["uri"]!.GetValue<string>() == otherUri);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RenameReturnsWorkspaceEditForImportedExport()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-rename-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var libPath = Path.Combine(root, "lib.as");
            var otherPath = Path.Combine(root, "other.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            var libUri = new Uri(libPath).AbsoluteUri;
            var otherUri = new Uri(otherPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                import lib from './lib';
                export func run() { return lib.value; }
                """;
            const string lib = "@module(LIB); export const value = 42;";
            const string other =
                """
                @module(OTHER);
                import lib from './lib';
                export func run() { return lib.value; }
                """;
            File.WriteAllText(libPath, lib);
            await DidOpen(server, libUri, lib);
            await DidOpen(server, mainUri, main);
            await DidOpen(server, otherUri, other);

            var result = await Request(server, 7, "textDocument/rename", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri },
                ["position"] = Position(main, "value"),
                ["newName"] = "total"
            });

            var edit = result.Response!.Result!.AsObject();
            var changes = edit["changes"]!.AsObject();
            Assert.True(changes.ContainsKey(libUri));
            Assert.True(changes.ContainsKey(mainUri));
            Assert.True(changes.ContainsKey(otherUri));
            Assert.Equal("total", changes[mainUri]!.AsArray()[0]!.AsObject()["newText"]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SemanticTokensReturnsEncodedTokenData()
    {
        var server = CreateServer();
        const string source =
            """
            @module(TEST);
            export func run(value) {
                const total = value + 10;
                return `total: ${total}`;
            }
            """;
        await DidOpen(server, source);

        var result = await Request(server, 8, "textDocument/semanticTokens/full", new JsonObject
        {
            ["textDocument"] = TextDocument()
        });

        var semanticTokens = result.Response!.Result!.AsObject();
        var data = semanticTokens["data"]!.AsArray();
        Assert.NotEmpty(data);
        Assert.Equal(0, data.Count % 5);
    }

    [Fact]
    public async Task VisualStudioClassifiesBothIndexSpellingsTheSameBeforeAndAfterFixing()
    {
        using var server = AuroraLanguageServerFactory.CreateDefault(visualStudio: true);
        const string source = "func f(Int32Array arr) { return tdoc { first arr[0], first arr [0] }; }";
        var opened = await DidOpen(server, source);
        Assert.Equal(2, PublishedDiagnostics(opened, TestUri).Count);
        var tokens = await ReadTokens();
        foreach (var offset in new[] { source.IndexOf("first", StringComparison.Ordinal), source.LastIndexOf("first", StringComparison.Ordinal) })
        {
            Assert.Equal(AuroraSemanticTokenTypes.Type, tokens[offset]);
            Assert.Equal(AuroraSemanticTokenTypes.MapKey, tokens[offset + "first ".Length]);
        }

        const string fixedSource = "func f(Int32Array arr) { return tdoc { Number first arr[0], Number second arr [0] }; }";
        var changed = await DidChange(server, TestUri, fixedSource, 2);
        Assert.Empty(PublishedDiagnostics(changed, TestUri));
        tokens = await ReadTokens();
        Assert.Equal(AuroraSemanticTokenTypes.MapKey, tokens[fixedSource.IndexOf("first", StringComparison.Ordinal)]);
        Assert.Equal(AuroraSemanticTokenTypes.MapKey, tokens[fixedSource.IndexOf("second", StringComparison.Ordinal)]);

        async Task<System.Collections.Generic.Dictionary<int, int>> ReadTokens()
        {
            var response = await Request(server, 82, "textDocument/semanticTokens/full", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = TestUri }
            });
            var data = response.Response!.Result!.AsObject()["data"]!.AsArray();
            var tokensByColumn = new System.Collections.Generic.Dictionary<int, int>();
            int column = 0;
            for (int i = 0; i < data.Count; i += 5)
            {
                Assert.Equal(0, data[i]!.GetValue<int>());
                column += data[i + 1]!.GetValue<int>();
                tokensByColumn.Add(column, data[i + 3]!.GetValue<int>());
            }
            return tokensByColumn;
        }
    }

    [Fact]
    public async Task SemanticTokensSupportStandaloneTDocDocuments()
    {
        var server = CreateServer();
        const string uri = "file:///D:/workspace/config.tdoc";
        const string source = "Object { readonly String id \"UX01\", count -1, }";
        await DidOpen(server, uri, source);

        var result = await Request(server, 81, "textDocument/semanticTokens/full", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri }
        });

        var tokenTypes = SemanticTokenTypes(result.Response!.Result!.AsObject()["data"]!.AsArray());
        Assert.Contains(AuroraSemanticTokenTypes.Type, tokenTypes);
        Assert.Contains(AuroraSemanticTokenTypes.MapKey, tokenTypes);
        Assert.Contains(AuroraSemanticTokenTypes.Keyword, tokenTypes);
        Assert.Contains(AuroraSemanticTokenTypes.Number, tokenTypes);
    }

    [Fact]
    public async Task SemanticTokensUseStartupWorkspaceDeclareDeclarations()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-declare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mainPath = Path.Combine(root, "main.as");
            var globalsPath = Path.Combine(root, "globals.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                export func run() {
                    INPUT_NUMBER("title", "label", "number", null);
                    return APP_VERSION;
                }
                """;
            const string globals =
                """
                @global();
                declare const APP_VERSION;
                declare func INPUT_NUMBER(title, label, type, callback);
                """;
            File.WriteAllText(mainPath, main);
            File.WriteAllText(globalsPath, globals);

            await Request(server, 91, "initialize", new JsonObject
            {
                ["rootUri"] = new Uri(root).AbsoluteUri
            });

            var result = await Request(server, 92, "textDocument/semanticTokens/full", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri }
            });

            var tokenTypes = SemanticTokenTypes(result.Response!.Result!.AsObject()["data"]!.AsArray());
            Assert.Contains(AuroraSemanticTokenTypes.DeclaredGlobalFunction, tokenTypes);
            Assert.Contains(AuroraSemanticTokenTypes.DeclaredGlobal, tokenTypes);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StartupWorkspaceDeclareScanSkipsBinDirectory()
    {
        var server = CreateServer();
        var root = Path.Combine(Path.GetTempPath(), "aurora-lsp-declare-skip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var binDirectory = Path.Combine(root, "bin");
            Directory.CreateDirectory(binDirectory);
            var mainPath = Path.Combine(root, "main.as");
            var binGlobalsPath = Path.Combine(binDirectory, "globals.as");
            var mainUri = new Uri(mainPath).AbsoluteUri;
            const string main =
                """
                @module(MAIN);
                export func run() {
                    return BIN_ONLY_VERSION;
                }
                """;
            const string binGlobals =
                """
                @global();
                declare const BIN_ONLY_VERSION;
                """;
            File.WriteAllText(mainPath, main);
            File.WriteAllText(binGlobalsPath, binGlobals);

            await Request(server, 93, "initialize", new JsonObject
            {
                ["rootUri"] = new Uri(root).AbsoluteUri
            });

            var result = await Request(server, 94, "textDocument/semanticTokens/full", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = mainUri }
            });

            var tokenTypes = SemanticTokenTypes(result.Response!.Result!.AsObject()["data"]!.AsArray());
            Assert.DoesNotContain(AuroraSemanticTokenTypes.DeclaredGlobal, tokenTypes);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FormattingReturnsTextEdits()
    {
        var server = CreateServer();
        const string source = "@module(TEST);\nexport func run() {\nreturn 1;   \n}\n";
        await DidOpen(server, source);

        var result = await Request(server, 9, "textDocument/formatting", new JsonObject
        {
            ["textDocument"] = TextDocument(),
            ["options"] = new JsonObject
            {
                ["tabSize"] = 2,
                ["insertSpaces"] = true
            }
        });

        var edits = result.Response!.Result!.AsArray();
        var edit = Assert.Single(edits);
        Assert.NotNull(edit);
        var text = edit!.AsObject()["newText"]!.GetValue<string>();
        Assert.Contains("  return 1;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("1;   ", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditsRefreshOnlyChangedBuffersAndTheirDependents()
    {
        using var server = CreateServer();
        var root = new Uri(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "main.as"));
        string File(string path) => new Uri(root, path).AbsoluteUri;
        await DidOpen(server, File("lib.as"), "export const x=1;");
        await DidOpen(server, File("mid.as"), "import lib from './lib'; export const y=lib.x;");
        await DidOpen(server, File("client.as"), "import mid from './mid'; var z=mid.y;");
        await DidOpen(server, File("other.as"), "var n=2;");
        var update = await DidChange(server, File("lib.as"), "export const x=2;", 2);
        Assert.Equal(3, update.Notifications.Count);
        foreach (var file in new[] { "lib.as", "mid.as", "client.as" })
            Assert.Empty(PublishedDiagnostics(update, File(file)));
        var error = await DidChange(server, File("other.as"), "const n=1; n++;", 2);
        Assert.Single(error.Notifications);
        Assert.Equal("AS2202", Assert.Single(PublishedDiagnostics(error, File("other.as")))!.AsObject()["code"]!.GetValue<string>());
        var clean = await DidChange(server, File("other.as"), "var n=1; n++;", 3);
        Assert.Single(clean.Notifications);
        Assert.Empty(PublishedDiagnostics(clean, File("other.as")));
    }

    private static AuroraLanguageServer CreateServer()
    {
        return AuroraLanguageServerFactory.CreateDefault();
    }

    private static Task<AuroraScript.LanguageServer.Protocol.LspResult> DidOpen(AuroraLanguageServer server, string source)
    {
        return DidOpen(server, TestUri, source);
    }

    private static Task<AuroraScript.LanguageServer.Protocol.LspResult> DidOpen(AuroraLanguageServer server, string uri, string source)
    {
        return server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "textDocument/didOpen",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["uri"] = uri,
                    ["languageId"] = "aurora",
                    ["version"] = 1,
                    ["text"] = source
                }
            }
        });
    }

    private static Task<AuroraScript.LanguageServer.Protocol.LspResult> DidChange(
        AuroraLanguageServer server,
        string uri,
        string source,
        int version)
    {
        return server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "textDocument/didChange",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["uri"] = uri,
                    ["version"] = version
                },
                ["contentChanges"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["text"] = source
                    }
                }
            }
        });
    }

    private static Task<AuroraScript.LanguageServer.Protocol.LspResult> DidClose(AuroraLanguageServer server, string uri)
    {
        return server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "textDocument/didClose",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["uri"] = uri
                }
            }
        });
    }

    private static Task<AuroraScript.LanguageServer.Protocol.LspResult> Request(
        AuroraLanguageServer server,
        int id,
        string method,
        JsonObject parameters)
    {
        return server.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        });
    }

    private static JsonObject TextDocument()
    {
        return new JsonObject { ["uri"] = TestUri };
    }

    private static JsonObject Position(string source, string needle)
    {
        var offset = source.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Needle '{needle}' not found.");
        return PositionAtOffset(source, offset);
    }

    private static JsonObject PositionOfLast(string source, string needle)
    {
        var offset = source.LastIndexOf(needle, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Needle '{needle}' not found.");
        return PositionAtOffset(source, offset);
    }

    private static JsonObject PositionAtOffset(string source, int offset)
    {
        var line = 0;
        var character = 0;
        for (var i = 0; i < offset; i++)
        {
            if (source[i] == '\r')
            {
                if (i + 1 < offset && source[i + 1] == '\n')
                {
                    i++;
                }
                line++;
                character = 0;
            }
            else if (source[i] == '\n')
            {
                line++;
                character = 0;
            }
            else
            {
                character++;
            }
        }

        return new JsonObject { ["line"] = line, ["character"] = character };
    }

    private static int LocationStartLine(JsonNode location)
    {
        return location
            .AsObject()["range"]!
            .AsObject()["start"]!
            .AsObject()["line"]!
            .GetValue<int>();
    }

    private static int[] SemanticTokenTypes(JsonArray data)
    {
        Assert.Equal(0, data.Count % 5);
        var types = new int[data.Count / 5];
        for (var i = 0; i < data.Count; i += 5)
        {
            types[i / 5] = data[i + 3]!.GetValue<int>();
        }

        return types;
    }

    private static JsonArray PublishedDiagnostics(
        AuroraScript.LanguageServer.Protocol.LspResult result,
        string uri)
    {
        foreach (var notification in result.Notifications)
        {
            if (notification.Method == "textDocument/publishDiagnostics" &&
                notification.Parameters["uri"]!.GetValue<string>() == uri)
            {
                return notification.Parameters["diagnostics"]!.AsArray();
            }
        }

        Assert.Fail($"No publishDiagnostics notification for {uri}.");
        return new JsonArray();
    }

    private const string TestUri = "file:///D:/workspace/test.as";
}
