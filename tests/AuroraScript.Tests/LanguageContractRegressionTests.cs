using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class LanguageContractRegressionTests
{
    public static TheoryData<CompilationMode> Modes => new()
    {
        CompilationMode.Dynamic,
        CompilationMode.OnlyRun,
#if NET9_0_OR_GREATER
        CompilationMode.Persistence,
#endif
    };

    [Theory]
    [InlineData("var f = (1, x) => x;", "lambda parameter")]
    [InlineData("var f = (x + 1, y) => y;", "lambda parameter")]
    [InlineData("var f = (x, x) => x;", "Duplicate parameter")]
    [InlineData("func f(x = tick()) { return x; }", "default cannot contain a function call")]
    [InlineData("var f = (x = [1, tick()]) => x;", "default cannot contain a function call")]
    [InlineData("func f(x = new Array(1)) { return x; }", "default cannot contain a function call")]
    public async Task InvalidParametersAreRejectedDuringParsing(string declaration, string message)
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST);\n" + declaration));
        Assert.Equal(AuroraCompilationStage.Parsing, error.FirstDiagnostic.Stage);
        Assert.Contains(message, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, error.FirstDiagnostic.Location.StartLine);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ImpossibleContractsAreRejectedDuringCompilation(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        foreach (var source in new[]
        {
            "func f(Number n = 'bad') { return n; }",
            "func f(Number ...items) { return items; }",
            "func f() { const x = 0; for (x in [1]) { } }",
            "type F(Number n) Number; type Box { F f; } func apply(Box box) { return box.f('bad'); }",
            "type F(Number n) Number; func apply(f) { return (f as F)(); }"
        })
            await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync("@module(TEST);\n" + source, mode));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task DefaultsAndRestUseTheActualArgumentCount(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func rest(first, Array ...xs) { return xs; }
            export func run() {
                var count = 0;
                var f = (n = ++count) => n;
                func previous(a, b = a) { return b; }
                var left = rest(0);
                left.push(7);
                return [f(9), f(null), count, f(), count, previous(5),
                    rest(0, ...[1, 2, 3, 4, 5, 6, 7, 8]), rest(), left];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object?[] { 9, null, 0, 1, 1, 5,
                new object[] { 1, 2, 3, 4, 5, 6, 7, 8 }, Array.Empty<object>(), new object[] { 7 } },
                TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task WeakBindingsAndMemberAssignmentsPreserveObservableValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type F();
            func id(x) { return x; }
            func f(Number x) Number { return x; }
            export func run() {
                { var f = 1; }
                f = x => x;
                var local = 1 + 2; local = 'text';
                var n = 2147483647;
                var i = 0; var a = [{F: 10}, {F: 20}];
                a[i++].F += 5;
                var v; for (v in [2, 3]) { }
                return [local, n + 1, id(n) + 1, i, a[0].F, a[1].F, v, f('a'), (f)('b')];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { "text", 2147483648d, 2147483648d, 1, 15, 20, 3, "a", "b" },
                TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task FieldReadsProduceTheContractedIntegerRepresentation(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Exact { int64 a; uint64 b; }
            func read(Exact p) { return [p.a, p.b]; }
            func delayed(Exact p) { return () => p.a; }
            export func run() {
                var p = new Exact { a: 1, b: 5L };
                var values = read(p);
                return [values[0], values[1], typeof p.a, typeof p.b, delayed(p)()];
            }
            """, mode);
        using (domain)
        {
            var values = Assert.IsType<ScriptArray>(TestWorkspace.Execute(domain, "run").Object);
            Assert.Equal(ValueKind.Int64, values.GetElement(0).Kind);
            Assert.Equal(1L, values.GetElement(0).Int64);
            Assert.Equal(ValueKind.UInt64, values.GetElement(1).Kind);
            Assert.Equal(5UL, values.GetElement(1).UInt64);
            ScriptAssert.Equal("int64", values.GetElement(2));
            ScriptAssert.Equal("uint64", values.GetElement(3));
            Assert.Equal(ValueKind.Int64, values.GetElement(4).Kind);
            Assert.Equal(1L, values.GetElement(4).Int64);
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task EscapedCallablesCheckArgumentsAndResultsAtEveryArity(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Action() void;
            type F(Number n) Number;
            type Box { F f; }
            type Wide(a, b, c, d, e, f, g, int64 last) int64;
            func raw() { return 7; }
            func id(n) { return n; }
            func wrong(n) { return 'wrong'; }
            func last(a, b, c, d, e, f, g, h) { return h; }
            func alias(Action f) { var a = f; return [f(), a(), (() => f)()()]; }
            func named() F { return wrong; }
            func field(Box b, n) { return b.f(n); }
            export func run() { return alias(raw); }
            export func badResult() { return named()(1); }
            export func badField() { return field(new Box {f: id}, 'bad'); }
            export func badCast(n) { return (id as F)(n); }
            export func badCount() { var f = id as F; return f(); }
            export func wide() { var table = [last as Wide]; return table[0](...[1,2,3,4,5,6,7,8]); }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object?[] { null, null, null }, TestWorkspace.Execute(domain, "run"));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "badResult"));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "badField"));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "badCast", arguments: [ScriptDatum.False]));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "badCount"));
            var wide = TestWorkspace.Execute(domain, "wide");
            Assert.Equal(ValueKind.Int64, wide.Kind);
            Assert.Equal(8L, wide.Int64);
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ImportedContractsUseTheDeclaringTypes(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("lib.as", """
            type Inner { Number n; }
            export type Point { Inner p; }
            export func make(Number n) Point { return new Point {p: new Inner {n:n}}; }
            export type Callback(Point p) Number;
            export native func read(Point p) Number { return p.p.n; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import lib from './lib';
            type Inner { String text; }
            func caller(lib.Callback f) { return f(lib.make(5)); }
            func read(lib.Point p) Number { return p.p.n; }
            func shadow(lib) { return lib.Point; }
            func write(p) { p.p = new Inner {text: 'bad'}; }
            export func run() { return [lib.read(lib.make(3)), caller(read), shadow({Point: 8})]; }
            export func invalid() { write(lib.make(1)); }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { 3, 5, 8 }, TestWorkspace.Execute(domain, "run"));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "invalid"));
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ForwardedHostCallbackKeepsTheCallerModuleAndIdentity(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("lib.as", """
            @module(LIB);
            export type Read() String;
            export func view(f) Read { return f; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import lib from './lib';
            export func run(f) {
                var checked = lib.view(f);
                return [checked(), checked == (checked as lib.Read), checked == (f as lib.Read)];
            }
            """, mode);
        using (domain)
        {
            var callback = new BondingFunction((ScriptContext ctx, ScriptObject receiver, Span<ScriptDatum> args,
                ref ScriptDatum result) => result = ScriptDatum.FromString(ctx.Module.Name));
            ScriptAssert.Equal(new object[] { "TEST", true, true },
                TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(callback)]));
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ReusingAnEscapedCallableHasBoundedAllocation(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type F(Number n) Number;
            func id(n) { return n; }
            export func run(Number count) {
                var target = id;
                var total = 0;
                for (var i = 0; i < count; i++) {
                    var f = target as F;
                    total += f(i);
                }
                return total;
            }
            """, mode);
        using (domain)
        {
            ScriptDatum[] arguments = [ScriptDatum.FromNumber(10000)];
            TestWorkspace.Execute(domain, "run", arguments: arguments);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = TestWorkspace.Execute(domain, "run", arguments: arguments);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            ScriptAssert.Equal(49995000, result);
            Assert.InRange(allocated, 0, 2048);
        }
    }

    public sealed class NullableHost
    {
        public static int? Read(bool present) => present ? 7 : null;
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task NullableResultsSurviveNativeStorageAndCheckedReturns(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("main.as", """
            @module(TEST);
            func nullable(String s) { return s as Null; }
            export func run(flag) { var n = Host.Read(flag); return [n, typeof n, nullable(null)]; }
            export func required() Number { return Host.Read(false); }
            export func swallowed() Number { try { throw 1; } finally { } }
            """);
        var engine = workspace.CreateEngine(mode, assemblyOut: Path.Combine(workspace.Root, "test-output.dll"),
            configureRuntime: runtime => runtime.RegisterCLRType<NullableHost>("Host"));
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object?[] { null, "null", null }, TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.False]));
        ScriptAssert.Equal(new object?[] { 7, "number", null }, TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.True]));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "required"));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "swallowed"));
    }
}
