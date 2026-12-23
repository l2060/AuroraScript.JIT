using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Host;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class NativeCompositionTests
{
    private static async Task<AuroraEngine> Build(TestWorkspace workspace, CompilationMode mode, string code, params Type[] types)
    {
        workspace.WriteSource("main.as", "@module(TEST);\n" + code);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = mode;
            c.SourceResolver = ScriptSources.FileSystem(workspace.Root);
            c.WithNativeTypes(types);
        }).WithOutput(o => o.AssemblyFile = Path.Combine(workspace.Root, "plain.dll")));
        await engine.BuildAsync("main.as");
        return engine;
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PlainTypedDocumentsRoundTripAndRespectMemberRules(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            const pair = tdoc PlainVec2 [3, 4];
            export func literal(n) {
                var x = tdoc PlainRecord { n n, readonly label "keep", PlainVec2 point [3, 4], PlainCode tag 27 };
                x.extra = pair.sum;
                return x;
            }
            export func read(PlainRecord x) {
                return [x.score(), x.label, x.point.sum, x.tag.code, x.extra];
            }
            export func update(x) { x.extra += 1; return x.extra; }
            export func write(PlainRecord x) { x.label = "changed"; }
            export func remove(x) { delete x.label; }
            export func again(x) { return TDoc.parse(TDoc.stringify(x)); }
            export func cycle(x) { x.back = x; return TDoc.stringify(x); }
            export func same(x) { return tdoc PlainRecord(x); }
            export func convert(x) { return tdoc PlainRecord({n: x, a: 7}); }
            export func pairSum(x) { return (tdoc PlainVec2(x)).sum; }
            export func code(n) { var c = tdoc PlainCode(n); return c.code; }
            export native func direct() Number {
                var p = tdoc PlainVec2 [2, 3];
                var v = tdoc PlainCode 11;
                return p.x + p.y + v.code;
            }
            """, typeof(PlainRecord), typeof(PlainVec2), typeof(PlainCode));
        using var domain = engine.CreateDomain();
        var value = domain.Execute("TEST", "literal", ScriptDatum.FromNumber(42));
        Assert.Equal(ValueKind.NativeObject, value.Kind);
        Assert.True(value.TryGetNative<PlainRecord>(out var record));
        Assert.Null(value.Object);
        Assert.True(domain.Execute("TEST", "same", value).TryGetNative<PlainRecord>(out var same));
        Assert.Same(record, same);
        var text = TypedDocumentSerializer.Serialize(engine, value, new() { Indented = false });
        Assert.Contains("readonly label", text);
        Assert.Contains("PlainVec2 point", text);
        Assert.Contains("PlainCode tag", text);
        var restored = TypedDocumentSerializer.Deserialize(engine, text);
        foreach (var item in new[] { restored, domain.Execute("TEST", "again", value), value })
        {
            ScriptAssert.Equal(new object[] { 42, "keep", 7, 27, 7 }, domain.Execute("TEST", "read", item));
            ScriptAssert.Equal(8, domain.Execute("TEST", "update", item));
            Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "write", item));
            Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "remove", item));
        }
        Assert.DoesNotContain("back", domain.Execute("TEST", "cycle", value).ToString());
        var mapped = domain.Execute("TEST", "convert", ScriptDatum.FromNumber(9));
        Assert.Contains("a 7", TypedDocumentSerializer.Serialize(engine, mapped));
        ScriptAssert.Equal(16, domain.Execute("TEST", "direct"));
        ScriptAssert.Equal(13, domain.Execute("TEST", "code", ScriptDatum.FromNumber(13)));
        ScriptAssert.Equal(9, domain.Execute("TEST", "pairSum", TypedDocumentSerializer.Deserialize(engine, "[4, 5]")));
        engine.ClearDynamicMembers(record);
        Assert.DoesNotContain("label", TypedDocumentSerializer.Serialize(engine, value));
    }

    [Fact]
    public async Task DocumentAssignmentsKeepRegisteredNativeReferencesWithoutAReader()
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, CompilationMode.Dynamic, """
            export func run(Boss b) {
                var doc = tdoc Object { Actor owner b, target b.self() };
                return [doc.owner == b, doc.target == b, doc.owner.hit(10), TDoc.stringify(doc)];
            }
            """, typeof(Actor), typeof(Boss));
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object[] { true, true, 95, "{}" },
            domain.Execute("TEST", "run", engine.ToNativeDatum(new Boss())));
    }

    [Fact]
    public void TDocUsesTheCurrentNativeCatalogAndReportsInvalidDataPaths()
    {
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
            c.AddNativeType<PlainVec2>().AddNativeType<PlainRecord>().AddNativeType<PlainCode>()));
        var plain = TypedDocumentSerializer.Deserialize(engine, "PlainVec2 [2, 7]");
        Assert.True(plain.TryGetNative<PlainVec2>(out var pair));
        Assert.Equal(9, pair.Sum());
        var other = new AuroraEngine(EngineOptions.Default);
        Assert.Equal("null", TypedDocumentSerializer.Serialize(other, plain));
        Assert.Throws<TypedDocumentException>(() => TypedDocumentSerializer.Deserialize(other, "PlainVec2 [1,2]"));
        Assert.Equal("$.score", Assert.Throws<TypedDocumentException>(() =>
            TypedDocumentSerializer.Deserialize(engine, "PlainRecord {score 1}")).DataPath);
        Assert.Equal("$.point[1]", Assert.Throws<TypedDocumentException>(() =>
            TypedDocumentSerializer.Deserialize(engine, "PlainRecord {PlainVec2 point [1,true]}")).DataPath);
        Assert.Equal("$.x", Assert.Throws<TypedDocumentException>(() =>
            TypedDocumentSerializer.Deserialize(engine, "PlainRecord {readonly x 1,x 2}")).DataPath);
        const string many = "PlainRecord { a 1, b 2, c 3, d 4, e 5, f 6, A 7";
        var wide = TypedDocumentSerializer.Deserialize(engine, many + " }");
        Assert.Contains("A 7", TypedDocumentSerializer.Serialize(engine, wide));
        foreach (var duplicate in new[] { "a", "d", "e", "f" })
        {
            var error = Assert.Throws<TypedDocumentException>(() =>
                TypedDocumentSerializer.Deserialize(engine, many + ", " + duplicate + " 1 }"));
            Assert.Equal("$." + duplicate, error.DataPath);
            Assert.Contains("Duplicate property", error.Message);
        }
        Assert.Equal("PlainCode 17", TypedDocumentSerializer.Serialize(engine,
            TypedDocumentSerializer.Deserialize(engine, "PlainCode 17")));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PlainStateIsSharedByTypedAndUntypedContexts(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            context actor as Actor;
            context bag;
            export native func current() Actor { return actor; }
            export native func hit(int32 amount) int32 { return actor.hit(amount); }
            export func run(damage) {
                bag.combo = 1;
                actor.combo += 1;
                var before = bag.hp;
                var after = hit(damage);
                var fromClosure = () => [actor.hp, bag.combo];
                return [before, after, fromClosure(), current() == bag];
            }
            export func match(obj) {
                if (obj is not Actor actor || actor.hp <= 0) return null;
                return [actor.hp, actor is Boss, actor is Actor, actor is Object];
            }
            export func pass() { return bag; }
            export func echo(x) { return x; }
            """, typeof(Boss), typeof(Actor));
        var boss = new Boss();
        using var domain = engine.CreateDomain(userState: boss);
        Assert.Same(boss, domain.UserState);
        ScriptAssert.Equal(new object[] { 100, true, true, true },
            domain.Execute("TEST", "match", domain.Execute("TEST", "pass")));
        ScriptAssert.Equal(null, domain.Execute("TEST", "match", ScriptDatum.FromNumber(3)));
        ScriptAssert.Equal(new object[] { 100, 94, new object[] { 94, 2 }, true },
            domain.Execute("TEST", "run", ScriptDatum.FromNumber(12)));
        var state = new Elite();
        ScriptAssert.Equal(96, domain.Execute("TEST", "hit", state, ScriptDatum.FromNumber(12)));
        Assert.True(domain.Execute("TEST", "current", userState: state).TryGetNative<Actor>(out var result));
        Assert.Same(state, result);
        Assert.True(domain.Execute("TEST", "pass").TryGetNative<Boss>(out var original));
        Assert.Same(boss, original);
        var closure = domain.GetMethod("TEST", "current");
        Assert.True(closure.InvokeClrDetached(state).TryGetNative<Actor>(out var detached));
        Assert.Same(state, detached);
        Assert.True(closure.InvokeClrDetached().TryGetNative<Boss>(out var byDefault));
        Assert.Same(boss, byDefault);
        using var empty = engine.CreateEmptyDomain(null, state);
        var ctx = new ScriptContext(empty);
        Assert.Same(state, ctx.UserState);
        Assert.Throws<AuroraRuntimeException>(() => ctx.UserState = new object());
        Assert.Same(state, ctx.UserState);
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "pass", userState: new object()));
        var other = new AuroraEngine(EngineOptions.Default.WithCompiler(c => c.AddNativeType<Actor>()));
        Assert.Throws<AuroraRuntimeException>(() => other.CreateEmptyDomain(null, boss));
        Assert.Throws<AuroraRuntimeException>(() => new ScriptContext(domain, new MarkerOnly()));
        ScriptAssert.Equal(8, domain.Execute("TEST", "echo", 8));
        ScriptAssert.Equal("x", domain.Execute("TEST", "echo", "x"));
        ScriptAssert.Equal(4, domain.GetMethod("TEST", "echo").InvokeClrDetached(4));
        ScriptAssert.Equal(99, domain.Execute("TEST", "echo", state, 99));
        ScriptAssert.Equal(13, domain.Execute("TEST", "echo", state, new NumberValue(13)));
        using var noState = engine.CreateDomain();
        Assert.Equal(ValueKind.Null, noState.Execute("TEST", "pass").Kind);
    }

    [Fact]
    public void RegistrationAndValueIdentity()
    {
        var options = EngineOptions.Default.WithCompiler(c =>
            c.AddNativeType<Boss>().AddNativeType<Actor>().AddNativeType<Boss>().AddNativeType<Vec2>());
        Assert.Equal([typeof(Boss), typeof(Actor), typeof(Vec2)], options.Compiler.NativeTypes);
        Assert.Throws<ArgumentException>(() => EngineOptions.Default.WithCompiler(c => c.AddNativeType<Boss>()));
        Assert.Throws<ArgumentException>(() => EngineOptions.Default.WithCompiler(c => c.AddNativeType<Elite>()));
        Assert.Throws<ArgumentException>(() => EngineOptions.Default.WithCompiler(c => c.AddNativeType<Entity>()));
        Assert.Throws<ArgumentException>(() => EngineOptions.Default.WithCompiler(c => c.AddNativeType<object>()));
        Assert.Throws<ArgumentException>(() => EngineOptions.Default.WithCompiler(c => c.AddNativeType<MarkerOnly>()));
        var engine = new AuroraEngine(options);
        var boss = new Boss();
        var value = engine.ToNativeDatum(boss);
        Assert.Equal(16, Unsafe.SizeOf<ScriptDatum>());
        Assert.Equal(ValueKind.NativeObject, value.Kind);
        Assert.True(value.Kind.Include(ValueKind.Object));
        value.Kind = ValueKind.NativeObject;
        Assert.Throws<InvalidOperationException>(() => new ScriptDatum { Kind = ValueKind.NativeObject });
        var tagBits = (long)ValueKind.NativeObject;
        Assert.False(ScriptDatum.FromInt64(tagBits).TryGetNative<object>(out _));
        Assert.False(ScriptDatum.FromNumber(BitConverter.Int64BitsToDouble(tagBits)).TryGetNative<object>(out _));
        Assert.True(ScriptDatum.IsTrue(value));
        Assert.Null(value.Object);
        Assert.False(ScriptDatum.TryGetScriptObject(value, out _));
        Assert.Throws<AuroraRuntimeException>(() => ScriptDatum.ToObject(value));
        Assert.True(value.TryGetNative<Actor>(out var actor));
        Assert.Same(boss, actor);
        Assert.False(value.TryGetNative<PlainVec2>(out _));
        Assert.False(ScriptDatum.Null.TryGetNative<Actor>(out _));
        Assert.Equal("Boss", ScriptDatum.GetTypeName(value));
        Assert.Equal("Actor", ScriptDatum.GetTypeName(engine.ToNativeDatum(new Elite())));
        Assert.Equal(ScriptDatum.Null, engine.ToNativeDatum(null));
        Assert.Equal(ValueKind.Object, engine.ToNativeDatum(new Vec2(3, 4)).Kind);
        Assert.Throws<AuroraRuntimeException>(() => engine.ToNativeDatum(new PlainVec2(1, 1)));
        Assert.Throws<AuroraRuntimeException>(() => engine.ToNativeDatum(new MarkerOnly()));
        Assert.Throws<AuroraRuntimeException>(() => engine.ClearDynamicMembers(new MarkerOnly()));
        Assert.Throws<AuroraRuntimeException>(() => new AuroraEngine(EngineOptions.Default).ToNativeDatum(boss));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PlainReferencesSurviveDirectAndDatumBoundaries(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            export native func direct(PlainVec2 v) PlainVec2 { return v.scale(2); }
            export func roundTrip(PlainVec2 v) {
                var arr = [direct(v)];
                var read = () => arr[0];
                return read();
            }
            export func make() { return new PlainVec2(1, 2).add(new PlainVec2(2, 2)); }
            export func fields(PlainVec2 v) {
                v.x++; v.x += 2; v.y = 11;
                return [v.x, v.y, v.sum, typeof v, v != null, !!v];
            }
            export native func echo(Object v) Object { return v; }
            export func weak(v) { return [v.x, v["y"], v.sum, v.Id, "" + v]; }
            export func reject(v) { v.unknown = 1; }
            export func readNull(PlainVec2 v) { return v.x; }
            export func identity(a,b) {
                var map = new HashMap();
                map.set(a,1); map.set(b,2);
                a.x = 99;
                return [map.get(a), map.get(b), a == b, Object.equal(a,b), Object.deepEqual(a,b), a == a];
            }
            """, typeof(PlainVec2));
        using var domain = engine.CreateDomain();
        var point = new PlainVec2(3, 4);
        var input = engine.ToNativeDatum(point);
        Assert.True(domain.Execute("TEST", "roundTrip", input).TryGetNative<PlainVec2>(out var result));
        Assert.Same(point, result);
        Assert.Equal(6, point.X);
        Assert.Equal(4, point.Y);
        Assert.Equal(input, domain.Execute("TEST", "echo", input));
        ScriptAssert.Equal(new object?[] { 6, 4, 10, null, "PlainVec2" }, domain.Execute("TEST", "weak", input));
        ScriptAssert.Equal(new object[] { 9, 11, 20, "PlainVec2", true, true }, domain.Execute("TEST", "fields", input));
        Assert.True(domain.Execute("TEST", "make").TryGetNative<PlainVec2>(out var made));
        Assert.Equal(3, made.X);
        Assert.Equal(4, made.Y);
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "reject", input));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "readNull", ScriptDatum.Null));
        var other = engine.ToNativeDatum(new PlainVec2(point.X, point.Y));
        Assert.NotEqual(input, other);
        Assert.False(object.Equals(input, other));
        var hash = input.GetHashCode();
        ScriptAssert.Equal(new object[] { 1, 2, false, false, false, true }, domain.Execute("TEST", "identity", input, other));
        Assert.Equal(hash, input.GetHashCode());
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BusinessInheritanceAndDynamicMembers(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            export native func strike(Actor target) int32 {
                if (target.combo == null) target.combo = 0;
                target.combo += 1;
                return target.hit(24);
            }
            export func combo(a) { return a["combo"]; }
            export func update(Actor a) { a["phase"] = 2; a.phase++; return a["phase"]; }
            export func bound(Actor a) { var f = a.hit; return f(24); }
            export func weak(a) { return a.hit(24); }
            export func inspect(a) { return [typeof a, a["Id"], a.Extra]; }
            export func bossOnly(Boss b) { return b.phase; }
            export func makeActor() { return new Actor(); }
            export func relay(Boss b) { return Roster.echo(b).self(); }
            export func shared() { Roster.player.combo = 3; return Roster.player.combo; }
            export func notStatic() { Roster.combo = 1; }
            """, typeof(Boss), typeof(Actor), typeof(Roster));
        using var domain = engine.CreateDomain();
        var boss = new Boss();
        var value = engine.ToNativeDatum(boss);
        ScriptAssert.Equal(88, domain.Execute("TEST", "strike", value));
        ScriptAssert.Equal(76, domain.Execute("TEST", "strike", value));
        Assert.Equal(76, boss.Hp);
        ScriptAssert.Equal(2, domain.Execute("TEST", "combo", value));
        using (var other = engine.CreateDomain())
            ScriptAssert.Equal(2, other.Execute("TEST", "combo", value));
        ScriptAssert.Equal(2, domain.Execute("TEST", "combo", value));
        engine.ClearDynamicMembers(boss);
        engine.ClearDynamicMembers(boss);
        Assert.Equal(ScriptDatum.Null, domain.Execute("TEST", "combo", value));
        Assert.Equal(76, boss.Hp);
        ScriptAssert.Equal(3, domain.Execute("TEST", "update", value));
        Assert.Equal(3, boss.Phase);
        ScriptAssert.Equal(64, domain.Execute("TEST", "bound", value));
        ScriptAssert.Equal(52, domain.Execute("TEST", "weak", value));
        var elite = engine.ToNativeDatum(new Elite());
        ScriptAssert.Equal(92, domain.Execute("TEST", "bound", elite));
        ScriptAssert.Equal(new object?[] { "Actor", null, null }, domain.Execute("TEST", "inspect", elite));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "bossOnly", elite));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "makeActor"));
        Assert.Equal(value, domain.Execute("TEST", "relay", value));
        ScriptAssert.Equal(3, domain.Execute("TEST", "shared"));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "notStatic"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task OneMemberViewForEnumerationCopyAndJson(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            export func view(Actor a) {
                a.first = null;
                a.b = 2;
                a.c = 3;
                a.d = 4;
                delete a.b;
                a.b = 5;
                a.B = 6;
                var keys = [];
                for (var key in a) keys.push(key);
                var copy = Object.assign({}, a);
                var spread = { ...a };
                return [Object.keys(a), keys, Object.keys(copy), Object.keys(spread),
                    copy.hp, spread.phase, copy.b, spread.first, "B" in a, "Id" in a, JSON.stringify(a)];
            }
            export func assign(a) {
                var failures = 0;
                Object.assign(a, ["hp"]);
                var same = Object.assign(a, {life:77, phase:4, tmp:1}) == a;
                try { Object.assign(a, {hp:21, limit:40, later:99}); } catch { failures++; }
                try { a["nullable"] = 3; } catch { failures++; }
                try { a.limit = 0; } catch { failures++; }
                try { a.hit = () => 22; } catch { failures++; }
                try { a["phase"] = 1.5; } catch { failures++; }
                try { a.life = "bad"; } catch { failures++; }
                try { delete a.hp; } catch { failures++; }
                return [same, failures, a.hp, a.phase, a.tmp, a.later, a.nullable, a.limit, Object.keys(a)];
            }
            export func stringify(a) { return JSON.stringify(a); }
            export func cycle(a) { a.next = a; return JSON.stringify(a); }
            export func reject(a) {
                var failures = 0;
                try { Object.freeze(a); } catch { failures++; }
                try { Object.clone(a); } catch { failures++; }
                try { Object.deepClone(a); } catch { failures++; }
                try { Object.deepClone({v:a}); } catch { failures++; }
                try { var x = new Object(a); } catch { failures++; }
                return failures;
            }
            """, typeof(Actor), typeof(Boss), typeof(Roster));
        using var domain = engine.CreateDomain();
        var boss = new Boss();
        var value = engine.ToNativeDatum(boss);
        string[] keys = ["hp", "limit", "phase", "first", "c", "d", "b", "B"];
        ScriptAssert.Equal(new object?[] { keys, keys, keys, keys, 100, 1, 5, null, true, false,
            """{"hp":100,"limit":10,"phase":1,"first":null,"c":3,"d":4,"b":5,"B":6}""" }, domain.Execute("TEST", "view", value));
        engine.ClearDynamicMembers(boss);
        ScriptAssert.Equal(new object?[] { true, 7, 21, 4, 1, null, null, 10, new[] { "hp", "limit", "phase", "tmp" } },
            domain.Execute("TEST", "assign", value));
        ScriptAssert.Equal(5, domain.Execute("TEST", "reject", value));
        ScriptAssert.Equal("""{"current":{"hp":100,"limit":10,"phase":1}}""", domain.Execute("TEST", "stringify", engine.ToNativeDatum(new Roster())));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "cycle", value));
        engine.ClearDynamicMembers(boss);
        ScriptAssert.Equal("""{"hp":21,"limit":10,"phase":4}""", domain.Execute("TEST", "stringify", value));
        Assert.Equal("null", TypedDocumentSerializer.Serialize(engine, value));
        var container = new ScriptObject();
        container.Define("entity", value);
        Assert.DoesNotContain("entity", TypedDocumentSerializer.Serialize(engine, ScriptDatum.FromObject(container)));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task LazyExtensionsAndReentrantWrites(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            export func absent(v) {
                var failures = 0;
                try { v["limit"] = 0; } catch { failures++; }
                try { v.phase = "bad"; } catch { failures++; }
                delete v.missing;
                return [failures, v.missing, v.phase, v.limit, v.nullable];
            }
            export func add(v) { v.one = null; return Object.keys(v); }
            export func drop(v) { delete v.one; return Object.keys(v); }
            export func compound(v) {
                var r = 0;
                var k = 0;
                var receiver = () => { r++; return v; };
                var key = () => { k++; return "count"; };
                var change = () => { delete v.count; v.extra = 41; return 3; };
                v.count = 10;
                receiver()[key()] += change();
                return [r, k, v.count, v.extra];
            }
            """, typeof(Actor), typeof(Boss));
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        Assert.Empty(typeof(PlainVec2).GetFields(fields));
        Assert.Empty(typeof(Boss).GetFields(fields));
        var slot = Assert.Single(typeof(Actor).GetFields(fields));
        Assert.True(slot.IsDefined(typeof(NonSerializedAttribute)));
        var boss = new Boss();
        var value = engine.ToNativeDatum(boss);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object?[] { 2, null, 1, 10, null }, domain.Execute("TEST", "absent", value));
        Assert.Null(slot.GetValue(boss));
        ScriptAssert.Equal(new[] { "hp", "limit", "phase", "one" }, domain.Execute("TEST", "add", value));
        Assert.NotNull(slot.GetValue(boss));
        ScriptAssert.Equal(new[] { "hp", "limit", "phase" }, domain.Execute("TEST", "drop", value));
        Assert.Null(slot.GetValue(boss));
        ScriptAssert.Equal(new object[] { 1, 1, 13, 41 }, domain.Execute("TEST", "compound", value));
        engine.ClearDynamicMembers(boss);
        Assert.Null(slot.GetValue(boss));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task AbstractContractSupportsAnExtensibleBranchAndAnIndexer(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            export native func total(Unit u) int32 { return u.score(); }
            export func dynamicKey(Unit u) { u.note = u.score(); return u.note; }
            export func index(Mage m) {
                m[0] = 2;
                m[0] += 3;
                m["label"] = 9;
                return [m[0], m["0"], m.label, m.note, Object.keys(m)];
            }
            export func weak(m) { m[0]++; return [m[0], m["0"], m.score()]; }
            export func make() { return new Unit(); }
            """, typeof(Knight), typeof(Mage), typeof(Unit));
        using var domain = engine.CreateDomain();
        var mage = engine.ToNativeDatum(new Mage());
        var knight = engine.ToNativeDatum(new Knight());
        ScriptAssert.Equal(12, domain.Execute("TEST", "total", mage));
        ScriptAssert.Equal(19, domain.Execute("TEST", "total", knight));
        ScriptAssert.Equal(12, domain.Execute("TEST", "dynamicKey", mage));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "dynamicKey", knight));
        ScriptAssert.Equal(new object[] { 5, 5, 9, 12, new[] { "note", "label" } }, domain.Execute("TEST", "index", mage));
        ScriptAssert.Equal(new object[] { 6, 6, 12 }, domain.Execute("TEST", "weak", mage));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "make"));
    }

    [Theory]
    [InlineData("export func bad(PlainVec2 p) { return p.typo; }", "typo")]
    [InlineData("export func bad(PlainVec2 p) { p.typo = 1; }", "typo")]
    [InlineData("export func bad(PlainVec2 p) { return p.typo(); }", "typo")]
    public async Task InvalidStaticUsesAreDiagnosed(string code, string member)
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            Build(workspace, CompilationMode.Dynamic, code, typeof(PlainVec2)));
        Assert.Contains(member, error.Message);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task TheReceivingEngineControlsForeignReferences(CompilationMode mode)
    {
        using var first = new TestWorkspace();
        var origin = await Build(first, mode, """
            export func bind(v) { return v.hit; }
            export func set(v, child) { v.child = child; }
            """, typeof(Actor), typeof(Boss));
        using var originDomain = origin.CreateDomain();
        var foreign = origin.ToNativeDatum(new Boss());
        var actor = new Actor();
        var shared = origin.ToNativeDatum(actor);
        originDomain.Execute("TEST", "set", shared, foreign);
        var bound = originDomain.Execute("TEST", "bind", foreign);
        using var second = new TestWorkspace();
        var receiver = await Build(second, mode, """
            export func echo(x) { return x; }
            export func run(f) { return f(2); }
            export func typed(Actor a) { return a.hp; }
            export func read(a) { return typeof a[0]; }
            export func iterate(a) { for (var item in a) return typeof item; }
            export native func legacy(Vec2 v) String { return typeof v.child; }
            export func field(a) { return typeof a.child; }
            export func nested(Actor a) { return a.ally.hp; }
            export func call() { return Roster.getBoss().hit(4); }
            export func raw() { return typeof Roster.datum(); }
            export func weakRaw() { var fn = Roster.datum; return typeof fn(); }
            export func get(Roster r) { return r.current.hp; }
            export func asScript(v) { return Roster.scriptOnly(v); }
            export func computed(PlainVec2 v) { return v["typo"]; }
            """, typeof(Actor), typeof(Roster), typeof(PlainVec2), typeof(Vec2));
        using var domain = receiver.CreateDomain();
        Assert.Throws<AuroraRuntimeException>(() => receiver.ToNativeDatum(new Boss()));
        Assert.Throws<InvalidOperationException>(() => ClrMarshaller.ToDatum(actor));
        Assert.False(ClrMarshaller.TryConvertArgument(shared, typeof(ScriptObject), out _));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "asScript", shared));
        Assert.Equal(shared, domain.Execute("TEST", "echo", shared));
        Assert.Equal(ScriptDatum.Null, domain.Execute("TEST", "computed", receiver.ToNativeDatum(new PlainVec2(1, 2))));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "echo", foreign));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "typed", foreign));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "run", bound));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "field", shared));
        actor.Ally = new Boss();
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "nested", shared));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "call"));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "get", receiver.ToNativeDatum(new Roster())));
        var container = new ScriptArray();
        container.Push(foreign);
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "read", ScriptDatum.FromArray(container)));
        var legacy = new Vec2(1, 2);
        legacy.Define("child", foreign);
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "legacy", receiver.ToNativeDatum(legacy)));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "iterate", ScriptDatum.FromArray(container)));
        Roster.Foreign = foreign;
        try
        {
            Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "raw"));
            Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "weakRaw"));
        }
        finally { Roster.Foreign = default; }
        using var block = receiver.CompileBlock("return input;", new CompileBlockOptions { Domain = domain, Parameters = ["input"] });
        Assert.Throws<AuroraRuntimeException>(() => block.Invoke(foreign));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DeclarationsTypedFieldsAndImportedCallsKeepOriginalInstances(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var types = new Type[] { typeof(Boss), typeof(Actor), typeof(Roster) };
        var options = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(types));
        var declarations = options.Compiler.GenerateNativeDeclarations();
        var start = declarations.IndexOf("declare type Boss {", StringComparison.Ordinal);
        Assert.True(start >= 0, declarations);
        var bossType = declarations[start..declarations.IndexOf('}', start)];
        foreach (var member in new[] { " hp;", " hit(", " phase;" })
            Assert.Single(bossType.Split('\n').Where(line => line.Contains(member, StringComparison.Ordinal)));
        Assert.DoesNotContain("constructor(", bossType);
        Assert.DoesNotContain("Id", bossType);
        Assert.DoesNotContain("combo", declarations);
        Assert.DoesNotContain("__", declarations);
        workspace.WriteSource("native.global.as", declarations);
        workspace.WriteSource("party.as", """
            @module(PARTY);
            export native func pass(Actor a) Actor { return a; }
            export native func strike(Actor a) int32 { return a.hit(12); }
            """);
        var engine = await Build(workspace, mode, """
            import party from './party';
            type Team { Actor lead; Object other; }
            export native func pass(Actor a) Actor { return party.pass(a); }
            export func hold(Boss b) {
                var Actor stored = pass(b);
                var Team team = new Team { lead: stored, other: b };
                var read = () => team.lead;
                var hp = party.strike(read());
                return [team.other == b, hp, team.lead == b, typeof team.lead];
            }
            export func nil(Actor a) { return [pass(a) == null, !a, typeof a]; }
            export func failureOrder(Actor a) {
                var count = 0;
                try { a.hit(count++); } catch {}
                try { a.hp = count++; } catch {}
                return count;
            }
            """, types);
        using var domain = engine.CreateDomain();
        var boss = new Boss();
        var value = engine.ToNativeDatum(boss);
        ScriptAssert.Equal(new object[] { true, 94, true, "Boss" }, domain.Execute("TEST", "hold", value));
        ScriptAssert.Equal(new object[] { true, true, "null" }, domain.Execute("TEST", "nil", ScriptDatum.Null));
        ScriptAssert.Equal(2, domain.Execute("TEST", "failureOrder", ScriptDatum.Null));
        Assert.Equal(typeof(Actor), domain.GetMethod("TEST", "pass").NativeEntry.ReturnType);
        using var block = engine.CompileBlock("""
            import m from './main';
            var Actor a = m.pass(input);
            a.combo = 7;
            a.hit(8);
            return a;
            """, new CompileBlockOptions { Domain = domain, Parameters = ["input"] });
        Assert.Equal(value, block.Invoke(value));
        Assert.Equal(90, boss.Hp);
    }

    [Fact]
    public async Task StableNativeOperationsDoNotAllocatePerIteration()
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, CompilationMode.OnlyRun, """
            export native func step(Actor a) Actor {
                a.combo += 1;
                a.hit(0);
                if (a.missing != null) throw "unexpected property";
                return a;
            }
            export func weak(a) {
                var count = 0;
                for (var k in a) count++;
                return a.hit(0) + count;
            }
            export func init(a) { a.combo = 0; }
            """, typeof(Actor), typeof(Boss));
        using var domain = engine.CreateDomain();
        var boss = new Boss();
        domain.Execute("TEST", "init", engine.ToNativeDatum(boss));
        var empty = new Actor();
        bool Run()
        {
            var value = engine.ToNativeDatum(boss);
            var returned = domain.Execute("TEST", "step", value);
            engine.ClearDynamicMembers(empty);
            return returned.TryGetNative<Actor>(out var result) && ReferenceEquals(boss, result) &&
                domain.Execute("TEST", "weak", value).Number == 104;
        }

        for (var i = 0; i < 512; i++) Assert.True(Run());
        var ok = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 4096; i++) ok &= Run();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(ok);
        Assert.Equal(0, allocated);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CheckedCallbacksKeepTheNativeArgumentAndValidateTheResult(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            type Transform(Actor a) Actor;
            native func pass(Actor a) Actor { return a; }
            func apply(Transform f, Actor a) Actor { return f(a); }
            export func run(Actor a) {
                var captured = a;
                var b = apply(pass, a);
                var c = apply(x => captured, b);
                return [b == a, c == a, typeof c, c.hit(8)];
            }
            export func invalid(Actor a) { return apply(x => ({}), a); }
            """, typeof(Actor), typeof(Boss));
        using var domain = engine.CreateDomain();
        var boss = new Boss();
        var value = engine.ToNativeDatum(boss);
        ScriptAssert.Equal(new object[] { true, true, "Boss", 96 }, domain.Execute("TEST", "run", value));
        Assert.Equal(96, boss.Hp);
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "invalid", value));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DirectAndDynamicStoresCheckBeforeWriting(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var engine = await Build(workspace, mode, """
            export func numbers(Actor a, Number fraction) {
                var rejected = 0;
                a.hp = 2147483647;
                try { a.hp++; } catch { rejected++; }
                try { a.hp += 2; } catch { rejected++; }
                try { a.hp = fraction; } catch { rejected++; }
                try { a.life = fraction; } catch { rejected++; }
                try { a["hp"] = 2147483648; } catch { rejected++; }
                try { a["life"] = fraction; } catch { rejected++; }
                return [rejected, a.hp, a.life, Object.keys(a)];
            }
            export func references(Actor a, Boss b, key) {
                a.ally = b;
                var original = a[key];
                var rejected = 0;
                try { a[key] = 42; } catch { rejected++; }
                var same = a.ally == b;
                a[key] = null;
                return [original == b, same, rejected, a.ally == null, Roster.echo(null) == null];
            }
            """, typeof(Actor), typeof(Boss), typeof(Roster));
        using var domain = engine.CreateDomain();
        var actor = new Actor();
        var receiver = engine.ToNativeDatum(actor);
        ScriptAssert.Equal(new object[] { 6, int.MaxValue, int.MaxValue, new[] { "hp", "limit" } },
            domain.Execute("TEST", "numbers", receiver, ScriptDatum.FromNumber(1.25)));
        Assert.Equal(int.MaxValue, actor.Hp);
        ScriptAssert.Equal(new object[] { true, true, 1, true, true },
            domain.Execute("TEST", "references", receiver, engine.ToNativeDatum(new Boss()), ScriptDatum.FromString("ally")));
        Assert.Null(actor.Ally);
    }
}
