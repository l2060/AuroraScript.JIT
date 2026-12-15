using System.Text.Json.Nodes;

namespace AuroraScript.Mcp.Tests;

[Collection("MCP")]
public class ContractTests(McpHost host)
{
    [Fact]
    public async Task PublicCatalogIsUniqueAndReadable()
    {
        var result = await host.Request("initialize", new { protocolVersion = "2025-06-18" });
        Assert.Contains("aurora_get_guidance", result["instructions"]!.ToString());
        var tools = (await host.Request("tools/list"))["tools"]!.AsArray();
        Assert.Equal(tools.Count, tools.Select(t => t!["name"]!.ToString()).Distinct().Count());
        var resources = (await host.Request("resources/list"))["resources"]!.AsArray();
        Assert.DoesNotContain(resources, r => r!["uri"]!.ToString().Contains("lambda-"));
        foreach (var resource in resources)
        {
            var uri = resource!["uri"]!.ToString();
            var item = (await host.Request("resources/read", new { uri }))["contents"]![0]!;
            Assert.Equal(uri, item["uri"]!.ToString());
            Assert.NotEmpty(item["text"]!.ToString());
        }
    }

    [Fact]
    public async Task ManifestExamplesCompileAndRunWithDeclaredInputs()
    {
        var examples = await host.Tool("list_examples", new { kind = "all" });
        foreach (var entry in examples["valid"]!.AsArray())
        {
            var path = entry!["path"]!.ToString();
            var source = await host.Text("get_example", new { path });
            var result = await host.Tool("run_script", new { source, moduleName = entry["moduleName"], methodName = entry["entry"], arguments = entry["arguments"], sources = entry["sources"] });
            Assert.True(result["success"]!.GetValue<bool>(), path + result);
            Assert.True(JsonNode.DeepEquals(entry["expected"], result["result"]), path + result);
        }
        foreach (var entry in examples["invalid"]!.AsArray())
        {
            var path = entry!["path"]!.ToString();
            var source = await host.Text("get_example", new { path });
            var result = await host.Tool("check_script", new { source, mode = entry["mode"] });
            Assert.False(result["valid"]!.GetValue<bool>());
            Assert.Equal(entry["code"]!.ToString(), result["diagnostics"]![0]!["code"]!.ToString());
            Assert.Contains(entry["expectedDiagnosticContains"]!.ToString(), result["diagnostics"]![0]!["message"]!.ToString());
        }
    }
}
