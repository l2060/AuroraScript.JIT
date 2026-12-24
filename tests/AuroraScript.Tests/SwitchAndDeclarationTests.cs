using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class SwitchAndDeclarationTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task SelectsOnceAndMatchesWithoutCoercion(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            enum Kind { First = 3, Second }
            const Tag = "GET", Other = "POST";
            var calls = 0, loaded = 0;
            switch (Tag) { case "GET": loaded = 1; default: loaded = 2; }
            func next(v) { calls++; return v; }
            func classify(v) String {
                switch (next(v)) {
                    case null: return "n";
                    case false: return "f";
                    case 0: return "0";
                    case "0": return "s";
                    case Tag, Other: return "t";
                    case Kind.First, Kind.Second: return "e";
                    case -1.5: return "d";
                    case 9007199254740992L: return "a";
                    case 9007199254740993UL: return "b";
                    default: return "?";
                }
            }
            export func run() {
                return [classify(null), classify(false), classify(0), classify("0"), classify("GET"),
                    classify("get"), classify(4), classify(-1.5), classify(9007199254740992UL),
                    classify(9007199254740993L), classify({}), calls, loaded];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { "n", "f", "0", "s", "t", "?", "e", "d", "a", "b", "?", 11, 1 },
            TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task IntegerDispatchRejectsHolesFractionsAndOutOfRangeValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func select(x) {
                var n = 0;
                switch (x) {
                    case -2: var a = 10; n = a;
                    case -1, 1: var a = 20; n = a; break;
                    case 2: n = 30;
                    case 3: {}
                }
                return n;
            }
            export func run() {
                return [select(-2), select(-1L), select(0), select(1UL), select(2), select(3),
                    select("1"), select(true), select(1.5), select(4294967297L), select(18446744073709551615UL)];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 10, 20, 0, 20, 30, 0, 0, 0, 0, 0, 0 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BreakTargetsNearestSwitchAndContinueTargetsLoop(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var log = "";
                for (var i = 0, j = 1; i < 5; i++, j++) {
                    switch (i) {
                        case 0: while (true) { log += "a"; break; } break;
                        case 1: try { break; } finally { log += "b"; }
                        case 2: try { log += "c"; } finally { continue; }
                        case 3: try { log += "d"; } finally { break; }
                        default: switch (j) { case 5: log += "e"; break; }
                    }
                    log += ".";
                }
                return log;
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal("a.b.cd.e.", TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task InitializerCapturesBranchAndIterationLocals()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var n = 99, read, reads = [];
            switch (1) { case 1: var n; [n] = [7]; read = () => n; }
            for (const item in [3, 4]) reads.push(() => item);
            export func run() { return [read(), n, reads[0](), reads[1]()]; }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 7, 99, 3, 4 }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task LoadedConstantsNativeFunctionsAndBlockUseTheSameMatchingRules()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export const tag = 2;
            export enum Mode { Read, Write }
            export native func select(int32 x,) int32 {
                switch (x) { case Mode.Read: return 10; case Mode.Write: return 11; default: return 12; }
            }
            """);
        using var scope = domain;
        using var block = engine.CompileBlock("""
            import m from './main';
            switch (input) {
                case m.Mode.Write: return m.select(1,);
                case m.tag: return m.select(9);
                default: return 0;
            }
            """, new CompileBlockOptions { Domain = domain, Parameters = ["input"] });
        ScriptAssert.Equal(11, block.Invoke(ScriptDatum.FromNumber(1)));
        ScriptAssert.Equal(12, block.Invoke(ScriptDatum.FromNumber(2)));
        ScriptAssert.Equal(0, block.Invoke(ScriptDatum.FromString("2")));
    }

    [Fact]
    public async Task PatchedSwitchUsesNewLabelsAndLocalClosures()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var f;
                switch (2) { case 2: var x = 4; f = () => x; default: var x = 1; f = () => x; }
                return f();
            }
            """, enableHotReload: true);
        using var scope = domain;
        ScriptAssert.Equal(4, TestWorkspace.Execute(domain, "run"));
        domain.DynamicPatch(workspace.MemorySource("main.as", """
            @module(TEST);
            export func run() { switch (2) { case 1: return 3; default: return 5; } }
            """), HotPatchType.Incremental);
        ScriptAssert.Equal(5, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task SkippedDeclarationsKeepNullAndSelectorErrorsBypassDefault()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var calls = 0;
            func fail() { calls++; throw "stop"; }
            export func run() {
                if (false) const a = 1, b = 2;
                var state = 0;
                try { switch (fail()) { case 0: state = 1; default: state = 2; } }
                catch { state += 10; }
                return [a, b, calls, state];
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object?[] { null, null, 1, 10 }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task ContextualKeywordsAndCommaListsKeepScopeAndOrder()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export const first = 1, second = first + 1;
            func switch(a, b = 3,) { return a + b; }
            export func run() {
                var Number x = second, y = switch(x,), [z] = [y + 1], {a: w} = {a: z + 1};
                var case = (v,) => v * 2, default = 0;
                switch (x) {
                    case 2: case(5); default = case(w,);
                    default: default = -1;
                }
                return [x, y, z, w, default, switch(1, 2,)];
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 2, 5, 6, 7, 14, 3 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("for (const x in [1]) { x++; }")]
    [InlineData("switch (1) { case 1: const x = 1; x++; }")]
    [InlineData("for (const x in [1]) { var write = () => { x++; }; }")]
    public async Task InitializerHonorsLocalConstants(string source)
    {
        using var workspace = new TestWorkspace();
        var ex = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync($"@module(TEST); {source}"));
        Assert.Equal("AS2202", ex.FirstDiagnostic.Code);
    }

    [Theory]
    [InlineData("switch (x) {}")]
    [InlineData("switch (x) { default: break; }")]
    [InlineData("switch (x) { case 0: case 1: break; }")]
    [InlineData("switch (x) { case 1: break; default: break; case 2: break; }")]
    [InlineData("switch (x) { case x: break; }")]
    [InlineData("switch (x) { case run(1): break; }")]
    [InlineData("switch (x) { case 0: continue; }")]
    [InlineData("switch (x) { case 0: var f = () => { break; }; }")]
    [InlineData("var a = 1,;")]
    [InlineData("const a = 1, b = 2; b++;")]
    [InlineData("run(1,,);")]
    [InlineData("var f = (n,,) => n;")]
    public async Task InvalidFormsAreRejected(string body)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync($"@module(TEST); export func run(x) {{ {body} }}"));
    }

    [Theory]
    [InlineData("1, 1L")]
    [InlineData("1UL, 1.0")]
    [InlineData("-0, 0")]
    [InlineData("E.A, E.B")]
    public async Task DuplicateLabelsReportTheOriginalLocation(string labels)
    {
        using var workspace = new TestWorkspace();
        var ex = await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            $"@module(TEST); enum E {{ A = 1, B = 1 }} export func run(x) {{ switch (x) {{ case {labels}: break; }} }}"));
        Assert.Contains("Duplicate case label. First defined at", ex.Message);
    }
}
