using AuroraScript.Core;
using AuroraScript.Runtime;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AuroraScript.Mcp.Tests;

[Collection("MCP")]
public class KnowledgeTests(McpHost host)
{
    [Theory]
    [InlineData("null-operators", "expression.conditional")]
    [InlineData("switch", "control.switch")]
    [InlineData("sync", "control.sync")]
    [InlineData("loops", "control.do-while")]
    [InlineData("destructuring", "declaration.destructuring")]
    [InlineData("bitwise-assignment", "expression.bitwise-assignment")]
    [InlineData("rethrow", "error.try-catch-finally")]
    public async Task SyntaxTopicsRunAsDocumented(string topic, string feature)
    {
        var api = await host.Text("get_document", new { id = "api" });
        var example = await host.Tool("get_guidance", new { topic });
        Assert.Contains(feature, api);
        Assert.Contains(example["example"]!.ToString(), api);
        var result = await host.Tool("run_script", new
        {
            source = example["source"], moduleName = example["moduleName"],
            methodName = example["methodName"], arguments = example["arguments"]
        });
        Assert.True(result["success"]!.GetValue<bool>(), result.ToString());
        Assert.True(JsonNode.DeepEquals(example["expected"], result["result"]), result.ToString());
    }

    [Fact]
    public async Task TopicsResolveToTestedExamplesAndReferences()
    {
        var tools = (await host.Request("tools/list"))["tools"]!.AsArray();
        var guidance = tools.Single(t => t!["name"]!.ToString() == "aurora_get_guidance")!;
        var topics = guidance["inputSchema"]!["properties"]!["topic"]!["enum"]!.AsArray();
        var manifest = await host.Tool("list_examples", new { kind = "valid" });
        var entries = manifest["valid"]!.AsArray().ToDictionary(e => e!["path"]!.ToString());
        var features = await host.Tool("list_features", new { });
        var ids = features["features"]!.AsArray().Select(f => f!["id"]!.ToString()).ToHashSet();
        foreach (var example in entries.Values)
        foreach (var feature in example!["features"]!.AsArray())
            Assert.Contains(feature!.ToString(), ids);

        foreach (var alias in new[] { "script-doc", "ScriptDoc", "NativeType", "Export" })
            Assert.Contains(topics, t => t!.ToString() == alias);
        foreach (var topic in topics)
        {
            var rule = await host.Tool("get_guidance", new { topic });
            if (rule["language"]?.ToString() == "csharp")
            {
                var guide = await host.Text("get_document", new { id = topic });
                Assert.Equal(guide, rule["source"]!.ToString());
                Assert.Contains("[return: ScriptDoc(", guide);
                Assert.Contains("WithNativeTypes", guide);
                Assert.Contains("GenerateNativeDeclarations()", guide);
                Assert.Contains("/// @param", guide);
                Assert.Contains("aurora_get_native_type", guide);
                continue;
            }
            var path = rule["example"]!.ToString();
            var example = entries[path]!;
            Assert.NotEmpty(rule["condition"]!.ToString());
            Assert.Equal(await host.Text("get_example", new { path }), rule["source"]!.ToString());
            Assert.Equal(example["moduleName"]!.ToString(), rule["moduleName"]!.ToString());
            Assert.True(JsonNode.DeepEquals(example["expected"], rule["expected"]));
            Assert.NotEmpty(await host.Text("get_document", new { id = rule["document"] }));
        }
    }

    [Fact]
    public async Task DocumentIdsLinksAndCodesResolveInsideThePublishedCatalog()
    {
        var docs = (await host.Tool("list_documents", new { }))["documents"]!.AsArray();
        var byPath = docs.ToDictionary(d => d!["path"]!.ToString());
        var ids = docs.Select(d => d!["id"]!.ToString()).ToHashSet();
        Assert.Equal(docs.Count, ids.Count);
        foreach (var (path, entry) in byPath)
        {
            Assert.False(path.StartsWith("internal/", StringComparison.Ordinal));
            var text = await host.Text("get_document", new { id = entry!["id"] });
            if (path.EndsWith(".json")) Assert.NotNull(JsonNode.Parse(text));
            if (!path.EndsWith(".md") && path != "llms.txt") continue;
            var current = new Uri("https://docs.example/" + path);
            foreach (Match match in Regex.Matches(text, @"\[[^\]\n]+\]\(([^)\s]+)\)"))
            {
                var uri = new Uri(current, match.Groups[1].Value);
                if (uri.Host == current.Host) Assert.Contains(uri.AbsolutePath.TrimStart('/'), byPath.Keys);
            }
        }
        var codes = await host.Tool("get_document", new { id = "diagnostics" });
        foreach (var (code, rule) in codes.AsObject())
        {
            var response = await host.Tool("explain_diagnostic", new { code });
            Assert.Equal(rule!["guidance"]!.ToString(), response["guidance"]!.ToString());
            Assert.Contains(response["document"]!.ToString(), ids);
        }
    }

    [Theory]
    [InlineData("float32.MIN_VALUE", "-3.4028234663852886E+38")]
    [InlineData("float32.MAX_VALUE", "3.4028234663852886E+38")]
    [InlineData("float32.MAX_SAFE_INTEGER", "16777215")]
    [InlineData("float64.MIN_VALUE", "-1.7976931348623157E+308")]
    [InlineData("uint64.MAX_VALUE", "18446744073709551615")]
    [InlineData("float64.MIN_SAFE_INTEGER", "-9007199254740991")]
    [InlineData("float64.MAX_SAFE_INTEGER", "9007199254740991")]
    [InlineData("float64.MAX_VALUE", "1.7976931348623157E+308")]
    public async Task ConstantValuesAreExactInSearchAndDetails(string path, string value)
    {
        var result = await host.Tool("search_runtime_api", new { query = path, limit = 1 });
        var entry = Assert.Single(result["results"]!.AsArray())!;
        var detail = await host.Tool("get_runtime_api", new { path });
        Assert.Equal($"{path} = {value}", entry["signature"]!.ToString());
        Assert.Equal(entry["signature"]!.ToString(), detail["signature"]!.ToString());
        Assert.Equal(value, detail["definition"]!["value"]!.ToString());
    }

    [Fact]
    public async Task ExactApiSearchAndLookupShareSignaturesAcrossRequests()
    {
        foreach (var path in new[] { "Array.push", "Math", "String.trim", "int64.toString", "uint64.toString", "Array.push" })
        {
            var query = await host.Tool("search_runtime_api", new { query = path, limit = 1 });
            var match = Assert.Single(query["results"]!.AsArray())!;
            var detail = await host.Tool("get_runtime_api", new { path });
            Assert.Equal(path, match["path"]!.ToString());
            Assert.Equal(match["signature"]!.ToString(), detail["signature"]!.ToString());
            Assert.NotNull(detail["definition"]);
        }
    }

    [Fact]
    public async Task HotReloadGuideAppliesPublishedPatchesToOneLoadedModule()
    {
        var example = await host.Tool("get_guidance", new { topic = "hot-reload" });
        var guide = await host.Text("get_document", new { id = "hot-reload" });
        Assert.Equal(guide, await host.Text("get_document", new { id = "aurora://docs/hot-reload" }));
        Assert.Equal("hot-reload", example["document"]!.ToString());
        var sources = Regex.Matches(guide.ReplaceLineEndings("\n"), @"```as\n(.*?)\n```", RegexOptions.Singleline)
            .Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(3, sources.Length);
        Assert.Equal(example["source"]!.ToString().Trim().ReplaceLineEndings("\n"), sources[0]);

        var files = ScriptSources.Memory("mem://reload/");
        files.Add("main.as", sources[0]);
        var engine = new AuroraEngine(EngineOptions.Default
            .WithCompiler(c => c.SourceResolver = files)
            .WithRuntime(r => r.HotReload = true));
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        var name = example["moduleName"]!.ToString();
        var path = Assert.IsType<ScriptModule>(domain.GetModule(name)).Source.FullPath;
        var input = ScriptDatum.FromNumber(example["arguments"]![0]!.GetValue<double>());
        double Run() => domain.Execute(name, example["methodName"]!.ToString(), input).Number;

        Assert.Equal(example["expected"]!.GetValue<double>(), Run());
        domain.IncrementalPatch(path, sources[1]);
        Assert.Equal(22, Run());
        domain.ReplacePatch(path, sources[2]);
        Assert.Equal(26, Run());
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "const RATE = 2.0;"));
        Assert.Equal(27, Run());
    }

    [Fact]
    public async Task XmlGuidanceMatchesTheRuntimeAndTheDocumentResource()
    {
        var example = await host.Tool("get_guidance", new { topic = "xml" });
        var guide = await host.Text("get_document", new { id = "xml" });
        Assert.Contains(example["source"]!.ToString().Trim().ReplaceLineEndings(), guide.ReplaceLineEndings());
        foreach (var type in new[] { "XML", "XmlDocument", "XmlElement" })
            Assert.Equal(guide, await host.Text("get_document", new { id = type }));
        foreach (var (path, returns) in new[] { ("XML.parse", "XmlDocument"), ("XmlDocument.root", "XmlElement"),
                     ("XmlElement.child", "XmlElement|null"), ("XmlElement.getAttribute", "string") })
        {
            var api = await host.Tool("get_runtime_api", new { path });
            Assert.Equal(returns, api["returns"]!.ToString());
            Assert.Contains(path, api["signature"]!.ToString());
        }
        var check = await host.Tool("run_script", new
        {
            source = example["source"], moduleName = example["moduleName"], methodName = example["methodName"]
        });
        Assert.True(check["success"]!.GetValue<bool>(), check.ToString());
        Assert.True(JsonNode.DeepEquals(check["result"], example["expected"]));
    }

    [Fact]
    public async Task ArrayLengthAndReservedCapacityAgreeWithExecution()
    {
        var constructor = await host.Tool("get_runtime_api", new { path = "new Array" });
        Assert.Equal("length", constructor["definition"]!["parameters"]![0]!["name"]!.ToString());
        var reserve = await host.Tool("get_runtime_api", new { path = "Array.withCapacity" });
        Assert.Equal("capacity", reserve["definition"]!["parameters"]![0]!["name"]!.ToString());
        var push = await host.Tool("get_runtime_api", new { path = "Array.push" });
        Assert.Equal("receiver.push", push["access"]!.ToString());
        var run = await host.Tool("run_script", new
        {
            mode = "block",
            source = """
                var a = new Array(4);
                var b = Array.withCapacity(4);
                var empty = b.length;
                b.push(3);
                return [a.length,a[0],empty,b.length,b[0]];
                """
        });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[4,null,0,1,3]"), run["result"]), run.ToString());
    }

    private async Task<string> Prompt(object arguments) =>
        (await host.Request("prompts/get", new { name = "aurora_design_script", arguments }))
        ["messages"]![0]!["content"]!["text"]!.ToString();

    private async Task<string[]> CodeBlocks(string id, string language)
    {
        var guide = await host.Text("get_document", new { id });
        return Regex.Matches(guide.ReplaceLineEndings("\n"), $@"```{language}\n(.*?)\n```", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value).ToArray();
    }

    private async Task<JsonNode[]> Requests(string id) =>
        (await CodeBlocks(id, "json")).Select(s => JsonNode.Parse(s)!).ToArray();

    [Fact]
    public async Task PromptSupportsShortGoalsAndThePublishedTemplates()
    {
        var prompts = (await host.Request("prompts/list"))["prompts"]!.AsArray();
        var prompt = prompts.Single(p => p!["name"]!.ToString() == "aurora_design_script")!;
        var fields = prompt["arguments"]!.AsArray().ToDictionary(a => a!["name"]!.ToString());
        Assert.Equal("task", Assert.Single(fields, p => p.Value!["required"]?.GetValue<bool>() == true).Key);

        var plain = await Prompt(new { task = "Calculate area" });
        Assert.Contains("Calculate area", plain);
        Assert.Contains("Deliverables", plain);
        Assert.Contains("Acceptance criteria", plain);
        Assert.DoesNotContain(await host.Text("get_document", new { id = "guide" }), plain);
        Assert.DoesNotContain("Example from", plain);

        var requests = await Requests("guide");
        Assert.NotEmpty(requests);
        foreach (var args in requests)
        {
            var message = await Prompt(args);
            foreach (var (name, value) in args.AsObject())
            {
                Assert.Contains(name, fields.Keys);
                if (name != "pattern") Assert.Contains(value!.ToString(), message);
            }
        }
        foreach (var args in new object[] { new { }, new { task = " " }, new { task = "x", pattern = "unknown" },
                     new { task = "x", acceptance = 42 } })
            await host.Request("prompts/get", new { name = "aurora_design_script", arguments = args }, expectError: true);
    }

    [Fact]
    public async Task PromptUsesOnlyTheSelectedReference()
    {
        Task<string> For(string pattern) => Prompt(new { task = "Implement", pattern });
        Assert.Equal(await For("jobs"), await For("callable"));
        Assert.Equal(await For("packed"), await For("packed-array"));
        Assert.Equal(await For("NativeType"), await For("script-doc"));
        var topics = await host.Tool("get_document", new { id = "guidance" });
        foreach (var (topic, rule) in topics.AsObject())
        {
            var message = await For(topic);
            Assert.Contains(rule!["rule"]!.ToString(), message);
            if (rule["verification"] != null) Assert.Contains(rule["verification"]!.ToString(), message);
            if (rule["example"] != null)
            {
                var guidance = await host.Tool("get_guidance", new { topic });
                Assert.Contains(guidance["source"]!.ToString(), message);
                if (guidance["sources"] != null) Assert.Contains(guidance["sources"]!.ToJsonString(), message);
                Assert.Contains($"returns {guidance["expected"]?.ToJsonString() ?? "null"}.", message);
            }
            Assert.DoesNotContain(await host.Text("get_document", new { id = rule["document"] }), message);
        }
        Assert.DoesNotContain("valid/packed-scale.as", await For("types"));
    }

    [Fact]
    public async Task PublishedScriptRequestsReturnExpectedValues()
    {
        async Task Check(string document, params string[] expected)
        {
            var requests = await Requests(document);
            Assert.Equal(expected.Length, requests.Length);
            for (var i = 0; i < requests.Length; i++)
            {
                var run = await host.Tool("run_script", requests[i]);
                Assert.True(run["success"]!.GetValue<bool>(), run.ToString());
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected[i]), run["result"]), run.ToString());
            }
        }
        await Check("script-best-practices", "42", "42", "10");
        await Check("api", """["a.csv","a.csv","a.csv"]""");
    }

    [Fact]
    public async Task ModuleTemplateAndItsDependencyWorkTogether()
    {
        var scripts = await CodeBlocks("script-best-practices", "as");
        var run = await host.Tool("run_script", new
        {
            source = scripts[0], sources = new Dictionary<string, string> { ["util.as"] = scripts[1] },
            moduleName = "MAIN", arguments = new[] { "  hi  " }
        });
        Assert.True(run["success"]!.GetValue<bool>(), run.ToString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"text":"hi","limit":10}"""), run["result"]), run.ToString());
    }

    [Theory]
    [InlineData("""{"x":3,"y":4}""", "25")]
    [InlineData("""{"x":0,"y":0}""", "0")]
    [InlineData("null", "null")]
    public async Task PointExampleMeetsTemplateCriteria(string input, string expected)
    {
        var example = await host.Tool("get_guidance", new { topic = "types" });
        var run = await host.Tool("run_script", new
        {
            source = example["source"], arguments = new[] { JsonNode.Parse(input) }
        });
        Assert.True(run["success"]!.GetValue<bool>(), run.ToString());
        Assert.True(run.AsObject().ContainsKey("result"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), run["result"]), run.ToString());
    }

    [Fact]
    public async Task SharedApiPathsExposeBothAccessForms()
    {
        const string path = "Path.changeExt";
        var results = (await host.Tool("search_runtime_api", new { query = path, limit = 2 }))["results"]!.AsArray();
        var detail = await host.Tool("get_runtime_api", new { path });
        var instance = Assert.Single(detail["alternatives"]!.AsArray())!;
        Assert.Equal(path, detail["access"]!.ToString());
        Assert.Equal("receiver.changeExt", instance["access"]!.ToString());
        Assert.Equal("string", detail["returns"]!.ToString());
        Assert.Equal("Path", instance["returns"]!.ToString());
        Assert.Equal(2, results.Count);
        Assert.Equal(detail["signature"]!.ToString(), results[0]!["signature"]!.ToString());
        Assert.Equal(instance["access"]!.ToString(), results[1]!["access"]!.ToString());
        Assert.Equal(instance["signature"]!.ToString(), results[1]!["signature"]!.ToString());
    }

    [Fact]
    public async Task HostApiPathsResolveToPublicMembersAndDocumentedPatterns()
    {
        var catalog = await host.Tool("get_document", new { id = "host-api" });
        var types = catalog["types"]!.AsObject();
        var list = await host.Tool("get_host_api", new { });
        Assert.Equal(types.Select(t => t.Key).Order(StringComparer.Ordinal), list["types"]!.AsArray().Select(t => t!.ToString()));
        foreach (var (name, item) in types)
        {
            var type = typeof(AuroraEngine).Assembly.GetType($"{item!["namespace"]}.{name}", throwOnError: true)!;
            Assert.True(type.IsVisible, name);
            if (type.IsEnum && item["values"] is JsonArray values)
                Assert.Equal(type.GetEnumNames().Order(), values.Select(v => v!.ToString()).Order());
            if (item["members"] is not JsonObject members) continue;
            foreach (var (member, definition) in members)
            {
                var kind = definition!["kind"]!.ToString() switch
                {
                    "factory" or "overload" => "method",
                    var value => value
                };
                var clrName = kind == "constructor" ? ".ctor" : member;
                Assert.True(type.GetMember(clrName).Any(m => m.MemberType.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase)),
                    $"{name}.{member} should resolve to a public {kind}.");
            }
        }
        foreach (var path in catalog["patterns"]!.AsArray().SelectMany(p => p!["apis"]!.AsArray())
                     .Select(a => a!.ToString()).Append("AuroraEngine.BuildAsync").Distinct())
        {
            var parts = path.Split('.');
            var response = await host.Tool("get_host_api", new { path });
            var type = types[parts[0]]!;
            Assert.Equal(type["namespace"]!.ToString(), response["namespace"]!.ToString());
            Assert.True(JsonNode.DeepEquals(parts.Length == 1 ? type : type["members"]![parts[1]], response["definition"]), path);
        }
        foreach (var path in new[] { "Missing", "AuroraEngine.missing" })
            await host.Request("tools/call", new { name = "aurora_get_host_api", arguments = new { path } }, expectError: true);
    }
}
