using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class DeclarationBoundaryTests
{
    [Theory]
    [InlineData("static const int64 LARGE = 9007199254740992L;")]
    [InlineData("static const uint64 HIGH = 18446744073709551614UL;")]
    [InlineData("static const String EMPTY = null;")]
    [InlineData("static const String NONE = \"\";")]
    public async Task MismatchedNativeConstantsFailAtLinkTime(string member)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("native.global.as", "@global(); declare type Stats { " + member + " }");
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); export func run() { return 1; }", nativeTypes: true));
        Assert.Contains("does not match the native export", error.Message);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NativeConstantsPreserveExactTypesThroughDirectAndDynamicAccess(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var options = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(Host.StatsSupport)));
        var declarations = options.Compiler.GenerateNativeDeclarations();
        Assert.Contains("static const int8 SBYTE = -128;", declarations);
        Assert.Contains("static const uint8 BYTE = 255;", declarations);
        Assert.Contains("static const int16 SHORT = -32768;", declarations);
        Assert.Contains("static const uint16 USHORT = 65535;", declarations);
        Assert.Contains("static const int32 MIN = -2147483648;", declarations);
        Assert.Contains("static const uint32 RED = 0xFFFF0000;", declarations);
        Assert.Contains("static const int64 LOW = -9223372036854775808L;", declarations);
        Assert.Contains("static const int64 LARGE = 9007199254740993L;", declarations);
        Assert.Contains("static const uint64 HIGH = 18446744073709551615UL;", declarations);
        Assert.Contains("""static const String EMPTY = "";""", declarations);
        Assert.Contains("static const String NONE = null;", declarations);
        Assert.Contains("""static const String LABEL = "text \"\\\n\r\t\0\b\f\a\v中文";""", declarations);
        workspace.WriteSource("native.global.as", declarations);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func direct() {
                return [Stats.MIN, Stats.RED, Stats.BLACK, Stats.LOW, Stats.HIGH, Stats.LARGE,
                    Stats.BYTE, Stats.SBYTE, Stats.SHORT, Stats.USHORT, Stats.SINGLE,
                    Stats.LABEL, Stats.EMPTY, Stats.NONE];
            }
            func read(o) {
                return [o.MIN, o.RED, o.BLACK, o.LOW, o.HIGH, o.LARGE,
                    o.BYTE, o.SBYTE, o.SHORT, o.USHORT, o.SINGLE,
                    o.LABEL, o.EMPTY, o.NONE];
            }
            export func dynamicRead() { return read(Stats); }
            export native func color() uint32 { return Stats.RED; }
            export native func mask() uint64 { return Stats.HIGH; }
            export native func text() String { return Stats.NONE; }
            """, mode, nativeTypes: true);
        using var scope = domain;
        foreach (var method in new[] { "direct", "dynamicRead" })
        {
            var values = Assert.IsType<ScriptArray>(TestWorkspace.Execute(domain, method).Object);
            ScriptAssert.Equal((double)int.MinValue, values.GetElement(0));
            ScriptAssert.Equal((double)Host.StatsSupport.Red, values.GetElement(1));
            ScriptAssert.Equal((double)Host.StatsSupport.Black, values.GetElement(2));
            Assert.Equal(ValueKind.Int64, values.GetElement(3).Kind);
            Assert.Equal(long.MinValue, values.GetElement(3).Int64);
            Assert.Equal(ValueKind.UInt64, values.GetElement(4).Kind);
            Assert.Equal(ulong.MaxValue, values.GetElement(4).UInt64);
            Assert.Equal(Host.StatsSupport.Large, values.GetElement(5).Int64);
            ScriptAssert.Equal(255, values.GetElement(6));
            ScriptAssert.Equal(-128, values.GetElement(7));
            ScriptAssert.Equal(-32768, values.GetElement(8));
            ScriptAssert.Equal(65535, values.GetElement(9));
            Assert.Equal((double)Host.StatsSupport.SingleValue, values.GetElement(10).Number);
            ScriptAssert.Equal(Host.StatsSupport.Label, values.GetElement(11));
            ScriptAssert.Equal("", values.GetElement(12));
            ScriptAssert.Equal(null, values.GetElement(13));
        }
        ScriptAssert.Equal((double)Host.StatsSupport.Red, TestWorkspace.Execute(domain, "color"));
        Assert.Equal(ulong.MaxValue, TestWorkspace.Execute(domain, "mask").UInt64);
        ScriptAssert.Equal(null, TestWorkspace.Execute(domain, "text"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NativeOverloadsRoundTripWithoutChangingDispatch(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var options = EngineOptions.Default.WithCompiler(c =>
        {
            c.SourceResolver = Core.ScriptSources.FileSystem(workspace.Root);
            c.WithNativeTypes(typeof(Host.OverloadProbe));
        }).WithCompiler(c => c.Mode = mode);
        if (mode == CompilationMode.Persistence)
            options = options.WithOutput(o => o.AssemblyFile = System.IO.Path.Combine(workspace.Root, "probe.dll"));
        var globals = options.Compiler.GenerateNativeDeclarations();
        Assert.Contains("constructor(int32 size = 2);", globals);
        Assert.Contains("func echo(float64 value) float64;", globals);
        Assert.Contains("func echo(value);", globals);
        Assert.Contains("float64 sentinel = Number.NaN, float64 high = Number.POSITIVE_INFINITY, float64 low = Number.NEGATIVE_INFINITY", globals);
        Assert.Contains("func echo(String value) String;", globals);
        Assert.Contains("static func pick(float64 value) float64;", globals);
        Assert.Contains("static func pick(String value) String;", globals);
        Assert.Contains("static func pick(...values);", globals);
        Assert.Contains("float64 factor = -1.5, Boolean positive = false, String label = null", globals);
        Assert.Contains("String value = \"a\\\"\\\\b\"", globals);
        workspace.WriteSource("main.as", """
            @module(TEST);
            export func run() {
                const Probe probe = new Probe();
                return [probe.echo(3), probe.echo("one"), Probe.pick(7), Probe.pick("two"),
                    Probe.pick("many", 1), Probe.defaults(), Probe.quote()];
            }
            """);
        foreach (var source in new[] { "@global();", globals })
        {
            workspace.WriteSource("global.as", source);
            var engine = new AuroraEngine(options);
            await engine.BuildAsync("main.as");
            using var domain = engine.CreateDomain();
            ScriptAssert.Equal(new object[] { 3, "one", 7, "two", "many", -1.5, "a\"\\b" },
                TestWorkspace.Execute(domain, "run"));
        }
    }

    [Theory]
    [InlineData("func echo(String value) Number;")]
    [InlineData("static func pick(Boolean value) String;")]
    [InlineData("static func pick(String value) Number;")]
    [InlineData("static func defaults(Number factor = 5, Boolean positive = false, String label = null) Number;")]
    public async Task NativeOverloadValidationRejectsMismatchedSignatures(string member)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("global.as", "@global(); declare type Probe { " + member + " }");
        workspace.WriteSource("main.as", "@module(TEST); export func run() { return 1; }");
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.SourceResolver = Core.ScriptSources.FileSystem(workspace.Root);
            c.WithNativeTypes(typeof(Host.OverloadProbe));
        }));
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() => engine.BuildAsync("main.as"));
        Assert.Contains("native export", error.Message);
    }

    [Fact]
    public async Task GeneratedNativeDeclarationsRoundTripSelectedExports()
    {
        using var workspace = new TestWorkspace();
        var options = EngineOptions.Default.WithCompiler(c =>
        {
            c.SourceResolver = Core.ScriptSources.FileSystem(workspace.Root);
            c.WithNativeTypes(typeof(Host.Vec2), typeof(Host.StatsSupport), typeof(Host.IndexedBox));
        });
        var source = options.Compiler.GenerateNativeDeclarations();
        Assert.StartsWith("@global();", source);
        Assert.Contains("declare type Vec2 {", source);
        Assert.Contains("constructor(float64 x, float64 y);", source);
        Assert.Contains("var float64 value;", source);
        Assert.Contains("func add(Vec2 other) Vec2;", source);
        Assert.Contains("static const float64 DIMENSIONS = 2;", source);
        Assert.Contains("static const Boolean DISABLED = false;", source);
        Assert.Contains("static const float64 OFFSET = -0.125;", source);
        Assert.Contains("static const float64 UNBOUNDED = Number.POSITIVE_INFINITY;", source);
        Assert.Contains("static const float64 UNDEFINED = Number.NaN;", source);
        Assert.Contains("const int32 limit;", source);
        Assert.Contains("const int32 size;", source);
        Assert.Contains("static func hasEngine() Boolean;", source);
        Assert.Contains("static func sameThis(Object other) Boolean;", source);
        Assert.Contains("static func restCount(...values) float64;", source);
        Assert.Contains("static func spanCount(...values) float64;", source);
        Assert.Contains("static func int8Array(Int8Array value) Int8Array;", source);
        Assert.Contains("func clear() void;", source);
        Assert.Contains("func numbers(float64 first = 10, float64 ...values) float64;", source);
        Assert.DoesNotContain("func custom(", source);
        Assert.DoesNotContain("WriteTypedDocument", source);
        Assert.DoesNotContain("declare type Array", source);
        Assert.Equal(source, EngineOptions.Default.WithCompiler(c =>
            c.WithNativeTypes(typeof(Host.IndexedBox), typeof(Host.StatsSupport), typeof(Host.Vec2))).Compiler.GenerateNativeDeclarations());
        workspace.WriteSource("global.as", source);
        workspace.WriteSource("main.as", """
            @module(TEST);
            export func run() {
                const Vec2 p = new Vec2(3, 4);
                return [p.length(), Vec2.length(3, 4), Stats.mean(1, 3), Vec2.DIMENSIONS, Stats.DISABLED, Stats.OFFSET];
            }
            """);
        var engine = new AuroraEngine(options);
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object[] { 5, 5, 2, 2, false, -0.125 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task IndexedFieldOperationsPreserveTheContractAndEvaluateKeysOnce(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type P { int32 x; }
            export func run(bad, key) {
                var raw = new P { x: 2147483647, extra: 2 };
                var P p = raw;
                var hits = 0;
                var failures = 0;
                func next() { hits++; return key; }
                try { p['x'] = bad; } catch { failures++; }
                try { p[next()] = bad; } catch { failures++; }
                try { p[next()]++; } catch { failures++; }
                try { p['x'] += 1; } catch { failures++; }
                try { delete p[next()]; } catch { failures++; }
                var before = raw.x;
                p[next()] = 1;
                var old = p[next()]++;
                var current = ++p['x'];
                p[next()] += 2;
                p['extra'] *= 3;
                try { raw.x = bad; } catch { failures++; }
                return [failures, hits, before, old, current, p.extra, p[next()], p['x']];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 6, 6, int.MaxValue, 1, 3, 6, 5, 5 },
            TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromString("bad"), ScriptDatum.FromString("x")]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task IndexedCallbacksKeepArgumentAndResultChecks(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type F(Number n) Number;
            type C { F f; }
            type Box { C item; }
            export func run(key, bad) {
                var Box b = new Box { item: new C { f: x => x } };
                var fails = 0;
                var c = b['item'];
                var g = c[key];
                var h = c['f'];
                try { c['f'](bad); } catch { fails++; }
                try { c[key](bad); } catch { fails++; }
                try { g(bad); } catch { fails++; }
                try { h(...[bad]); } catch { fails++; }
                var result = c[key](3) + c['f'](2);
                c[key] = x => bad;
                try { c[key](1); } catch { fails++; }
                try { c['f'](1); } catch { fails++; }
                return [fails, result];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 6, 5 }, TestWorkspace.Execute(domain, "run",
            arguments: [ScriptDatum.FromString("f"), ScriptDatum.FromString("bad")]));
    }

    [Theory]
    [InlineData("p.x = 'bad';")]
    [InlineData("p['x'] = 'bad';")]
    [InlineData("p['f']('bad');")]
    [InlineData("delete p.x;")]
    [InlineData("delete p['x'];")]
    public async Task KnownFieldsAreCheckedStatically(string operation)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            "@module(TEST); type F(Number x) Number; type P { Number x; F f; } export func run(P p) { " + operation + " }"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task InlineMethodsSupportVoidAndTypedCalls(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Task { String name; func method() void; func scale(Number n) Number; }
            export func run(key, bad) {
                var hits = 0;
                var failures = 0;
                var Task item = new Task { name: 'demo', method: () => { hits++; return 123; }, scale: n => n * 2 };
                item.method();
                var alias = item.method;
                var discarded = alias();
                item['method']();
                item[key]();
                var scale = item.scale;
                try { scale(bad); } catch { failures++; }
                try { item['scale'](bad); } catch { failures++; }
                var result = item.scale(3);
                item.scale = n => bad;
                try { item.scale(1); } catch { failures++; }
                return [hits, discarded == null, failures, result];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 4, true, 3, 6 }, TestWorkspace.Execute(domain, "run",
            arguments: [ScriptDatum.FromString("method"), ScriptDatum.FromString("bad")]));
    }

    [Theory]
    [InlineData("type T { func f() void; Number f; }")]
    [InlineData("type T { func f(Missing x) void; }")]
    [InlineData("type T { func f() Missing; }")]
    [InlineData("type T { func f(Number x) void; } export func run(T t) { t.f('bad'); }")]
    [InlineData("type T { func f() void; } export func run(T t) { t.f(1); }")]
    public async Task InvalidMethodsFailCompilation(string declaration)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            "@module(TEST); " + declaration));
    }

    [Theory]
    [InlineData("var F f = wrong;")]
    [InlineData("var f = wrong as F;")]
    [InlineData("var F f = null; f = wrong;")]
    [InlineData("var F f = () => 1;")]
    [InlineData("var C obj = new C { f: wrong };")]
    [InlineData("c.f = wrong;")]
    [InlineData("c['f'] = wrong;")]
    [InlineData("return wrong;")]
    public async Task KnownCallableSignaturesMustMatchAtEveryBoundary(string operation)
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            "@module(TEST); type F(Number n) Number; type C { func f(Number n) Number; } " +
            "func wrong() Number { return 1; } export func run(C c) F { " + operation + " return null; }"));
        Assert.Contains("expected 1 parameters", error.Message);
    }

    [Theory]
    [InlineData("declare type F(Missing v) Number;", "Missing")]
    [InlineData("declare type F() Missing;", "Missing")]
    [InlineData("declare type External { void value; }", "void")]
    [InlineData("declare type External { func run(void n) void; }", "void")]
    [InlineData("declare type External { constructor(void n); }", "void")]
    [InlineData("declare type F() void; declare type Bad(a,a);", "Duplicate parameter")]
    public async Task InvalidAmbientSignaturesPointAtTheOriginalDeclaration(string declaration, string text)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("global.as", "@global();\n" + declaration);
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); export func run() { return 1; }"));
        Assert.EndsWith("global.as", error.FileName);
        Assert.Equal(2, error.LineNumber);
        Assert.Contains(text, error.Message);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task TypedCallbacksRejectPlainObjectsWithoutInvokingGetters(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type P { Number x; Number y; }
            type F(P p) Number;
            type Job { func method(P p) Number; }
            var P item = null;
            var F stored = target;
            func target(p) { return 1; }
            export func make() { return new P { x: 1, y: 1 }; }
            export func run(P obj) {
                item = obj;
                var sum = item.x + item['x'];
                var F f = target;
                sum += f(obj);
                f = target;
                sum += f(obj);
                var alias = f;
                sum += alias(obj);
                var Job job = new Job { method: target };
                job.method = target;
                sum += job.method(obj);
                sum += job['method'](obj);
                sum += stored(obj);
                var F copy = alias;
                return sum + copy(obj);
            }
            """, mode);
        using var scope = domain;
        var obj = new ScriptObject();
        var hits = 0;
        foreach (var name in new[] { "x", "y" })
            obj.Define(name, ScriptDatum.FromObject(new BondingGetter((ScriptObject _, ref ScriptDatum value) =>
            {
                hits++;
                value = ScriptDatum.FromNumber(1);
            })));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(obj)]));
        Assert.Equal(0, hits);
        ScriptAssert.Equal(9, TestWorkspace.Execute(domain, "run", arguments: [TestWorkspace.Execute(domain, "make")]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ImportedInlineMethodsResolveTheirOwnTypes(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("work.as", """
            @module(WORK);
            type Result { Number n; }
            export type Task { func method() Result; }
            export func make() Result { return new Result { n: 2 }; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import work from 'work';
            type Result { String n; }
            type Other { func method() String; }
            export func run() {
                var Other other = new Other { method: () => 'ok' };
                var count = 0;
                for (var work.Task item in [new work.Task { method: work.make }]) {
                    count += item.method().n;
                }
                return [count, other.method()];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 2, "ok" }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("constructor(String x);")]
    [InlineData("constructor(Number x, String y);")]
    [InlineData("String x;")]
    [InlineData("func missing() Number;")]
    [InlineData("func length() String;")]
    [InlineData("static func from(Number x, Number y) String;")]
    [InlineData("static const String DIMENSIONS;")]
    [InlineData("static const Number DIMENSIONS = 3;")]
    [InlineData("static func add(Vec2 other) Vec2;")]
    public async Task NativeDeclarationsMustMatchRegisteredExports(string member)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("global.as", "@global();\ndeclare type Vec2 { " + member + " }");
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); export func run() { return 1; }", nativeTypes: true));
        Assert.EndsWith("global.as", error.FileName);
        Assert.Equal(2, error.LineNumber);
        Assert.Contains("native export", error.Message, System.StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task TypedHostGlobalsCheckInputsOutputsAndAliases(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("global.as", """
            @global();
            declare func echo(Number n) Number;
            declare func broken() Number;
            declare var Number rate;
            declare const Number invalid;
            """);
        var calls = 0;
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(bad) {
                var failures = 0;
                var alias = echo;
                try { echo(bad); } catch { failures++; }
                try { alias(bad); } catch { failures++; }
                try { broken(); } catch { failures++; }
                try { var x = invalid; } catch { failures++; }
                try { rate = bad; } catch { failures++; }
                return [failures, echo(rate), alias(2)];
            }
            """, mode, configureGlobal: global =>
        {
            global.Define("echo", (System.Func<int, int>)(n => { calls++; return n; }));
            global.Define("broken", (System.Func<string>)(() => "bad"));
            global.Define("rate", 3);
            global.Define("invalid", "bad");
        });
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 5, 3, 2 }, TestWorkspace.Execute(domain, "run",
            arguments: [ScriptDatum.FromString("bad")]));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DynamicFunctionValuesAreCheckedBeforeEntry(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type F(Number n) Number;
            type Loose(n);
            type Job { func method(Number n) Number; }
            var hits = 0;
            func zero() { hits++; return 1; }
            func text(String n) Number { hits++; return 1; }
            func output(n) String { hits++; return 'bad'; }
            func pick(value) { return value; }
            func accept(F f) { hits++; }
            func result(value) F { return value; }
            export func run() {
                var failures = 0;
                var bad = pick(zero);
                try { var F f = bad; } catch { failures++; }
                try { accept(bad); } catch { failures++; }
                try { var f = bad as F; } catch { failures++; }
                try { result(bad); } catch { failures++; }
                try { var F f = pick(text); } catch { failures++; }
                try { var F f = pick(output); } catch { failures++; }
                var obj = { method: bad };
                try { var Job j = new Job {method: obj.method}; } catch { failures++; }
                obj.method = x => x;
                var Job job = new Job {method: obj.method};
                try { job.method = bad; } catch { failures++; }
                var before = job.method(5);
                try { job['method'] = bad; } catch { failures++; }
                var n = hits;
                var Loose loose = bad;
                return [failures, n, before, loose(1, 2)];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 9, 0, 5, 1 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task TypedViewsAndWideFunctionsKeepTheirSignature(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type F(Number n) Number;
            type G(String n) Number;
            type Many(a,b,c,d,e,f,g,h) Number;
            func pick(value) { return value; }
            func defaults(n = 3) { return n; }
            func eight(a,b,c,d,e,f,g,h) { return h; }
            func rest(first, ...others) { return first; }
            export func run() {
                var fails = 0;
                var F f = pick(defaults);
                var alias = f;
                try { var G wrong = alias; } catch { fails++; }
                try { var F wrong = pick(eight); } catch { fails++; }
                try { var Many wrong = pick(defaults); } catch { fails++; }
                var Many wide = pick(eight);
                var F ok = pick(rest);
                return [fails, f(2), wide(1,2,3,4,5,6,7,8), ok(4)];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 3, 2, 8, 4 }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task BrokenGlobalHeaderIsDiagnosedEvenWhenNotImported()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("global.as", "/* header */ @global( ; declare type F() void;");
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); export func run() { return 1; }"));
        Assert.EndsWith("global.as", error.FileName);
    }

    [Fact]
    public void GlobalIndexPreservesCompletedSignaturesAndTheirLocations()
    {
        var index = Compiler.GlobalDeclarations.GlobalDeclarationScanner.BuildIndex([
            ("globals.as", "// file\n@global();\ndeclare type F(Number x) Number;\ndeclare type Bad(a,a);")
        ]);
        Assert.Single(index.Diagnostics);
        Assert.True(index.CallableTypes.ContainsKey("F"));
        Assert.Same(index.CallableTypes["F"], index.Declarations["F"].Symbol);
        Assert.Equal(3, index.Declarations["F"].NameRange.StartLine);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task DeepStructuresUseIdentityAndValidateLeafWrites(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Node { Number n; Node next; }
            type Branch { Branch next; Number n; }
            export func build() {
                var leaf = new Node { n: 1, next: null };
                var Node node = leaf;
                for (var i = 0; i < 20000; i++) node = new Node { n: i, next: node };
                leaf.next = node;
                return [leaf, node];
            }
            export func check(raw) {
                var head = raw as Node;
                try { var tree = raw as Branch; } catch { return head.n; }
                return -1;
            }
            """, mode);
        using var scope = domain;
        var list = Assert.IsType<ScriptArray>(TestWorkspace.Execute(domain, "build").Object);
        var leaf = list[0].Object;
        Assert.Throws<AuroraRuntimeException>(() => leaf.Define("n", ScriptDatum.FromString("bad")));
        ScriptAssert.Equal(1, TestWorkspace.Execute(domain, "check", arguments: [list[0]]));
        ScriptAssert.Equal(19999, TestWorkspace.Execute(domain, "check", arguments: [list[1]]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task SharedDynamicSubtreesAreNeverTraversed(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Leaf { Number x; }
            type Pair { Leaf a; Number sep; Leaf b; }
            export func run(value) {
                try { var Pair pair = value as Pair; return 1; } catch { return 0; }
            }
            """, mode);
        using var scope = domain;
        var leaf = new ScriptObject();
        var pair = new ScriptObject();
        var trace = "";
        var x = ScriptDatum.FromNumber(1);
        void Getter(ScriptObject owner, string name, System.Func<ScriptDatum> read) =>
            owner.Define(name, ScriptDatum.FromObject(new BondingGetter((ScriptObject _, ref ScriptDatum result) =>
            {
                trace += name;
                result = read();
            })));
        Getter(leaf, "x", () => x);
        Getter(pair, "a", () => ScriptDatum.FromObject(leaf));
        Getter(pair, "sep", () => ScriptDatum.FromNumber(0));
        Getter(pair, "b", () => ScriptDatum.FromObject(leaf));
        ScriptDatum Run() => TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(pair)]);
        ScriptAssert.Equal(0, Run());
        Assert.Empty(trace);
        x = ScriptDatum.FromString("changed");
        ScriptAssert.Equal(0, Run());
        Assert.Empty(trace);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task CallableBoundariesRejectAccessorsAndMismatchedTags(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Action() void;
            type Loose();
            export func run(value) {
                var rejected = 0;
                try { var Action strong = value; } catch { rejected++; }
                try { var Loose weak = value; } catch { rejected++; }
                return rejected;
            }
            """, mode);
        using var scope = domain;
        var getter = ScriptDatum.FromBondingGetter((ScriptObject _, ref ScriptDatum result) =>
            throw new System.InvalidOperationException());
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "run", arguments: [getter]));
        foreach (var kind in new[] { ValueKind.Function, ValueKind.ClrFunction, ValueKind.ClrBonding })
        {
            var tagged = ScriptDatum.FromObject(new ScriptObject());
            tagged.Kind = kind;
            ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "run", arguments: [tagged]));
        }
        ScriptAssert.Equal(0, TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.Null]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task CheckedCallbackViewsAreReusedOnlyWithinTheirDomain(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (engine, first) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type F(Number n) Number;
            export func target(n) { return n; }
            export func bind(value) { var F f = value; return f; }
            export func get() { return target; }
            """, mode);
        using var scope = first;
        using var second = engine.CreateDomain();
        var target = TestWorkspace.Execute(first, "get");
        ScriptDatum Bind(ScriptDomain domain, ScriptDatum value) =>
            TestWorkspace.Execute(domain, "bind", arguments: [value]);
        var view = Bind(first, target);
        Assert.NotSame(target.Object, view.Object);
        Assert.Same(view.Object, Bind(first, target).Object);
        Assert.Same(view.Object, Bind(first, view).Object);
        Assert.NotSame(view.Object, Bind(second, target).Object);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task GetterProducingFreshNodesCannotGrowTheCheckIndefinitely(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Node { Node next; }
            export func run(value) {
                try { var Node head = value as Node; return 1; } catch { return 0; }
            }
            """, mode);
        using var scope = domain;
        var reads = 0;
        var getter = ScriptDatum.Null;
        ScriptDatum Next()
        {
            var node = new ScriptObject();
            node.Define("next", getter);
            return ScriptDatum.FromObject(node);
        }
        getter = ScriptDatum.FromBondingGetter((ScriptObject _, ref ScriptDatum result) =>
            { reads++; result = Next(); });
        ScriptAssert.Equal(0, TestWorkspace.Execute(domain, "run", arguments: [Next()]));
        Assert.Equal(0, reads);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task ImportedTypesProtectNestedAndAliasedSlots(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("models.as", """
            @module(MODELS);
            export type Item { Number id; }
            export type Row { Item a; Item b; String title; }
            export func read(Row row) { return row.a.id; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import models from 'models';
            type Item { String id; }
            type Box { models.Row row; Item local; Number end; }
            export func make() {
                var a = new models.Item {id:7};
                return new Box { row:new models.Row {a:a,b:a,title:'title'},local:null,end:1 };
            }
            export func run(value) {
                try {
                    var Box box = value as Box;
                    return models.read(box.row);
                } catch { return 0; }
            }
            """, mode);
        using var scope = domain;
        var box = TestWorkspace.Execute(domain, "make").Object;
        var row = box.GetPropertyDatum(null, "row").Object;
        var item = row.GetPropertyDatum(null, "a");
        Assert.Same(item.Object, row.GetPropertyDatum(null, "b").Object);
        Assert.Throws<AuroraRuntimeException>(() => box.Define("local", item));
        Assert.Throws<AuroraRuntimeException>(() => box.Define("end", ScriptDatum.FromString("bad")));
        Assert.Throws<AuroraRuntimeException>(() => row.Define("title", ScriptDatum.FromNumber(0)));
        ScriptAssert.Equal(7, TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(box)]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task DeepAcyclicContractsRejectDynamicCyclesEvenWhenAllKeysExist(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var source = new System.Text.StringBuilder("@module(TEST);");
        for (var i = 0; i < 512; i++)
            source.Append($"type T{i} {{ T{i + 1} next; }}");
        source.Append("""
            type T512 { Number id; }
            export func run(value) {
                try { var T0 root = value as T0; return 1; } catch { return 0; }
            }
            """);
        var (_, domain) = await workspace.CompileModuleAsync(source.ToString(), mode);
        using var scope = domain;
        var node = new ScriptObject();
        node.Define("next", ScriptDatum.FromObject(node));
        ScriptDatum Run() => TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(node)]);
        ScriptAssert.Equal(0, Run());
        node.Define("id", ScriptDatum.FromNumber(1));
        ScriptAssert.Equal(0, Run());
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task KnownAndDynamicTargetsAgreeOnPartialAndVariadicContracts(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Partial(a, Number b) Number;
            type Wide(String name, Number b, Boolean c) Number;
            type Narrow(String name) Number;
            func target(String name, Number b, ...extra) Number { return b; }
            func identity(value) { return value; }
            func apply(Partial f, a) { return f(a, 5); }
            export func run() {
                var failures = 0;
                var raw = identity(target);
                var Partial fixed = target;
                var Partial late = raw;
                var Wide wide = target;
                var Wide dynamicWide = raw;
                try { var Narrow bad = raw; } catch { failures++; }
                try { fixed(1, 2); } catch { failures++; }
                try { late(1, 2); } catch { failures++; }
                try { apply(target, 1); } catch { failures++; }
                return [failures, fixed('x', 2), late('x', 3), wide('x', 4, true), dynamicWide('x', 5, true)];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 4, 2, 3, 4, 5 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task UndeclaredGetterCannotInvalidateADeclaredField(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Row { Number id; }
            export func make() { return new Row {id:1}; }
            export func run(value) {
                try {
                    var row = value as Row;
                    var sideEffect = row.extra;
                    return row.id;
                } catch { return 'rejected'; }
            }
            """, mode);
        using var scope = domain;
        var row = TestWorkspace.Execute(domain, "make").Object;
        var hits = 0;
        row.Define("extra", ScriptDatum.FromBondingGetter((ScriptObject owner, ref ScriptDatum result) =>
        {
            hits++;
            owner.Define("id", ScriptDatum.FromString("changed"));
            result = ScriptDatum.FromNumber(1);
        }));
        ScriptAssert.Equal("rejected", TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(row)]));
        Assert.Equal(1, hits);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task CallbackChecksFollowArgumentEffectsAtTheFixedCallLimit(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Seven(a, int32 b, c, d, e, f, Number g) Number;
            type Eight(a, int32 b, c, d, e, f, g, Number h) Number;
            var calls = 0;
            func seven(a,b,c,d,e,f,g) { calls++; return a * 100 + b * 10 + g; }
            func eight(a,b,c,d,e,f,g,h) { calls++; return a * 100 + b * 10 + h; }
            export func run(value) {
                var Seven s = seven;
                var Eight w = eight;
                var step = 0;
                var x = -1;
                var y = -1;
                try { x = s(++step,value,++step,++step,++step,++step,++step); } catch {}
                try { y = w(++step,value,++step,++step,++step,++step,++step,++step); } catch {}
                return [x, y, step, calls];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { -1, -1, 13, 0 }, TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromNumber(1.5)]));
        ScriptAssert.Equal(new object[] { 126, 733, 13, 2 }, TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromNumber(2)]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CallableCopiesKeepIdentityAndCheckEscapes(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type F(Number x) Number;
            type Other(String x) String;
            func expose(F f) F { var F copy = f; return copy; }
            func invoke(F f) Number { var F copy = f; return copy(4); }
            func wrong(x) { return 'oops'; }
            export func run(v) {
                var F first = v;
                var F second = first;
                var F third = null;
                third = second;
                var escaped = expose(third);
                var fails = 0;
                try { escaped('bad'); } catch { fails++; }
                try { invoke(wrong); } catch { fails++; }
                try { var Other mismatch = escaped; } catch { fails++; }
                return [first == escaped, invoke(first), second(2), third(3), fails];
            }
            export func make() { return n => n; }
            """, mode);
        using var scope = domain;
        var value = TestWorkspace.Execute(domain, "make");
        ScriptAssert.Equal(new object[] { true, 4, 2, 3, 3 }, TestWorkspace.Execute(domain, "run", arguments: [value]));
    }

    private sealed class EqualNode : ScriptObject
    {
        public override bool Equals(object? obj) => obj is EqualNode;
        public override int GetHashCode() => 1;
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RecursiveChecksUseObjectIdentityAndContractIdentity(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Node { Number n; Node next; }
            type A { Number n; B next; }
            type B { String n; A next; }
            export func run(value) {
                var fails = 0;
                try { var Node checked = value as Node; } catch { fails++; }
                var cycle = new Node {n:1,next:null};
                cycle.next = cycle;
                var Node ok = cycle;
                try { var A mismatch = cycle as A; } catch { fails++; }
                return [fails, ok.n];
            }
            """, mode);
        using var scope = domain;
        var first = new EqualNode();
        var second = new EqualNode();
        first.Define("n", ScriptDatum.FromNumber(1));
        second.Define("n", ScriptDatum.FromString("bad"));
        first.Define("next", ScriptDatum.FromObject(second));
        second.Define("next", ScriptDatum.FromObject(first));
        ScriptAssert.Equal(new object[] { 2, 1 }, TestWorkspace.Execute(domain, "run",
            arguments: [ScriptDatum.FromObject(first)]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DynamicSignaturesDistinguishTypesFromDifferentModules(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("models.as", """
            @module(MODELS);
            export type Point { Number x; }
            export func read(Point p) Number { return p.x; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import models from 'models';
            type Point { Number x; }
            type Local(Point p) Number;
            type Imported(models.Point p) Number;
            func pick(f) { return f; }
            export func run() {
                var raw = pick(models.read);
                var Imported accepted = raw;
                try { var Local bad = raw; } catch { return accepted(new models.Point { x: 3 }); }
                return 0;
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("func target(first, second, ...rest) { return first; }")]
    [InlineData("func target(String first, ...rest) { return 1; }")]
    [InlineData("func target(first, second = 2) { return first; }")]
    public async Task KnownAndDynamicTargetsFollowTheSameArityRules(string declaration)
    {
        using var workspace = new TestWorkspace();
        var prefix = "@module(TEST); type F(Number n) Number; " + declaration;
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            prefix + " export func run() { var F f = target; return f(1); }"));
        var (_, domain) = await workspace.CompileModuleAsync(prefix + """
            func hide(f) { return f; }
            export func run() {
                try { var F f = hide(target); } catch { return true; }
                return false;
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(true, TestWorkspace.Execute(domain, "run"));
    }
}
