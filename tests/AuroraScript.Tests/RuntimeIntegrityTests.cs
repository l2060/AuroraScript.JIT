using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Property;
using AuroraScript.Runtime.Pool;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class RuntimeIntegrityTests
{
    private const string Source = """
        @module(TEST);
        var effects=0;
        func effect() { effects=effects+1; return 1; }
        export func observed() {return effects;}
        export func storeArray(Array a, Number i) {a[i]=effect();}
        export func storePacked(Int32Array a, Number i) {a[i]=effect();}
        export func storeDynamic(a, i) {a[i]=effect();}
        export func dynamicWrite(a, i) { a[i] = 9; }
        export func numberWrite(a, Number i) { a[i] = 9; }
        export func arrayWrite(Array a, Number i) { a[i] = 9; }
        export func packedWrite(Int32Array a, Number i) { a[i] = 9; }
        export func dynamicRead(a, i) { return a[i]; }
        export func packedRead(Int32Array a, Number i) { return a[i]; }
        export func packedSigned(Int32Array a, int64 i) { return a[i]; }
        export func packedUnsigned(Int32Array a, uint64 i) { a[i]=1; }
        export func compound(Int32Array a, Number i) { a[i]+=1; }
        export func copyLoop(Int32Array a, int32 n) {
            for(var i=0;i<n;i++) a[i]=i+1;
        }
        export func copyLength(Int32Array a) {
            for(var i=0;i<a.length;i++) a[i]=i+1;
        }
        export func changeIndex(Int32Array a) {
            for(var i=0;i<a.length;i++) { i=i+3; a[i]=7; }
        }
        export func change(a, i) { a[i]++; }
        export func remove(a, i) { delete a[i]; }
        export func push(Array a) { a.push(3,4,5); }
        export func append(a) { a.push(3); }
        export func many(a) { a.push(3,4,5,6,7); }
        export func pop(a) { a.pop(); }
        export func reverse(a) { a.reverse(); }
        export func sort(a) { a.sort(); }
        export func shift(a) { a.shift(); }
        export func unshift(a) { a.unshift(3); }
        export func fill(a) { a.fill(3); }
        export func putByte(a) { Conv8.setUInt8(a,0,9); }
        export func putInt(UInt8Array a) { Conv8.setInt32(a,0,4); }
        export func putString(UInt8Array a) { Conv8.setString(a,0,"abc"); }
        export func getByte(UInt8Array a) { return Conv8.getUInt8(a,0); }
        export func plus(Int32Array a) { a[0] += 2; }
        export func bump(Int32Array a) { a[0]++; }
        export native func nativeWrite(Int32Array a) void { a[0] = 9; }
        export native func nativeLoop(Int32Array a) void {
            for (var i=0; i<2; i++) {
                a[i] = 1;
                Object.freeze(a);
            }
        }
        export func freeze(a) { Object.freeze(a); return 5; }
        export func late(Int32Array a) { a[0] = freeze(a); }
        export func literal() { return /domainProbe/; }
        export func mark() { var r = /domainProbe/; r.marker = 9; }
        """;

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ClrArrayFaultsRespectEvaluationOrderAndScriptBoundaries(CompilationMode mode)
    {
        const string source = """
            @module(TEST);
            var effects=0;
            func index() { effects=effects*10+1; return 2; }
            func value() { effects=effects*10+2; return "invalid"; }
            export func caught(Int32Array a) {
                try { return a[2]; } catch(e) { return e.message; }
            }
            export func read(Int32Array a) { return a[2]; }
            export func length(Int32Array a) { return a.length; }
            export func change(Int32Array a) { a[2]++; }
            export func write(Int32Array a) { a[2]=7; }
            export func signed(Int64Array a) { effects=0; a[index()]=value(); }
            export func unsigned(UInt64Array a) { effects=0; a[index()]=value(); }
            export func dynamicStore(a) { effects=0; a[index()]=value(); }
            export func observed() { return effects; }
            """;
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(source, mode);
        using var scope = domain;
        AuroraRuntimeException Fault(string name, ScriptDatum receiver) =>
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, name, arguments: [receiver]));
        var input = ScriptDatum.FromObject(new ScriptInt32Array(2));
        foreach (var method in new[] { "read", "write", "change" })
        {
            Assert.IsType<IndexOutOfRangeException>(Fault(method, input).InnerException);
            Assert.IsType<NullReferenceException>(Fault(method, ScriptDatum.Null).InnerException);
        }
        Assert.IsType<NullReferenceException>(Fault("length", ScriptDatum.Null).InnerException);
        foreach (var receiver in new[] { input, ScriptDatum.Null })
            ScriptAssert.Equal(Fault("read", receiver).Message, TestWorkspace.Execute(domain, "caught", arguments: [receiver]));

        foreach (var (name, array) in new (string, ScriptPackedArray)[] {
            ("signed", new ScriptInt64Array(2)), ("unsigned", new ScriptUInt64Array(2)) })
        {
            var packed = ScriptDatum.FromObject(array);
            foreach (var method in new[] { name, "dynamicStore" })
            {
                Assert.IsType<IndexOutOfRangeException>(Fault(method, packed).InnerException);
                ScriptAssert.Equal(12, TestWorkspace.Execute(domain, "observed"));
            }
            Assert.IsType<NullReferenceException>(Fault(name, ScriptDatum.Null).InnerException);
            ScriptAssert.Equal(12, TestWorkspace.Execute(domain, "observed"));
        }
        Assert.Contains("expected int64", Fault("signed", ScriptDatum.FromObject(new ScriptInt64Array(3))).Message);
        Assert.Contains("expected uint64", Fault("unsigned", ScriptDatum.FromObject(new ScriptUInt64Array(3))).Message);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ArrayIndexValidationPreservesEffectsAndBounds(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Source, mode);
        using var scope = domain;
        var array = new ScriptArray(2);
        var packed = new ScriptInt32Array(2);
        var a = ScriptDatum.FromArray(array);
        var p = ScriptDatum.FromObject(packed);
        void Reject(string method, ScriptDatum receiver, ScriptDatum index = default) =>
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, method, arguments: [receiver, index]));
        foreach (var index in new[] { ScriptDatum.FromNumber(4294967296d), ScriptDatum.FromNumber(-4294967295d),
            ScriptDatum.FromNumber(double.NaN), ScriptDatum.FromNumber(double.PositiveInfinity), ScriptDatum.FromInt64(4294967296L),
            ScriptDatum.FromUInt64(ulong.MaxValue), ScriptDatum.FromString("4294967296") })
        {
            foreach (var name in new[] { "dynamicWrite", "dynamicRead", "change", "remove" })
            {
                Reject(name, a, index);
                Reject(name, p, index);
            }
            if (index.Kind != ValueKind.Number) continue;
            Reject("numberWrite", p, index);
            Reject("arrayWrite", a, index);
            Reject("packedWrite", p, index);
            Reject("packedRead", p, index);
            Reject("compound", p, index);
        }
        Reject("packedSigned", p, ScriptDatum.FromInt64(long.MinValue));
        Reject("packedUnsigned", p, ScriptDatum.FromUInt64(1UL << 63));
        Reject("changeIndex", p);
        var shortArray = new ScriptInt32Array(2);
        var shortDatum = ScriptDatum.FromObject(shortArray);
        Reject("copyLoop", shortDatum, ScriptDatum.FromNumber(3));
        Assert.Equal(1, shortArray.GetElement(0));
        Assert.Equal(2, shortArray.GetElement(1));
        shortArray.SetElement(0, 8);
        TestWorkspace.Execute(domain, "copyLoop", arguments: [shortDatum, ScriptDatum.FromNumber(0)]);
        Assert.Equal(8, shortArray.GetElement(0));
        TestWorkspace.Execute(domain, "copyLength", arguments: [shortDatum]);
        Assert.Equal(1, shortArray.GetElement(0));
        var invalid = ScriptDatum.FromNumber(4294967296d);
        Reject("storeArray", a, invalid);
        Reject("storePacked", p, invalid);
        Reject("storeDynamic", p, invalid);
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "observed"));
        string Error(string name) => Assert.Throws<AuroraRuntimeException>(() =>
            TestWorkspace.Execute(domain, name, arguments: [p, ScriptDatum.FromNumber(2)])).Message;
        Assert.Equal(Error("dynamicRead"), Error("packedRead"));
        ScriptAssert.Equal(new object?[] { null, null }, a);
        Assert.Equal(0, packed.GetElement(0));
        TestWorkspace.Execute(domain, "dynamicWrite", arguments: [a, ScriptDatum.FromNumber(-1)]);
        TestWorkspace.Execute(domain, "packedWrite", arguments: [p, ScriptDatum.FromNumber(1.5)]);
        ScriptAssert.Equal(9, array[1]);
        Assert.Equal(9, packed.GetElement(1));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task FreezeProtectsOrdinaryArraysAndRejectsPackedStorage(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Source, mode);
        using var scope = domain;
        void Reject(string method, ScriptDatum receiver) =>
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, method, arguments: [receiver, ScriptDatum.FromNumber(0)]));
        var array = new ScriptArray(2);
        var a = ScriptDatum.FromArray(array);
        TestWorkspace.Execute(domain, "freeze", arguments: [a]);
        Assert.True(array.IsFrozen);
        foreach (var name in new[] { "push", "append", "many", "pop", "reverse", "sort", "shift", "unshift", "dynamicWrite", "arrayWrite", "change" })
            Reject(name, a);
        ScriptAssert.Equal(new object?[] { null, null }, a);

        var packed = new ScriptInt32Array(2);
        var p = ScriptDatum.FromObject(packed);
        var error = Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "freeze", arguments: [p]));
        Assert.Contains("Packed arrays cannot be frozen", error.Message);
        Assert.False(packed.IsFrozen);
        foreach (var (name, expected) in new[] { ("fill", 3), ("nativeWrite", 9), ("plus", 11), ("bump", 12), ("dynamicWrite", 9), ("packedWrite", 9) })
        {
            TestWorkspace.Execute(domain, name, arguments: [p, ScriptDatum.FromNumber(0)]);
            Assert.Equal(expected, packed.GetElement(0));
        }
        packed.SetElement(0, 4);
        Assert.Equal(4, packed.GetElement(0));
        var loop = new ScriptInt32Array(2);
        Reject("nativeLoop", ScriptDatum.FromObject(loop));
        Assert.Equal(1, loop.GetElement(0));
        Assert.Equal(0, loop.GetElement(1));
        var bytes = new ScriptUInt8Array(4);
        Assert.Throws<AuroraRuntimeException>(bytes.Frozen);
        var buffer = ScriptDatum.FromObject(bytes);
        foreach (var method in new[] { "putByte", "putInt", "putString" })
            TestWorkspace.Execute(domain, method, arguments: [buffer]);
        ScriptAssert.Equal(97, TestWorkspace.Execute(domain, "getByte", arguments: [buffer]));
        var late = new ScriptInt32Array(1);
        Reject("late", ScriptDatum.FromObject(late));
        Assert.Equal(0, late.GetElement(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PackedStorageViewsRemainMutable(bool createFirst)
    {
        int[] data = [1, 2];
        var original = (ScriptInt32Array)PackedArrayBoundaryOps.FromInt32Storage(data).Object;
        var raw = (uint[])(object)data;
        if (createFirst) PackedArrayBoundaryOps.FromUInt32Storage(raw);
        Assert.Throws<AuroraRuntimeException>(original.Frozen);
        var view = (ScriptUInt32Array)PackedArrayBoundaryOps.FromUInt32Storage(raw).Object;
        Assert.False(original.IsFrozen);
        Assert.False(view.IsFrozen);
        view.SetElement(0, 10);
        Assert.Equal(10, data[0]);
        data[0] = -1;
        Assert.Equal(uint.MaxValue, view.GetElement(0));
        Assert.Equal(-1, original.GetElement(0));
    }

    [Fact]
    public void NonTailDeletesReuseVacantSlotsWithoutReorderingKeys()
    {
        var shape = HiddenClass.Root.AddProperty("a", PropertyFlags.FullAccess, out _)
            .AddProperty("b", PropertyFlags.FullAccess, out _);
        for (int i = 0; i < 100; i++)
        {
            var key = i % 2 == 0 ? "a" : "b";
            shape = shape.RemoveProperty(key).AddProperty(key, PropertyFlags.FullAccess, out _);
            Assert.Equal(2, shape._maxSlot);
            Assert.Equal(key, shape.Properties[1].Name);
            Assert.NotEqual(shape.Properties[0].Meta.Slot, shape.Properties[1].Meta.Slot);
        }
    }

    [Fact]
    public void IndependentObjectsShareOnlyBoundedImmutableLayouts()
    {
        Parallel.For(0, 8, worker =>
        {
            for (int i = 0; i < 1000; i++)
            {
                var key = $"entry{worker}_{i}";
                var obj = new ScriptObject();
                obj.Define(key, ScriptDatum.FromNumber(i));
                obj.Define("common", ScriptDatum.FromNumber(worker));
                Assert.True(obj.DeletePropertyValue(key));
                obj.Define(key, ScriptDatum.FromNumber(12));
                ScriptAssert.Equal(worker, obj.GetPropertyDatum(null!, "common"));
                ScriptAssert.Equal(12, obj.GetPropertyDatum(null!, key));
            }
        });
        Assert.InRange(HiddenClass.Root.TransitionCapacity, 1, HiddenClass.MaxBranches + 1);
    }

    [Fact]
    public void RegexCacheEvictionDoesNotChangeLiveLiteralHandles()
    {
        WeakReference<ScriptRegex> slot = null!;
        var original = RegexManager.ResolveLiteral("fixed", "g", ref slot);
        for (int i = 0; i < RegexManager.Capacity * 2; i++)
            RegexManager.Resolve($"unique{i}", "");
        Assert.InRange(RegexManager.CachedCount, 1, RegexManager.Capacity);
        Assert.Same(original, RegexManager.ResolveLiteral("fixed", "g", ref slot));
    }

    [Fact]
    public async Task RegexLiteralsAreImmutableAcrossDomains()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync(Source);
        using var first = domain;
        using var second = engine.CreateDomain();
        var literal = TestWorkspace.Execute(first, "literal").Object;
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(first, "mark"));
        Assert.True(literal.IsFrozen);
        Assert.Same(literal, TestWorkspace.Execute(second, "literal").Object);
    }
}
