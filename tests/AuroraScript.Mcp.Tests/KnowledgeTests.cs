using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AuroraScript.Mcp.Tests;

[Collection("MCP")]
public class KnowledgeTests(McpHost host)
{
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

    [Fact]
    public async Task ExactApiSearchAndLookupShareSignaturesAcrossRequests()
    {
        foreach (var path in new[] { "Array.push", "Math", "String.trim", "Array.push" })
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

    [Fact]
    public async Task DesignPromptUsesOnlyTheRequestedExample()
    {
        async Task<string> Prompt(string? pattern) =>
            (await host.Request("prompts/get", new
            {
                name = "aurora_design_script", arguments = new { task = "Calculate area", pattern }
            }))["messages"]![0]!["content"]!["text"]!.ToString();

        var core = await host.Text("get_document", new { id = "guide" });
        var plain = await Prompt(null);
        Assert.Contains(core, plain);
        Assert.DoesNotContain("Example from", plain);
        var native = await Prompt("NativeType");
        Assert.Contains("[return: ScriptDoc(", native);
        Assert.DoesNotContain("Example from", native);
        var example = await Prompt("types");
        Assert.Contains("valid/dynamic-input.as", example);
        Assert.DoesNotContain("valid/packed-scale.as", example);
    }
}
