using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests.Runtime;

public sealed class HostArgumentTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ConversionPreservesSlicesKindsDefaultsAndState(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            context state;
            type Unary(Number x) Number;
            func expose(Unary f) { return f; }
            export func make() { return expose(x => 1); }
            export func collect(...items) { return items; }
            export func read(a = 7) { return [state.tag, a]; }
            export func fail() { throw "failure"; }
            export const factor = 3;
            """, mode);
        using var scope = domain;
        var state = new ScriptObject();
        state.Define("tag", ScriptDatum.FromString("custom"));
        var marker = new ScriptObject();
        ScriptObject[] objects = [
            new NumberValue(-1), new NumberValue(2.5), BooleanValue.True, new StringValue("s"),
            null!, ScriptObject.Null, new Int64Value(long.MinValue), new UInt64Value(ulong.MaxValue),
            marker, new NumberValue(9), new NumberValue(-1)
        ];
        ScriptAssert.Equal(new object[] { "custom", 7 }, domain.Execute("TEST", "read", state, ReadOnlySpan<ScriptObject>.Empty));
        ScriptAssert.Equal(new object[] { "custom", 2.5 }, domain.Execute("TEST", "read", state, objects.AsSpan(1, 1)));
        ScriptAssert.Equal(new object?[] { "custom", null }, domain.Execute("TEST", "read", state, objects.AsSpan(4, 1)));

        var saved = Assert.IsType<ScriptArray>(domain.Execute("TEST", "collect", objects.AsSpan(1, 9)).Object);
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "fail", objects));
        Assert.Throws<AuroraException>(() => domain.Execute("TEST", "unknown", objects));
        domain.Execute("TEST", "collect", objects);
        Assert.Equal(9, saved.Length);
        ScriptAssert.Equal(2.5, saved.GetElement(0));
        ScriptAssert.Equal(true, saved.GetElement(1));
        ScriptAssert.Equal("s", saved.GetElement(2));
        ScriptAssert.Equal(null, saved.GetElement(3));
        ScriptAssert.Equal(null, saved.GetElement(4));
        Assert.Equal(ValueKind.Int64, saved.GetElement(5).Kind);
        Assert.Equal(long.MinValue, saved.GetElement(5).Int64);
        Assert.Equal(ValueKind.UInt64, saved.GetElement(6).Kind);
        Assert.Equal(ulong.MaxValue, saved.GetElement(6).UInt64);
        Assert.Same(marker, saved.GetElement(7).Object);
        ScriptAssert.Equal(9, saved.GetElement(8));

        var many = new ScriptObject[65];
        many[^1] = marker;
        var rest = Assert.IsType<ScriptArray>(domain.Execute("TEST", "collect", many).Object);
        Assert.Equal(65, rest.Length);
        Assert.Same(marker, rest.GetElement(64).Object);

        var view = domain.Execute("TEST", "make");
        var module = Assert.IsType<ScriptModule>(domain.GetModule("TEST"));
        module.DefineExport("callback", view, true, false, true);
        ScriptAssert.Equal(1, domain.Execute("TEST", "callback", objects.AsSpan(1, 1)));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "callback", objects));

        using var block = engine.CompileBlock("""
            import m from './main';
            return [m.factor, first, last];
            """, new CompileBlockOptions { Domain = domain, Parameters = ["first", "b", "c", "d", "e", "f", "g", "h", "last"] });
        ScriptAssert.Equal(new object[] { 3, 2.5, 9 }, block.Invoke(objects.AsSpan(1, 9)));
        ScriptAssert.Equal(new object?[] { 3, 2.5, null }, block.Invoke(domain, objects.AsSpan(1, 7)));
        using var other = engine.CreateDomain();
        Assert.Throws<AuroraException>(() => block.Invoke(other, objects));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    public void NestedCallsUseIndependentStorageAndRespectReadOnlyInputs(int count)
    {
        using var workspace = new TestWorkspace();
        var engine = workspace.CreateEngine();
        using var domain = engine.CreateEmptyDomain(null);
        var outer = new ScriptObject[count];
        var inner = new ScriptObject[count];
        Array.Fill(outer, new NumberValue(10));
        Array.Fill(inner, new NumberValue(20));
        using var nested = new CompiledBlock(engine, (_, values) =>
        {
            Assert.Equal(count, values.Length);
            return values[^1];
        }, []);
        using var block = new CompiledBlock(engine, (_, values) =>
        {
            ScriptAssert.Equal(20, nested.Invoke(domain, inner));
            return values[^1];
        }, []);
        ScriptAssert.Equal(10, block.Invoke(domain, outer));
        var raw = new ScriptDatum[count + 2];
        raw[count] = ScriptDatum.FromNumber(42);
        using var direct = new CompiledBlock(engine, (_, values) =>
        {
            ReadOnlySpan<ScriptDatum> source = raw;
            Assert.True(source.Overlaps(values, out var offset));
            Assert.Equal(1, offset);
            return values[^1];
        }, []);
        ScriptAssert.Equal(42, direct.Invoke(new ScriptContext(domain), raw.AsSpan(1, count)));
        ScriptAssert.Equal(42, direct.Invoke(domain, raw.AsSpan(1, count)));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    public async Task LastArgumentSurvivesBufferAndImportBoundaries(int count)
    {
        using var workspace = new TestWorkspace();
        var names = Enumerable.Range(0, count).Select(i => "a" + i).ToArray();
        var (engine, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            export const factor = 3;
            export func last({{string.Join(",", names)}}) { return {{names[^1]}}; }
            """);
        using var scope = domain;
        using var block = engine.CompileBlock($"return {names[^1]};", new CompileBlockOptions { Parameters = names });
        using var imported = engine.CompileBlock($"import m from './main'; return m.factor + {names[^1]};",
            new CompileBlockOptions { Domain = domain, Parameters = names });
        var objects = new ScriptObject[count];
        objects[^1] = new NumberValue(10);
        var raw = new ScriptDatum[count];
        raw[^1] = ScriptDatum.FromNumber(10);
        ScriptAssert.Equal(13, imported.Invoke(domain, objects));
        ScriptAssert.Equal(13, imported.Invoke(domain, raw));

        var symbol = new ScriptMethodSymbol("TEST", "last");
        var bound = domain.BindMethod(symbol);
        double Run() => domain.Execute("TEST", "last", objects).Number + block.Invoke(domain, objects).Number
            + domain.Execute(symbol, objects).Number + domain.Execute(symbol, raw).Number
            + bound.Invoke(objects).Number + bound.Invoke(raw).Number;
        for (var i = 0; i < 64; i++) Assert.Equal(60, Run());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = 0d;
        for (var i = 0; i < 1000; i++) sum += Run();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(60000, sum);
        if (count <= HostArgumentBuffer.Capacity) Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task WarmHostCallsAvoidArgumentAllocations()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func first(a) { return a; }
            """);
        using var scope = domain;
        using var block = engine.CompileBlock("return a;", new CompileBlockOptions { Parameters = ["a"] });
        var context = new ScriptContext(domain);
        var closure = domain.GetMethod("TEST", "first");
        var one = new NumberValue(1);
        var datum = ScriptDatum.FromNumber(1);
        ScriptDatum[] raw = [datum];
        var small = new ScriptObject[8];
        var large = new ScriptObject[256];
        Array.Fill(small, one);
        Array.Fill(large, one);

        double Run() =>
            domain.Execute("TEST", "first", small).Number +
            domain.Execute("TEST", "first", ScriptObject.Null, large).Number +
            domain.Execute("TEST", "first", ScriptObject.Null, one, one).Number +
            domain.Execute("TEST", "first", datum, datum).Number +
            domain.Execute("TEST", "first", raw).Number +
            closure.InvokeClr(context, datum, datum).Number +
            closure.InvokeClrDetached(datum, datum).Number +
            block.Invoke(domain, small).Number +
            block.Invoke(domain, large).Number +
            block.Invoke(domain, datum, datum).Number;

        for (var i = 0; i < 64; i++) Assert.Equal(10, Run());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = 0d;
        for (var i = 0; i < 1000; i++) sum += Run();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(10000, sum);
        Assert.Equal(0, allocated);
    }
}
