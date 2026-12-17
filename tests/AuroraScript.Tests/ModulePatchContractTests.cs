using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ModulePatchContractTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task OldAndNewCodeShareTheSameConstantsAndLiveVariables(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const Number factor = 1 + 1;
            var Number rate = 3;
            export func settings() { return factor * 100 + rate; }
            """, mode, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, """
            var Number rate = 7;
            const Number factor = 9;
            export func fresh() { return factor * 100 + rate; }
            """));
        ScriptAssert.Equal(203, domain.Execute("TEST", "settings"));
        Assert.Null(domain.GetMethod("TEST", "fresh"));

        domain.IncrementalPatch(path, """
            var Number rate = 7;
            const extra = 1;
            export func fresh() { return factor * 100 + rate + extra; }
            """);
        ScriptAssert.Equal(207, domain.Execute("TEST", "settings"));
        ScriptAssert.Equal(208, domain.Execute("TEST", "fresh"));
        domain.IncrementalPatch(path, "const total = factor + extra;");
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "const total = 3;"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "const Number factor = 1 + 1;"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "const extra = 2;"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "export func write() { factor = 9; }"));

        domain.IncrementalPatch(path, "export func update(x) { rate = x; }");
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "update", ScriptDatum.Null));
        ScriptAssert.Equal(207, domain.Execute("TEST", "settings"));
        domain.Execute("TEST", "update", ScriptDatum.FromNumber(4));
        ScriptAssert.Equal(204, domain.Execute("TEST", "settings"));
        ScriptAssert.Equal(205, domain.Execute("TEST", "fresh"));
    }

    [Theory]
    [InlineData("export const config = { rate: 2 };", "export const")]
    [InlineData("export enum Mode { Off, On = 4 }", "export enum")]
    [InlineData("export native func twice(Number n) Number { return n * 2; }", "export native func")]
    public async Task StableExportsRejectAllPatchesWithoutFreezingMutableState(string declaration, string reason)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var state = 1;
            export func set(x) { state = x; }
            export func read() { return state; }
            """ + declaration, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        const string patch = "export func read() { return 100; }";
        Assert.Contains(reason, Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, patch)).Message);
        Assert.Contains(reason, Assert.Throws<AuroraCompilationException>(() => domain.ReplacePatch(path, patch)).Message);
        domain.Execute("TEST", "set", ScriptDatum.FromString("live"));
        ScriptAssert.Equal("live", domain.Execute("TEST", "read"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(
            Path.Combine(workspace.Root, "new.as"), declaration));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DynamicModuleMembersKeepTheirNamesAndLiveValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func set(x) { global.getModule("TEST").RATE = x; }
            export func remove() { var m = global.getModule("TEST"); delete m.RATE; }
            """, mode, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        domain.Execute("TEST", "set", ScriptDatum.FromNumber(1.5));
        domain.IncrementalPatch(path, """
            export func read() { return RATE; }
            export func add() { return RATE + 1; }
            export func write(x) { RATE = x; }
            """);
        ScriptAssert.Equal(2.5, domain.Execute("TEST", "add"));
        domain.Execute("TEST", "set", ScriptDatum.FromString("2"));
        ScriptAssert.Equal("21", domain.Execute("TEST", "add"));
        domain.Execute("TEST", "remove");
        ScriptAssert.Equal(null, domain.Execute("TEST", "read"));
        domain.Execute("TEST", "write", ScriptDatum.FromNumber(5));
        ScriptAssert.Equal(6, domain.Execute("TEST", "add"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task LocalStaticDeclarationsAreReusableByNameAndRebuiltOnReplacement(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        const string source = """
            @module(TEST);
            const config = { rate: 2 };
            const RATE = 1.5;
            enum Mode { Off, On = 4 }
            native func scale(Number n) Number { return n * RATE; }
            export func bump() { config.rate += 1; }
            export func getConfig() { return config; }
            export func read() { return scale(10) + config.rate + Mode.On; }
            """;
        var (_, domain) = await workspace.CompileModuleAsync(source, mode, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        var config = domain.Execute("TEST", "getConfig").Object;
        domain.Execute("TEST", "bump");
        domain.IncrementalPatch(path, "export func fresh() { return scale(10) + config.rate + Mode.On; }");
        Assert.Same(config, domain.Execute("TEST", "getConfig").Object);
        ScriptAssert.Equal(22, domain.Execute("TEST", "fresh"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "const config = { rate: 2 };"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "enum Mode { Off, On = 4 }"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "native func scale(Number n) Number { return n; }"));
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "export func bad() { scale = null; }"));
        domain.ReplacePatch(path, source.Replace("1.5", "2.0").Replace("On = 4", "On = 5").Replace("n * RATE", "n * RATE + 1"));
        Assert.NotSame(config, domain.Execute("TEST", "getConfig").Object);
        ScriptAssert.Equal(28, domain.Execute("TEST", "read"));
        Assert.Null(domain.GetMethod("TEST", "fresh"));
        domain.ReplacePatch(path, "export func read() { return 33; }");
        ScriptAssert.Equal(33, domain.Execute("TEST", "read"));
    }

    [Theory]
    [InlineData("var k = 1;")]
    [InlineData("export const k = 1;")]
    [InlineData("const Number k = 1;")]
    [InlineData("func k() { return 1; }")]
    [InlineData("const k = tdoc Int64 1;")]
    [InlineData("const zero = -0;")]
    [InlineData("const wide = tdoc UInt64 18446744073709551614;")]
    [InlineData("var rate = 3;")]
    [InlineData("var String rate = 'x';")]
    [InlineData("const Number rate = 3;")]
    [InlineData("const state = 3;")]
    public async Task IncompatibleRedeclarationsFailBeforeInitialization(string change)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var count = 0;
            var state = 3;
            var Number rate = 1;
            const k = 1;
            const zero = 0;
            const wide = tdoc UInt64 18446744073709551615;
            export func read() { return count; }
            """, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "var count = 9;" + change));
        Assert.Throws<AuroraCompilationException>(() => domain.ReplacePatch(path, "var count = 9;"));
        ScriptAssert.Equal(0, domain.Execute("TEST", "read"));
    }

    [Fact]
    public async Task ReusesStableDependenciesAndTheirLoadedConstants()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("dep.as", "export const factor = 2; export enum Mode { On = 1 }");
        const string main = """
            @module(TEST);
            import dep from "./dep";
            const multiplier = dep.factor;
            const enabled = dep.Mode.On;
            var rate = 3;
            export func read() { return multiplier * 100 + rate * enabled; }
            """;
        var (_, domain) = await workspace.CompileModuleAsync(main, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        domain.IncrementalPatch(path, "export func viaAlias() { return dep.factor * dep.Mode.On; }");
        ScriptAssert.Equal(2, domain.Execute("TEST", "viaAlias"));
        workspace.WriteSource("dep.as", "export const factor = 7; export enum Mode { On = 9 }");
        var replacement = main.Replace("rate = 3", "rate = 4");
        domain.ReplacePatch(path, replacement);
        ScriptAssert.Equal(204, domain.Execute("TEST", "read"));
        domain.ReplacePatch(path, replacement, ignoreDepends: true);
        ScriptAssert.Equal(204, domain.Execute("TEST", "read"));
    }

    [Fact]
    public async Task ImportedConstantsCannotDivergeFromComputedReads()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("a.as", "export const factor = 2;");
        workspace.WriteSource("b.as", "export const factor = 7;");
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import dep from "./a";
            export func read(key) { return dep.factor * 100 + dep[key]; }
            """, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, "import dep from './b';"));
        ScriptAssert.Equal(202, domain.Execute("TEST", "read", ScriptDatum.FromString("factor")));
    }

    [Fact]
    public async Task ExportedConstantsAreProtectedAgainstReplacementAndHostOverrides()
    {
        using var workspace = new TestWorkspace();
        const string source = """
            @module(TEST);
            export const label = "sample";
            export const scale = 2;
            var Number rate = 3;
            export func read() { return label + (scale * rate); }
            """;
        var (_, domain) = await workspace.CompileModuleAsync(source, enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        var module = Assert.IsType<ScriptModule>(domain.GetModule("TEST"));
        Assert.Throws<AuroraRuntimeException>(() => module.DefineExport("scale", ScriptDatum.Null, true, false, true));
        var copy = new ScriptObject();
        copy.Define("scale", ScriptDatum.FromNumber(6));
        Assert.Throws<AuroraRuntimeException>(() => module.CopyPropertysFrom(copy, force: true));
        Assert.Throws<AuroraCompilationException>(() => domain.ReplacePatch(path, source.Replace("scale = 2", "scale = 4")));
        ScriptAssert.Equal("sample6", domain.Execute("TEST", "read"));
        Assert.Throws<AuroraCompilationException>(() => domain.ReplacePatch(path, source.Replace("rate = 3", "rate = 4")));
        ScriptAssert.Equal("sample6", domain.Execute("TEST", "read"));
        ScriptAssert.Equal(2, module.GetPropertyDatum(null, "scale"));
        ScriptAssert.Equal("sample", module.GetPropertyDatum(null, "label"));
    }

    [Fact]
    public async Task IncludeCopiesTheStableBoundaryWhileImportOnlyReferencesIt()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("config.as", "export enum Code { Good = 7 }");
        workspace.WriteSource("included.as", "@module(INCLUDED); include './config'; export func read() { return Code.Good; }");
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import lib from "./included";
            export func read() { return lib.read(); }
            """, enableHotReload: true);
        using var scope = domain;
        var main = Path.Combine(workspace.Root, "main.as");
        var included = Path.Combine(workspace.Root, "included.as");
        var failure = Assert.Throws<AuroraCompilationException>(() =>
            domain.ReplacePatch(included, "export func read() { return 8; }"));
        Assert.Contains("export enum Code", failure.Message);
        Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(main, "include './config';"));
        domain.IncrementalPatch(main, "import lib from './included'; export func read() { return lib.read() + 2; }");
        ScriptAssert.Equal(9, domain.Execute("TEST", "read"));
    }

    [Fact]
    public async Task StableDependencyDoesNotReinitializeItsOwnImports()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("state.as", "@module(STATE); export var count = 2;");
        workspace.WriteSource("config.as", """
            import state from './state';
            export const factor = 10;
            export func read() { return state.count; }
            """);
        const string source = """
            @module(TEST);
            import config from './config';
            export func read() { return config.factor * config.read(); }
            """;
        var (_, domain) = await workspace.CompileModuleAsync(source, enableHotReload: true);
        using var scope = domain;
        workspace.WriteSource("state.as", "@module(STATE); export var count = 7;");
        domain.ReplacePatch(Path.Combine(workspace.Root, "main.as"), source);
        ScriptAssert.Equal(20, domain.Execute("TEST", "read"));
    }

    [Fact]
    public async Task DynamicDependencyConflictIsDetectedBeforeReinitializingAnyModule()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("dep.as", "export var Number rate = 3;");
        const string source = """
            @module(TEST);
            import dep from './dep';
            var baseRate = 1;
            export func read() { return baseRate + dep.rate; }
            """;
        var (_, domain) = await workspace.CompileModuleAsync(source, enableHotReload: true);
        using var scope = domain;
        workspace.WriteSource("dep.as", "export var String rate = 'wrong';");
        Assert.Throws<AuroraCompilationException>(() => domain.ReplacePatch(
            Path.Combine(workspace.Root, "main.as"), source.Replace("baseRate = 1", "baseRate = 7")));
        ScriptAssert.Equal(4, domain.Execute("TEST", "read"));
    }

    [Fact]
    public async Task AddingStaticExportsCannotChangeTheLoadedModuleCategory()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("@module(TEST); export func read() { return 1; }", enableHotReload: true);
        using var scope = domain;
        var path = Path.Combine(workspace.Root, "main.as");
        foreach (var declaration in new[] { "export enum E { A }", "export const x = 1;", "export native func f() Number { return 1; }" })
        {
            Assert.Throws<AuroraCompilationException>(() => domain.IncrementalPatch(path, declaration));
            Assert.Throws<AuroraCompilationException>(() => domain.ReplacePatch(path, declaration));
        }
        domain.IncrementalPatch(path, "export func read() { const x = 42; return x; }");
        ScriptAssert.Equal(42, domain.Execute("TEST", "read"));
    }
}
