using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ScriptTypeTests
{
    public static IEnumerable<object[]> Modes()
    {
        yield return [CompilationMode.Dynamic];
        yield return [CompilationMode.OnlyRun];
#if NET9_0_OR_GREATER
        yield return [CompilationMode.Persistence];
#endif
    }

    private const string Header = """
        @module(TEST);
        type Point { Number x; Number y; }
        type Wide { String tag; Number y; Number x; }
        type Wrong { int32 x; Number y; }
        func sum(Point p) Number { return p.x + p.y; }

        """;

    [Theory]
    [InlineData("var p = new Point { x: 2 };")]
    [InlineData("var p = new Point { x: 1, y: 2, x: 3 };")]
    [InlineData("var p = new Point { x: 1, y: 'text' };")]
    [InlineData("var p = new Point { ...raw };")]
    [InlineData("var p = new Missing { x: 1 };")]
    [InlineData("var p = new Point(1,2);")]
    [InlineData("var p = new Array { x: 1 };")]
    [InlineData("var Point p = { x: 1, y: 2 };")]
    [InlineData("var Point p = raw;")]
    [InlineData("var p = { x: 1, y: 2 } as Point;")]
    [InlineData("sum(raw);")]
    [InlineData("var p = new Point { x: 1, y: 2 }; delete p.x;")]
    [InlineData("var p = new Point { x: 1, y: 2 }; p = raw; sum(p);")]
    [InlineData("var p = new Point { x: 1, y: 2 }; var Point q = p; q = { x: 1, y: 2 };")]
    [InlineData("sum({x: 1, y: 2});")]
    [InlineData("var p = new Point { x: 1, y: 2 }; var alias = p; alias.x = 'bad';")]
    [InlineData("var p = new Point { x: 1, y: 2 }; delete p['y'];")]
    [InlineData("var p = new Point { x: 1, y: 2, tag: 'a' }; var Wide w = p;")]
    [InlineData("var Point p = new Wrong { x: 1, y: 2 };")]
    [InlineData("var Point p = new Point { x: 1, y: 2 }; p = raw;")]
    public async Task RejectsInvalidConstructorsAndUnprovenBoundaries(string body)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync(Header + "export func run(raw) { " + body + " }"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task WidthCompatibilityUsesDeclarationSlotsWithoutCopying(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Header + """
            type Reordered { Number y; Number x; }
            func update(Point p) { p.x += 2; p['y']++; }
            func read(Point p) { return sum(p); }
            func test(raw) { return raw as Point; }
            export func run() {
                var log = '';
                func effect(s, v) { log += s; return v; }
                var w = new Wide { meta: effect('m',1), x: effect('x',3), tag:'a', y: effect('y',4) };
                var Point p = w;
                var Reordered r = p;
                update(r);
                var alias = w;
                alias.color = 'red';
                delete alias.meta;
                delete alias.color;
                var actual = p as Wide;
                var checked = test(w);
                return [log, read(w), actual.tag, checked.x, w.y, w == p, w == checked];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { "mxy", 10, "a", 5, 5, true, true }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task DynamicExtensionsNeverGrantOrRemoveIdentity(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Header + """
            export func make() { return new Point {x:2,y:3}; }
            export func read(Point p) { return p.x; }
            export func widen(raw) { return raw as Wide; }
            export func modify(raw,key,v) { raw[key] = v; }
            export func remove(raw,key) { delete raw[key]; }
            export func rebind() {
                var p = new Point {x:1,y:2};
                var alias = p;
                alias = 'dynamic';
                return [alias,p.x];
            }
            """, mode);
        using var scope = domain;
        var value = TestWorkspace.Execute(domain, "make");
        var obj = value.Object;
        var initial = obj.hiddenClass;
        var plain = new ScriptObject();
        foreach (var target in new[] { obj, plain })
        {
            target.Define("x", ScriptDatum.FromNumber(2));
            target.Define("y", ScriptDatum.FromNumber(3));
            target.Define("tag", ScriptDatum.FromString("abc"));
            target.Define("extra", ScriptDatum.True);
            Assert.True(target.DeletePropertyValue("tag"));
            Assert.True(target.DeletePropertyValue("extra"));
            target.Define("tag", ScriptDatum.FromString("abc"));
        }
        Assert.NotNull(initial.DeclaredType);
        Assert.Same(initial.DeclaredType, obj.hiddenClass.DeclaredType);
        Assert.Null(plain.hiddenClass.DeclaredType);
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "read", arguments: [ScriptDatum.FromObject(plain)]));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "widen", arguments: [value]));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "modify", arguments: [value, "x", "invalid"]));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "remove", arguments: [value, "y"]));
        Assert.Throws<AuroraRuntimeException>(() => obj.Define("x", ScriptDatum.False));
        Assert.Throws<AuroraRuntimeException>(() => obj.Define("x", ScriptDatum.FromNumber(3), writeable: false));
        Assert.Throws<AuroraRuntimeException>(() => obj.DeletePropertyValue("x"));
        Assert.Throws<AuroraRuntimeException>(() => obj.ClearProperties());
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "read", arguments: [value]));
        obj.Frozen();
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "modify", arguments: [value, "x", 4]));
        ScriptAssert.Equal(new object[] { "dynamic", 1 }, TestWorkspace.Execute(domain, "rebind"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task DynamicEntryAndNestedFieldWritesAreCheckedBeforePublication(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Header + """
            type Box { Point p; }
            type CallbackBox { func transform(Number x) Number; }
            export func checkedReturn(v) Point { return v as Point; }
            export func make() { return new Box { p: new Wide {x:2,y:3,tag:'wide'} }; }
            export func assign(box,p) { box.p = p; }
            export func read(Box box) Number { return sum(box.p); }
            export func checkedCallback(raw) { var b = new CallbackBox {transform: raw}; return b.transform(2); }
            export func callback() { return x => 'bad'; }
            """, mode);
        using var scope = domain;
        var box = TestWorkspace.Execute(domain, "make");
        var plain = ScriptDatum.FromObject(new ScriptObject());
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "assign", arguments: [box,plain]));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "checkedReturn", arguments: [plain]));
        ScriptAssert.Equal(5, TestWorkspace.Execute(domain, "read", arguments: [box]));
        TestWorkspace.Execute(domain, "assign", arguments: [box, ScriptDatum.Null]);
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "read", arguments: [box]));
        var callback = TestWorkspace.Execute(domain, "callback");
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "checkedCallback", arguments: [callback]));
    }

    [Fact]
    public async Task RegisteredNativeTypesCannotUseScriptInitializers()
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() { return new Vec2 {x:1,y:2}; }
            """, nativeTypes: true));
        Assert.Contains("Only script object types support initializers", error.Message);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task WidthCompatibilityPreservesCallableAndNestedContracts(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Header + """
            type Action(Number arg) Number;
            type Base { func f(Number n) Number; Point p; }
            type Extended { Point p; Boolean extra; Action f; }
            export func run() {
                var source = new Extended {p:new Wide {y:2,x:1,tag:'m'}, extra:true, f:n => n+2};
                var Base target = source;
                target.p.x += target.f(4);
                target.f = n => n+3;
                return [source.f(2), source.p.x, source.extra];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 5,7,true }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("export func make() Point { return {x:1,y:2}; }")]
    [InlineData("export func make(raw) Point { return raw; }")]
    [InlineData("native func read(Point p) Number { return p.x; } export func run(raw) { return read(raw); }")]
    [InlineData("type Read(Point p) Number; export func run(Read f,raw) { return f(raw); }")]
    [InlineData("export var Point p = { x:1,y:2 };")]
    [InlineData("export func run(raw) { var Point p = null; func assign() { p = raw; } assign(); }")]
    [InlineData("type Box { Point p; } export func make(raw) { return new Box { p: raw }; }")]
    [InlineData("type Box { Point p; } export func set(Box b,raw) { b['p'] = raw; }")]
    [InlineData("type Box { Point p; } type Other { Wide p; } export func set(Other o) { var Box b = o; }")]
    [InlineData("type A { func f(String s) Number; } type B { func f(Number n) Number; } export func set(A a) { var B b = a; }")]
    [InlineData("export func run(raw) { var p = new Point { x:1,y:2 }; if (raw) p = raw; return sum(p); }")]
    public async Task RejectsInvalidReturnAndMutableFieldContracts(string source)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(Header + source));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ImportedContractsUseTheirDeclaringModule(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("lib.as", """
            @module(LIB);
            export type Point { Number y; Number x; }
            export func make() Point { return new Point {x:1,y:4}; }
            export func read(Point p) Number { return p.y; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync(Header.Replace("@module(TEST);", "@module(TEST); import lib from 'lib';") + """
            export func run() {
                var x = 2;
                var y = 3;
                var p = new lib.Point {x,y};
                var Point alias = p;
                alias.x = 6;
                alias['y'] = 8;
                return [sum(lib.make()),lib.read(alias),p.x,p.y];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 5,8,6,8 }, TestWorkspace.Execute(domain, "run"));
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync("""
            @module(TEST);
            import lib from 'lib';
            export func run(raw) { return lib.read(raw); }
            """, mode));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task CloningFreezingAndDomainsRespectIdentity(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync(Header + """
            export func make() { return new Wide {tag:'m',x:3,y:2}; }
            export native func read(Point p) Number { return p.x; }
            export func write(Point p,v) { p.x = v; }
            export func writeIndex(Point p,v) { p['x'] = v; }
            """, mode);
        using var scope = domain;
        using var other = engine.CreateDomain();
        var original = TestWorkspace.Execute(domain, "make");
        var clone = ScriptDatum.FromObject(original.Object.DeepClone());
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(other, "read", arguments: [original]));
        var source = new ScriptObject();
        source.Define("x", ScriptDatum.False);
        Assert.Throws<AuroraRuntimeException>(() => source.CopyProperties(original.Object, true));
        original.Object.Frozen();
        foreach (var write in new[] { "write", "writeIndex" })
        {
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, write, arguments: [original,5]));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, write, arguments: [clone,"invalid"]));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, write, arguments: [ScriptDatum.Null,5]));
            TestWorkspace.Execute(domain, write, arguments: [clone,5]);
        }
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "read", arguments: [original]));
        ScriptAssert.Equal(5, TestWorkspace.Execute(domain, "read", arguments: [clone]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task CallbacksAndHostAccessorsCannotBypassDeclaredData(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Header + """
            type Box { Object data; func f(Number n) Number; }
            export func make(raw) { return new Box {data:raw, f:n => n+1}; }
            export func assign(Box b, raw) { b.data = raw; }
            export func weakWrite(b,key,f) { b[key] = f; }
            export func getFn() { return n => 'bad'; }
            export func call(b) { var invoke = b.f; return invoke(1); }
            """, mode);
        using var scope = domain;
        var box = TestWorkspace.Execute(domain, "make", arguments: [ScriptDatum.Null]);
        var accessor = ScriptDatum.FromObject(new BondingAccessor(null, null));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "make", arguments: [accessor]));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "assign", arguments: [box,accessor]));
        Assert.Throws<AuroraRuntimeException>(() => box.Object.Define("data", accessor));
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "call", arguments: [box]));
        var callback = TestWorkspace.Execute(domain, "getFn");
        Assert.Throws<AuroraRuntimeException>(() => box.Object.Define("f", callback));
        TestWorkspace.Execute(domain, "weakWrite", arguments: [box,"f",callback]);
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "call", arguments: [box]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task DifferentLayoutsMatchDynamicArithmeticAndEvaluationOrder(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        const string body = """
            var trace = 0;
            func key() { trace++; return 'x'; }
            var before = p[key()]++;
            var after = ++p.y;
            p.x += p.y;
            p['y'] = p.x - p.y;
            return [before,after,p.x,p.y,trace];
            """;
        var (_, domain) = await workspace.CompileModuleAsync(Header +
            "func weak(p) {" + body + "} func typed(Point p) {" + body + "}" + """
            export func run(Number x, Number y) {
                var a = weak({x,y});
                var b = typed(new Wide {x,y,tag:'wide'});
                var c = typed(new Point {y,x});
                return [a,b,c];
            }
            """, mode);
        using var scope = domain;
        var random = new Random(12345);
        for (var i = 0; i < 128; i++)
        {
            var x = random.Next(-10000,10000) * 0.25;
            var y = random.Next(-10000,10000) * 0.5;
            var expected = new object[] { x,y+1,x+y+2,x+1,1 };
            ScriptAssert.Equal(new object[] { expected,expected,expected },
                TestWorkspace.Execute(domain, "run", arguments: [x,y]));
        }
    }

    [Fact]
    public async Task CachedMappingsAndCyclicLinksDoNotAllocatePerRead()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Header + """
            type Node { Node next; Point value; }
            export func make() {
                var n = new Node { next:null, value:new Wide {x:1,y:2,tag:'ok'} };
                n.next = n;
                return n.next.value;
            }
            export func point() { return new Point { x:0,y:0 }; }
            """);
        using var scope = domain;
        var instance = TestWorkspace.Execute(domain, "make");
        var expected = TestWorkspace.Execute(domain, "point").Object.hiddenClass.DeclaredType;
        double Read() => ScriptTypeDescriptor.Read(ScriptTypeDescriptor.Check(instance, expected), expected, 0).Number;
        Assert.Equal(1, Read());
        double sum = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) sum += Read();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(10000, sum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task HotReloadReusesLayoutsAndRejectsIncompatibleChanges()
    {
        using var workspace = new TestWorkspace();
        const string source = """
            @module(TEST);
            type Point { Number x; Number y; }
            export func make() { return new Point { x:2,y:3 }; }
            export func read(Point p) { return p.x; }
            """;
        var (_, domain) = await workspace.CompileModuleAsync(source, enableHotReload: true);
        using var scope = domain;
        var value = TestWorkspace.Execute(domain, "make");
        void Patch(string script) => domain.DynamicPatch(workspace.MemorySource("main.as", script), HotPatchType.Incremental);
        Patch(source.Replace("return p.x;", "return p.y;"));
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "read", arguments: [value]));
        Assert.Throws<AuroraRuntimeException>(() => Patch(source.Replace("Number x; Number y;", "Number y; Number x;")));
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "read", arguments: [value]));
    }

#if NET9_0_OR_GREATER
    [Fact]
    public async Task NativeBodyUsesSlotsAndChecksOnlyAtExternalEntry()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Header + """
            export native func length(Point p) Number { p.x = p.y; return p.x; }
            export func run() Number { return length(new Point {x:1,y:2}); }
            """, CompilationMode.Persistence);
        using var scope = domain;
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "run"));
        var assembly = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")));
        var methods = assembly.GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        List<MethodBase> Calls(string name) => StringOptimizationTests.GetCalls(methods.Single(m => m.Name == name));
        var body = Calls("length$native");
        Assert.Contains(body, m => m.DeclaringType == typeof(ScriptTypeDescriptor) && m.Name == "Read");
        Assert.Contains(body, m => m.DeclaringType == typeof(ScriptTypeDescriptor) && m.Name == "Write");
        Assert.DoesNotContain(body, m => m.Name.Contains("Property") || m.Name == "Check");
        Assert.Contains(Calls("length$typed"), m => m.DeclaringType == typeof(ScriptTypeDescriptor) && m.Name == "Check");
        Assert.Contains(Calls("run$typed"), m => m.Name == "length$native");
    }
#endif
}
