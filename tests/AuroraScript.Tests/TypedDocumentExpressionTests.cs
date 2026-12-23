using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class TypedDocumentExpressionTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ExpressionsUseScriptEvaluationAndKeepReferences(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func twice(Number n) Number { return n * 2; }
            export func run() {
                var i = 0;
                var p = Vec2.from(3, 4);
                var doc = tdoc Object {
                    "first-key" ++i,
                    Number n twice(++i) + 1,
                    position p,
                    readonly Vec2 copy p,
                    String label "a".toUpperCase(),
                    arr [p.x - 1, p.y],
                    Int32Array packed [i, twice(i), 1 + i, (i - 1)],
                    callback twice,
                    scale x => x * 2
                };
                p.x = 0;
                var root = tdoc (doc.n + 1);
                return [doc["first-key"], i, doc.n, doc.position.length(), doc.copy == p,
                    doc.label, doc.arr[0], doc.packed[1], doc.packed[2], doc.packed[3],
                    doc.callback(5), doc.scale(6), root];
            }
            """, mode, nativeTypes: true);
        ScriptAssert.Equal(new object[] { 1, 2, 5, 4, true, "A", 2, 4, 3, 1, 10, 12, 6 },
            TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NamedDocumentSharesScriptTypeAndNestedNativeContract(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Transform { Vec2 position; Number angle; }
            type Player { String name; Transform transform; }
            func length(Player player) Number { return player.transform.position.length(); }
            export func run(x) {
                var player = tdoc Player {
                    readonly name "Aurora",
                    transform { position [x, 4], angle 0 },
                    extra x + 1
                };
                var failed = false;
                try { player.name = "oops"; } catch { failed = true; }
                return [length(player), player.transform.position.x, player.extra, failed, player is Player];
            }
            """, mode, nativeTypes: true);
        ScriptAssert.Equal(new object[] { 5, 3, 4, true, true }, TestWorkspace.Execute(domain, "run", "TEST", 3));
    }

    [Theory]
    [InlineData("arr[0]", "value-1", "times(value)")]
    [InlineData("arr [0]", "value - 1", "times (value)")]
    [InlineData("arr /* index */ [0]", "value/* lhs */-/* rhs */1", "times /* call */ (value)")]
    [InlineData("arr\n[0]", "value\n-\n1", "times\n(value)")]
    public async Task MemberAndArrayExpressionsDoNotDependOnTrivia(string index, string subtraction, string call)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            func times(Number n) Number { return n * 2; }
            export func run(Number value) {
                var arr = [7, 8];
                var doc = tdoc {
                    "first" {{index}}, "result" {{subtraction}}, "doubled" {{call}},
                    Number checkedFirst {{index}}, readonly Number checkedResult {{subtraction}},
                    Number checkedCall {{call}}, Number offset -1, Int32Array data [value],
                    items [{{index}}, {{subtraction}}, {{call}}]
                };
                return [doc.first, doc.result, doc.doubled, doc.checkedFirst, doc.checkedResult,
                    doc.checkedCall, doc.offset, doc.data[0], doc.items[0], doc.items[1], doc.items[2]];
            }
            """);
        ScriptAssert.Equal(new object[] { 7, 4, 10, 7, 4, 10, -1, 5, 7, 4, 10 },
            TestWorkspace.Execute(domain, "run", "TEST", 5));
    }

    [Fact]
    public async Task QuotedNamesAndExplicitTypesDisambiguateWithoutDynamicKeys()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func getScore() Number { return 11; }
            export func run(Number value) {
                var arr = [6];
                var doc = tdoc {
                    "Number" value - 1, Number Array arr[0], "user name" "Alice",
                    readonly Number "attack damage" value*2, "a\"b" arr[0],
                    name value, score getScore(), Number other (value), check value is Number,
                    cast value as Number, item "hi".toUpperCase(), amount 1 + value,
                    nested { Number first arr[0], "result" value - 1 }
                };
                return [doc.Number, doc.Array, doc["user name"], doc["attack damage"],
                    doc["a\"b"], doc.name, doc.score, doc.other, doc.check, doc.cast, doc.item,
                    doc.amount, doc.nested.first, doc.nested.result];
            }
            """);
        ScriptAssert.Equal(new object[] { 4, 6, "Alice", 10, 6, 5, 11, 5, true, 5, "HI", 6, 6, 4 },
            TestWorkspace.Execute(domain, "run", "TEST", 5));
    }

    [Fact]
    public async Task ExplicitTypesSupportForwardDeclarationsAndRegisteredNativeTypes()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(Number value) {
                var point = tdoc pointType { x value };
                var arr = [9];
                var doc = tdoc {
                    pointType p (point), Vec2 v [3, 4], "pointType" value - 1,
                    "Vec2" arr[0], Number String value - 1, Number value,
                    "first" arr[0], "result" value - 1
                };
                return [doc.p.x, doc.v.length(), doc.pointType, doc.Vec2, doc.String, doc.Number,
                    doc.first, doc.result];
            }
            // type first { Number x; }
            const sample = "type result { Number y; }";
            type pointType { Number x; }
            """, nativeTypes: true);
        ScriptAssert.Equal(new object[] { 5, 5, 4, 9, 4, 5, 9, 4 },
            TestWorkspace.Execute(domain, "run", "TEST", 5));
    }

    [Theory]
    [InlineData("first arr[0]")]
    [InlineData("first arr [0]")]
    [InlineData("first arr /* gap */ [0]")]
    [InlineData("first arr\n[0]")]
    [InlineData("Player array [0]")]
    [InlineData("readonly second arr[1]")]
    [InlineData("result value-1")]
    [InlineData("result value - 1")]
    [InlineData("result value /* gap */ - 1")]
    [InlineData("score times(value)")]
    [InlineData("score times (value)")]
    [InlineData("second (arr[1])")]
    [InlineData("result (value - 1)")]
    [InlineData("result (value) - 1")]
    [InlineData("score ((times(value)))")]
    [InlineData("inner { second arr[1] }")]
    public async Task AmbiguousMembersRequireAnExplicitTypeOrQuotedName(string member)
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync($$"""
            @module(TEST);
            func times(Number n) Number { return n * 2; }
            export func run(Number value) {
                var arr = [0, 1, 2, 3];
                var array = arr;
                return tdoc Object { {{member}} };
            }
            """, nativeTypes: true));
        Assert.Equal("AS2109", error.FirstDiagnostic.Code);
        Assert.Contains("explicitly", error.FirstDiagnostic.Message);
        Assert.Contains("quote", error.FirstDiagnostic.Message);
    }

    [Fact]
    public async Task TypedAndQuotedFieldsRemainDistinctWhenNamesCollide()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func sum(Number a, Number b) Number { return a + b; }
            export func run(Number value) {
                var array = [42];
                var doc = tdoc {
                    Int32Array array [0], Number value - 1, "Player" array [0],
                    Number first array[0], "result" value - 1, multi sum(value, sum(1, 2)),
                    total value * (value - 1), Number grouped (value - 1), "quoted" (array[0]),
                    "call" sum(value, 1), f (x, y) => x + y
                };
                return [doc.array[0], doc.value, doc.Player, doc.first, doc.result, doc.multi,
                        doc.total, doc.grouped, doc.quoted, doc.call, doc.f(1, 2)];
            }
            type Player { Number x; }
            """);
        ScriptAssert.Equal(new object[] { 0, -1, 42, 42, 4, 8, 20, 4, 42, 6, 3 },
            TestWorkspace.Execute(domain, "run", "TEST", 5));
    }

    [Fact]
    public async Task ComputedMembersStillRequireCommas()
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() { return tdoc { Int64 min float64.MAX_VALUE Int64 max 9223372036854775807 }; }
            """));
        Assert.Contains("require a comma", error.FirstDiagnostic.Message);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NumericFieldDeclarationsSurviveDocumentRoundTrips(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var values = [int8.MAX_VALUE];
                var doc = tdoc {
                    nested { int8 a int8.MIN_VALUE, uint8 b uint8.MAX_VALUE,
                        int16 c int16.MIN_VALUE, uint16 d uint16.MAX_VALUE,
                        int32 e int32.MIN_VALUE, uint32 f uint32.MAX_VALUE,
                        int64 g int64.MIN_VALUE, uint64 h uint64.MAX_VALUE },
                    int32 Player values[0], float64 ratio 127, readonly int8 "a b" 127, loose 127
                };
                var text = TDoc.stringify(doc);
                var copy = TDoc.parse(text);
                var again = TDoc.stringify(copy);
                var failed = 0;
                try { copy.nested.a = 128; } catch { failed++; }
                try { copy.nested["b"] = -1; } catch { failed++; }
                try { copy.Player = 1.5; } catch { failed++; }
                try { copy.ratio = 9007199254740993L; } catch { failed++; }
                try { copy["a b"] = 1; } catch { failed++; }
                copy.loose = "ok";
                copy.Player = 128;
                copy.ratio = 0.5;
                return [text, again, failed, copy.loose, copy.Player, copy.ratio];
            }
            """, mode);
        const string expected = "{nested {Int8 a -128,UInt8 b 255,Int16 c -32768,UInt16 d 65535," +
            "Int32 e -2147483648,UInt32 f 4294967295,Int64 g -9223372036854775808,UInt64 h 18446744073709551615}," +
            "Int32 Player 127,Float64 ratio 127,readonly Int8 \"a b\" 127,loose 127}";
        ScriptAssert.Equal(new object[] { expected, expected, 5, "ok", 128, 0.5 }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public void BlocksRecognizeNumericTagsAndInitializeEachDomain()
    {
        var engine = new AuroraEngine(EngineOptions.Default);
        using var block = engine.CompileBlock("""
            var doc = tdoc { Int8 x int8.MAX_VALUE, UInt16 y 65535, float64 z 127 };
            doc.x = 3;
            return TDoc.stringify(doc);
            """);
        using var domain = engine.CreateEmptyDomain(null);
        const string expected = "{Int8 x 3,UInt16 y 65535,Float64 z 127}";
        Assert.Equal(expected, block.Invoke(domain).StringText);
        Assert.Equal(expected, block.Invoke(domain).StringText);
        Assert.Equal(expected, block.Invoke(System.ReadOnlySpan<ScriptDatum>.Empty).StringText);
        using var scalar = engine.CompileBlock("return tdoc Int8(127);");
        ScriptAssert.Equal(127, scalar.Invoke(domain));
    }

    [Fact]
    public async Task DocumentNumericTagsWorkInScriptAndStandaloneData()
    {
        using var workspace = new TestWorkspace();
        const string text = "{Int8 a -128,UInt8 b 255,Int16 c -32768,UInt16 d 65535,Int32 e -2147483648," +
            "UInt32 f 4294967295,Int64 g -9223372036854775808,UInt64 h 18446744073709551615," +
            "Float64 min -1.7976931348623157E+308,Float64 max 1.7976931348623157E+308,Float64 z -0}";
        var (engine, domain) = await workspace.CompileModuleAsync(
            "@module(TEST); export func run() { return tdoc " + text + "; }");
        var literal = TestWorkspace.Execute(domain, "run");
        var parsed = TypedDocumentSerializer.Deserialize(engine, text);
        foreach (var value in new[] { literal, parsed })
        {
            Assert.Equal(text, TypedDocumentSerializer.Serialize(engine, value, new() { Indented = false }));
            var verbose = TypedDocumentSerializer.Serialize(engine, value, new() { EmitTypeNames = true });
            Assert.Equal(text, TypedDocumentSerializer.Serialize(engine,
                TypedDocumentSerializer.Deserialize(engine, verbose), new() { Indented = false }));
        }
    }

    [Fact]
    public async Task CheckedAndDynamicPropertiesRemainDistinctAcrossAliases()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Box { Number n; }
            func write(a, k, v) { a[k] = v; }
            export func run() {
                var doc = tdoc { loose 123, Number n 1, readonly String label "ok" };
                var alias = doc;
                var failed = 0;
                try { write(alias, "n", "no"); } catch { failed++; }
                try { write(alias, "label", "no"); } catch { failed++; }
                alias.loose = "yes";
                var text = TDoc.stringify(doc);
                delete doc.loose;
                doc.loose = false;
                return [doc.n, doc.label, doc.loose, failed, doc is Box, text];
            }
            """);
        ScriptAssert.Equal(new object[] { 1, "ok", false, 2, false, "{loose \"yes\",n 1,readonly label \"ok\"}" },
            TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("tdoc { n $(x) }")]
    [InlineData("tdoc $(x)")]
    [InlineData("tdoc [$(x)]")]
    [InlineData("tdoc { [x] 1 }")]
    [InlineData("tdoc { getKey() x }")]
    [InlineData("tdoc { Number n \"x\" }")]
    [InlineData("tdoc { Number n text() }")]
    [InlineData("tdoc { Vec2 p (42) }")]
    [InlineData("tdoc { Vec2 p { x: 1, y: 2 } }")]
    [InlineData("tdoc { Int8Array bytes [1, text()] }")]
    [InlineData("tdoc { Number n x }")]
    [InlineData("tdoc { Vec2 p new Date() }")]
    [InlineData("tdoc Packed { bytes [0, 256] }")]
    [InlineData("tdoc { item = x }")]
    [InlineData("tdoc { String item = x }")]
    [InlineData("tdoc { \"item\" = x }")]
    [InlineData("tdoc { value }")]
    [InlineData("tdoc { value x, \"value\" x }")]
    [InlineData("tdoc { Number \"item name\" x }")]
    [InlineData("tdoc { Number n x.toUpperCase() }")]
    [InlineData("tdoc { Number n x + 'text' }")]
    [InlineData("tdoc { Number n x[0] as String }")]
    [InlineData("tdoc { Vec2 p ([3, 4]) }")]
    [InlineData("tdoc { Number arr[0] }")]
    [InlineData("tdoc Point { x 1 }")]
    [InlineData("tdoc Point { x 1, y \"wrong\" }")]
    public async Task InvalidFormsFailCompilation(string literal)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            "@module(TEST); type Point { Number x; Number y; } type Packed { UInt8Array bytes; } func text() String { return 'x'; } " +
            "export func run(String x) { return " + literal + "; }", nativeTypes: true));
    }

    [Fact]
    public async Task ImportedInitializerResolvesNestedFieldsInTheirDeclaringModule()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("models.as", """
            @module(MODELS);
            type Point { Number x; }
            export type Box { Point p; }
            export func read(Box b) Number { return b.p.x; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import models from "models";
            type Point { String y; }
            export func run() {
                var b = tdoc models.Box { p { x 2 + 3 } };
                var doc = tdoc { models.Box item b, models.Box "other box" (b) };
                return models.read(doc.item) + models.read(doc["other box"]);
            }
            """);
        ScriptAssert.Equal(10, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task NamedFieldsRetainExactWideLiteralsAndCheckCallableSignatures()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Item { int64 id; uint64 stamp; func apply(Number input) Number; }
            export func run() {
                var item = tdoc Item {
                    id 9007199254740993,
                    stamp 18446744073709551615,
                    apply x => x * 2
                };
                return [item.id == 9007199254740993L, item.stamp == 18446744073709551615UL, item.apply(4)];
            }
            """);
        ScriptAssert.Equal(new object[] { true, true, 8 }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task TypedFieldsCheckBothStaticAndDynamicWrites()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func make() { return tdoc { Number count 1, readonly String id "a", other true }; }
            export func update(doc, value) { doc.count = value; }
            export func read() {
                var doc = tdoc Object { x new Vec2(3, 4), int32 n 1 };
                doc.x = "valid";
                doc.n++;
                doc["n"] += 2;
                return [doc.x, doc.n];
            }
            """, nativeTypes: true);
        var target = TestWorkspace.Execute(domain, "make");
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "update", "TEST", target, "bad"));
        ScriptAssert.Equal(new object[] { "valid", 4 }, TestWorkspace.Execute(domain, "read"));
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() { var doc = tdoc { Number num 1 }; doc.num = "no"; }
            """));
    }

    [Fact]
    public async Task ChangingAnonymousFieldsDuringReloadKeepsOldInstancesValid()
    {
        using var workspace = new TestWorkspace();
        const string source = """
            @module(TEST);
            export func make() { return tdoc { Number n 3 }; }
            export func set(obj, value) { obj.n = value; return obj.n; }
            """;
        var (_, domain) = await workspace.CompileModuleAsync(source, enableHotReload: true);
        var before = TestWorkspace.Execute(domain, "make");
        domain.DynamicPatch(workspace.MemorySource("main.as", source.Replace("Number n 3", "String n 'ok'")),
            HotPatchType.Incremental);
        var after = TestWorkspace.Execute(domain, "make");
        ScriptAssert.Equal("yes", TestWorkspace.Execute(domain, "set", "TEST", after, "yes"));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "set", "TEST", before, "no"));
        ScriptAssert.Equal(5, TestWorkspace.Execute(domain, "set", "TEST", before, 5));
    }

    [Fact]
    public async Task DynamicSourcesAreCheckedWithoutConstructingNativeValues()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(v) { return tdoc Object { Vec2 p v }; }
            export func create(v) { return (tdoc Vec2(v)).length(); }
            """, nativeTypes: true);
        var data = TypedDocumentSerializer.Deserialize(engine, "[3,4]");
        var mismatch = Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "run", "TEST", data));
        Assert.Contains("$.p", mismatch.ToString());
        ScriptAssert.Equal(5, TestWorkspace.Execute(domain, "create", "TEST", data));
        foreach (var text in new[] { "Object { x = 1 }", "Object { x $(v) }", "[x + 1]" })
            Assert.Throws<TypedDocumentException>(() => TypedDocumentSerializer.Deserialize(engine, text));
    }
}
