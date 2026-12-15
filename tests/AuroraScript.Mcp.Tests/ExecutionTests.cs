using System.Text.Json.Nodes;

namespace AuroraScript.Mcp.Tests;

[Collection("MCP")]
public class ExecutionTests(McpHost host)
{
    [Fact]
    public async Task FilesAndOverlaysShareOneResolutionPolicy()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var rootDirectory = dir.FullName;
            const string entryPath = "main.as";
            await File.WriteAllTextAsync(Path.Combine(rootDirectory, entryPath),
                "@module(TEST); import lib from 'lib'; export func run() { return lib.answer(); }");
            await File.WriteAllTextAsync(Path.Combine(rootDirectory, "lib.as"), "@module(LIB); export func answer() {return 1;}");
            var sources = new Dictionary<string,string> { ["lib.as"] = "@module(LIB); export func answer() {return 2;}" };
            var args = new { rootDirectory, entryPath, moduleName = "TEST", sources };
            Assert.True((await host.Tool("check_file", args))["valid"]!.GetValue<bool>());
            Assert.True((await host.Tool("build_workspace", args))["success"]!.GetValue<bool>());
            var result = await host.Tool("run_file", args);
            Assert.Equal("2", result["result"]?.ToString());
            var bad = await host.Tool("check_file", new { rootDirectory, entryPath = "../other.as" });
            Assert.False(bad["valid"]!.GetValue<bool>());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("while (true) {}", 500, "timeout")]
    [InlineData("for (var i=0;i<10000;i++) console.log('abcdefghij');", 10000, "output")]
    public async Task LimitsLeaveServerAvailable(string source, int timeoutMs, string stage)
    {
        var result = await host.Tool("run_script", new { mode = "block", source, timeoutMs });
        Assert.Equal(stage, result["stage"]?.ToString());
        var next = await host.Tool("run_script", new { mode = "block", source = "return n+1;", parameters = new[]{"n"}, arguments = new[]{2} });
        Assert.Equal("3", next["result"]?.ToString());
    }

    [Fact]
    public async Task JsonHasNoImplicitScriptIdentity()
    {
        const string header = "@module(TEST); type Point { Number x; Number y; } ";
        var arguments = new[]{new { x = 1, y = 2 }};
        var source = header + "export func run(Point p){return p.x;}";
        var report = await host.Tool("analyze_script", new { source, arguments });
        Assert.True(report["valid"]!.GetValue<bool>());
        var warning = Assert.Single(report["warnings"]!.AsArray())!;
        Assert.Equal("warning", warning["severity"]!.ToString());
        Assert.Equal("entry.json-instance", warning["code"]!.ToString());
        var nullable = await host.Tool("analyze_script", new { source, arguments = new object?[] { null } });
        Assert.Empty(nullable["warnings"]!.AsArray());
        var bad = await host.Tool("run_script", new { source, arguments });
        Assert.Equal("runtime", bad["stage"]!.ToString());
        var good = await host.Tool("run_script", new { source = header + "export func run(raw){var p=new Point{x:raw.x,y:raw.y};return p.x;}", arguments });
        Assert.Equal("1", good["result"]!.ToString());
    }
}
