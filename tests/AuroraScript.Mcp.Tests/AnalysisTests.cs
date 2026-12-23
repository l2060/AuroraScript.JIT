using AuroraScript.Core;
using AuroraScript.Tests.Infrastructure;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json.Nodes;

namespace AuroraScript.Mcp.Tests;

[Collection("MCP")]
public class AnalysisTests(McpHost host)
{
    [Fact]
    public async Task StaticChecksCanMatchTheHostPackagesWithoutEnablingExecution()
    {
        const string source = """
            @module(TEST);
            import http from 'http';
            import fs from 'fs';
            export func run() { return true; }
            """;
        var packages = new[] { "http", "fs" };
        var without = await host.Tool("check_script", new { source });
        Assert.False(without["valid"]!.GetValue<bool>());
        foreach (var name in new[] { "check_script", "analyze_script", "validate_best_practices" })
        {
            var result = await host.Tool(name, new { source, packages });
            Assert.True(result["valid"]!.GetValue<bool>(), result.ToString());
        }
        var run = await host.Tool("run_script", new { source, packages });
        Assert.False(run["success"]!.GetValue<bool>(), run.ToString());
    }

    [Fact]
    public async Task EmissionSitesMatchPersistedDirectCallsFieldReadsAndArithmetic()
    {
        const string source = """
            @module(TEST);
            type Point { float64 x; float64 y; }
            native func sum(Point p) float64 { return p.x + p.y; }
            export func run() Number { return sum(new Point {x:2,y:3}); }
            """;
        var report = await host.Tool("analyze_script", new { source });
        var sites = report["sites"]!.AsArray();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "program.dll");
            var memory = ScriptSources.Memory("mem://mcp/");
            memory.Add("main.as", source);
            var options = EngineOptions.Default.WithCompiler(c =>
            {
                c.Mode = CompilationMode.Persistence;
                c.SourceResolver = memory;
            }).WithOptimization(o => o.Level = OptimizeOptions.Release)
              .WithOutput(o => o.AssemblyFile = path);
            await new AuroraEngine(options).BuildAsync("main.as");
            var assembly = Assembly.Load(await File.ReadAllBytesAsync(path));
            var methods = assembly.GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            var calls = IlReader.GetCalls(methods.Single(m => m.Name == "run$typed"));
            Assert.Contains(calls, m => m.Name == "sum$native");
            Assert.Contains(sites, s => s!["kind"]!.ToString() == "DirectCall" && s["symbol"]!.ToString() == "sum");
            var opcodes = new List<OpCode>();
            calls = IlReader.GetCalls(methods.Single(m => m.Name == "sum$native"), opcodes.Add);
            var reads = calls.Count(m => m.DeclaringType?.Name == "ScriptTypeDescriptor" && m.Name == "Read");
            Assert.Equal(2, reads);
            Assert.Equal(reads, sites.Count(s => s!["kind"]!.ToString() == "DeclaredFieldRead"));
            Assert.Contains(OpCodes.Add, opcodes);
            Assert.Contains(sites, s => s!["kind"]!.ToString() == "NumericArithmetic");
            Assert.Empty(report["warnings"]!.AsArray());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("Array a", false)]
    [InlineData("Float64Array a", false)]
    public async Task LoopAdviceFollowsEmittedPropertyPath(string parameter, bool dynamicBound)
    {
        var source = "@module(TEST); export func run(" + parameter +
            ") {var s=0;for(var i=0;i<a.length;i++) s+=a[i];return s;}";
        var advice = await host.Tool("validate_best_practices", new { source });
        Assert.True(advice["valid"]!.GetValue<bool>());
        var findings = advice["warnings"]!.AsArray();
        Assert.Equal(dynamicBound, findings.Any(f => f!["code"]!.ToString() == "loop.dynamic-bound"));
        Assert.All(findings, f => Assert.Equal("performance", f!["severity"]!.ToString()));
    }

    [Fact]
    public async Task ContractsAndLoopLifetimeUseSourceLocations()
    {
        var report = await host.Tool("analyze_script", new { source = """
            @module(TEST);
            type Row { Number x; }
            var rate = 2;
            export func run(int32 count) {
                var p = new Row {x:1};
                var alias = p as Row;
                var records = [];
                for (var i=0;i<count;i++) {
                    var item = {value:alias.x*rate};
                    records.push(item);
                }
                return records;
            }
            """ });
        var findings = report["warnings"]!.AsArray();
        Assert.Contains(findings, f => f!["code"]!.ToString() == "module.dynamic-binding");
        Assert.Contains(findings, f => f!["code"]!.ToString() == "type.proven-assertion");
        var construction = Assert.Single(findings, f => f!["code"]!.ToString() == "loop.construction");
        Assert.Equal(9, construction!["lineNumber"]!.GetValue<int>());
        var run = report["functions"]!.AsArray().Single(f => f!["name"]!.ToString() == "run");
        Assert.Contains(run!["bindings"]!.AsArray(), b => b!["initialShape"]?.ToString() == "Row");
    }

    [Fact]
    public async Task LoopAdviceOmitsScalarReplacedObjects()
    {
        var report = await host.Tool("analyze_script", new { source = """
            @module(TEST);
            export func run(int32 count) {
                var total=0;
                for (var i=0;i<count;i++) {
                    var item={value:i, weight:2};
                    total=total+item.value*item.weight;
                }
                return total;
            }
            """ });
        Assert.True(report["valid"]!.GetValue<bool>(), report.ToString());
        Assert.DoesNotContain(report["warnings"]!.AsArray(), f => f!["code"]!.ToString() == "loop.construction");
    }

    [Fact]
    public async Task AnalysisNeverRunsTheModuleAndCanInspectBlocksAndDependencies()
    {
        var result = await host.Tool("analyze_script", new
        {
            source = "@module(TEST); import lib from 'lib'; var x = lib.stop(); export func run() {return x;}",
            sources = new Dictionary<string,string> { ["lib.as"] = "@module(LIB); export func stop(){throw 'stop';}" }
        });
        Assert.True(result["valid"]!.GetValue<bool>(), result.ToString());
        var block = await host.Tool("analyze_script", new { mode = "block", source = "return n+1;", parameters = new[]{"n"} });
        Assert.Contains(block["sites"]!.AsArray(), s => s!["kind"]!.ToString() == "DynamicBinary");
    }

    [Fact]
    public async Task DiagnosticsAgreeAcrossTools()
    {
        var input = new { source = "@module(TEST); type P { Number x; } export func run() P { return {x:1}; }" };
        JsonNode? diagnostics = null;
        foreach (var tool in new[] { "check_script", "analyze_script", "validate_best_practices", "run_script" })
        {
            var result = await host.Tool(tool, input);
            Assert.False((result["valid"] ?? result["success"])!.GetValue<bool>());
            diagnostics ??= result["diagnostics"];
            Assert.True(JsonNode.DeepEquals(diagnostics, result["diagnostics"]));
        }
        var issue = diagnostics![0]!;
        Assert.Equal("AS2101", issue["code"]!.ToString());
        Assert.Equal("emission", issue["stage"]!.ToString());
        Assert.Equal("error", issue["severity"]!.ToString());
        var explanation = await host.Tool("explain_diagnostic", new { code = "AS2101" });
        Assert.Equal("types", explanation["topic"]!.ToString());
    }
}
