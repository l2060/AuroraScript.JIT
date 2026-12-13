using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class DeclarationBoundaryTests
{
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
        Assert.Contains("constructor(Number x, Number y);", source);
        Assert.Contains("var Number value;", source);
        Assert.Contains("func add(Vec2 other) Vec2;", source);
        Assert.Contains("static const Number DIMENSIONS;", source);
        Assert.Contains("static func hasEngine() Boolean;", source);
        Assert.Contains("static func sameThis(Object other) Boolean;", source);
        Assert.Contains("static func restCount(...values) Number;", source);
        Assert.Contains("static func int8Array(Int8Array value) Int8Array;", source);
        Assert.Contains("func clear() void;", source);
        Assert.Contains("func numbers(Number first, Number ...values) Number;", source);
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
                return [p.length(), Vec2.length(3, 4), Stats.mean(1, 3)];
            }
            """);
        var engine = new AuroraEngine(options);
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object[] { 5, 5, 2 }, TestWorkspace.Execute(domain, "run"));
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
                var raw = { x: 2147483647, extra: 2 };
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
                raw.x = bad;
                try { var a = p[next()]; } catch { failures++; }
                try { var b = p['x']; } catch { failures++; }
                return [failures, hits, before, old, current, p.extra];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 7, 7, int.MaxValue, 1, 3, 6 },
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
                var Box b = { item: { f: x => x } };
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
                var Task item = { name: 'demo', method: () => { hits++; return 123; }, scale: n => n * 2 };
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
    [InlineData("var C obj = { f: wrong };")]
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
    public async Task MemberReadsAndTypedCallbacksOnlyRunRequiredGetters(CompilationMode mode)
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
            export func run(obj) {
                item = obj;
                var sum = item.x + item['x'];
                var F f = target;
                sum += f(obj);
                f = target;
                sum += f(obj);
                var alias = f;
                sum += alias(obj);
                var Job job = { method: target };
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
        ScriptAssert.Equal(9, TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(obj)]));
        Assert.Equal(2 + 2 + 7 * 2, hits);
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
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import work from 'work';
            type Result { String n; }
            type Other { func method() String; }
            export func run() {
                var Other other = { method: () => 'ok' };
                var count = 0;
                for (var work.Task item in [{ method: () => ({ n: 2 }) }]) {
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
                try { var Job j = obj; } catch { failures++; }
                obj.method = x => x;
                var Job job = obj;
                try { job.method = bad; } catch { failures++; }
                var before = job.method(5);
                obj.method = bad;
                try { job.method(1); } catch { failures++; }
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

    public async Task DeepStructuresCheckTheLeafAndResumeEveryParent(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Node { Number n; Node next; }
            type Branch { Branch next; Number n; }
            export func run(value) {
                var count = 0;
                try { var Node head = value; count++; } catch {}
                try { var Branch tree = value; count++; } catch {}
                return count;
            }
            """, mode);
        using var scope = domain;
        var leaf = new ScriptObject();
        leaf.Define("n", ScriptDatum.FromNumber(1));
        var head = leaf;
        for (var i = 0; i < 20000; i++)
        {
            var parent = new ScriptObject();
            parent.Define("next", ScriptDatum.FromObject(head));
            parent.Define("n", ScriptDatum.FromNumber(i));
            head = parent;
        }
        ScriptDatum Run() => TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(head)]);
        ScriptAssert.Equal(2, Run());
        leaf.Define("n", ScriptDatum.FromString("bad leaf"));
        ScriptAssert.Equal(0, Run());
        leaf.Define("n", ScriptDatum.FromNumber(1));
        leaf.Define("next", ScriptDatum.FromObject(head));
        head.Define("n", ScriptDatum.FromString("bad root"));
        ScriptAssert.Equal(0, Run());
        head.Define("n", ScriptDatum.FromNumber(1));
        ScriptAssert.Equal(2, Run());
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task SharedStructureVisitsAreDepthFirstAndScopedToOneBoundary(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Leaf { Number x; }
            type Pair { Leaf a; Number sep; Leaf b; }
            export func run(value) {
                try { var Pair pair = value; return 1; } catch { return 0; }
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
        ScriptAssert.Equal(1, Run());
        Assert.Equal("axsepb", trace);
        x = ScriptDatum.FromString("changed");
        ScriptAssert.Equal(0, Run());
        Assert.Equal("axsepbax", trace);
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
                try { var Node head = value; return 1; } catch { return 0; }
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
            result = ++reads > TypeCheckOps.MaxDynamicStructureReads ? ScriptDatum.Null : Next());
        ScriptAssert.Equal(0, TestWorkspace.Execute(domain, "run", arguments: [Next()]));
        Assert.Equal(TypeCheckOps.MaxDynamicStructureReads, reads);
        ScriptAssert.Equal(1, TestWorkspace.Execute(domain, "run", arguments: [Next()]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task ImportedStructuresShareChecksAndResumeAtTheCorrectField(CompilationMode mode)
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
            export func run(value) {
                try {
                    var Box box = value;
                    return models.read(box.row);
                } catch { return 0; }
            }
            """, mode);
        using var scope = domain;
        var item = new ScriptObject();
        item.Define("id", ScriptDatum.FromNumber(7));
        var row = new ScriptObject();
        row.Define("a", ScriptDatum.FromObject(item));
        row.Define("b", ScriptDatum.FromObject(item));
        row.Define("title", ScriptDatum.FromString("title"));
        var box = new ScriptObject();
        box.Define("row", ScriptDatum.FromObject(row));
        box.Define("local", ScriptDatum.FromObject(item));
        box.Define("end", ScriptDatum.FromNumber(1));
        ScriptDatum Run() => TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(box)]);
        ScriptAssert.Equal(0, Run());
        box.Define("local", ScriptDatum.Null);
        ScriptAssert.Equal(7, Run());
        box.Define("end", ScriptDatum.FromString("bad"));
        ScriptAssert.Equal(0, Run());
        box.Define("end", ScriptDatum.FromNumber(1));
        row.Define("title", ScriptDatum.FromNumber(0));
        ScriptAssert.Equal(0, Run());
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif

    public async Task DeepAcyclicContractsCheckEveryDeclarationOnTheSameObject(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var source = new System.Text.StringBuilder("@module(TEST);");
        for (var i = 0; i < 512; i++)
            source.Append($"type T{i} {{ T{i + 1} next; }}");
        source.Append("""
            type T512 { Number id; }
            export func run(value) {
                try { var T0 root = value; return 1; } catch { return 0; }
            }
            """);
        var (_, domain) = await workspace.CompileModuleAsync(source.ToString(), mode);
        using var scope = domain;
        var node = new ScriptObject();
        node.Define("next", ScriptDatum.FromObject(node));
        ScriptDatum Run() => TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromObject(node)]);
        ScriptAssert.Equal(0, Run());
        node.Define("id", ScriptDatum.FromNumber(1));
        ScriptAssert.Equal(1, Run());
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

    public async Task UndeclaredGetterCanInvalidateAPreviouslyCheckedField(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Row { Number id; }
            export func run(value) {
                try {
                    var row = value as Row;
                    var sideEffect = row.extra;
                    return row.id;
                } catch { return 'rejected'; }
            }
            """, mode);
        using var scope = domain;
        var row = new ScriptObject();
        row.Define("id", ScriptDatum.FromNumber(7));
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
                try { var Node checked = value; } catch { fails++; }
                var cycle = { n: 1 };
                cycle.next = cycle;
                var Node ok = cycle;
                try { var A mismatch = cycle; } catch { fails++; }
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
                try { var Local bad = raw; } catch { return accepted({ x: 3 }); }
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
