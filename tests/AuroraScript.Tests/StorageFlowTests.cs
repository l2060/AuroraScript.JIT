using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class StorageFlowTests
{
    private const string Source = """
        @module(TEST);
        var Array shared = [3];
        var Number rate = 1;
        native func accept(float64 n, Boolean b, String s, int32 i, Int32Array a) float64 {
            if (b) return n + i + a[0]; return s.length;
        }
        native func add(float64 x, float64 y) float64 { return x+y; }
        native func asArray(Array values) Array { return values; }
        native func identity(value) Array { return [value]; }
        export func via(raw) Number {
            return add(accept(raw.n, raw.b, raw.s, raw.i, raw.a), raw.n);
        }
        export func indirect(fn, raw) {
            return fn(raw.n, raw.b, raw.s, raw.i, raw.a);
        }
        export func compare(raw) { return indirect(accept, raw); }
        export func send(Number n) { return identity(n); }
        export func precise(raw) { return exact(raw.low, raw.high); }
        native func exact(int64 low, uint64 high) Array { return [low, high]; }
        export func order(x) {
            var trace = 0;
            func step() { trace = trace * 10 + 1; return 2; }
            try { add(x,step(),step()); } catch (e) { return [trace,e.message]; }
        }
        export func branch(raw, Boolean choose) {
            var Number n = raw.n;
            var Int32Array a = raw.a;
            if (choose) { n = raw.i; a = raw.other; }
            else { n = raw.next; }
            return [n,a];
        }
        export func branchMixed(raw, Boolean choose) {
            var Number n = raw.n;
            if (choose) n = raw.i;
            n += 2;
            return n;
        }
        export func access(Int32Array a) {
            a[0] = 4;
            a[0]++;
            return a[0] + a.length;
        }
        export func nullStore(Int32Array a) {
            var i=0;
            try { a[i++] = ++i; } catch { return i; }
            return -1;
        }
        export func arraySize(Array a) { return a.length; }
        export func temporary(float64 n) {
            var [first, second, missing] = [n,2];
            var {y,x} = {x:n, y:3};
            return first + second + y + x + [n,4][1] + ({a:n,b:5}).b + [n,n].length;
        }
        export func effects() {
            var i=0;
            var value=[++i,++i,++i][1];
            var field=({a:++i,b:++i}).a;
            var [first,second,missing]=[++i,++i];
            var thrown=false;
            func fail() { throw 'after'; }
            try { var ignored=[++i,fail()][0]; } catch { thrown=true; }
            return [i,value,field,first,second,missing,thrown];
        }
        export func escaping(a) {
            const arr = [a, a];
            const obj = {v:arr};
            obj.v[0] = 4;
            return [arr[0], arr[1], obj.v == arr];
        }
        export func read() { return [(shared as Array) as Array, rate as Number]; }
        export func readThrough() Array { return asArray(shared) as Array; }
        export func twice(fn) { return [rate,fn(),rate]; }
        export func mutate() { return twice(() => rate = 8); }
        """;

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CheckedDirectCallsAndBranchesPreserveSemantics(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Source, mode);
        using var scope = domain;
        ScriptDatum Run(string name, params ScriptDatum[] args) => TestWorkspace.Execute(domain, name, arguments: args);
        var a = new ScriptInt32Array(1);
        var other = new ScriptInt32Array(1);
        var input = new ScriptObject();
        input.Define("n", ScriptDatum.FromNumber(2.5));
        input.Define("b", ScriptDatum.True);
        input.Define("s", ScriptDatum.Null);
        input.Define("i", ScriptDatum.FromNumber(3));
        input.Define("next", ScriptDatum.FromNumber(-0.0));
        input.Define("low", ScriptDatum.FromInt64(long.MinValue));
        input.Define("high", ScriptDatum.FromUInt64(ulong.MaxValue));
        input.Define("a", ScriptDatum.FromObject(a));
        input.Define("other", ScriptDatum.FromObject(other));
        var raw = ScriptDatum.FromObject(input);
        ScriptAssert.Equal(8, Run("via", raw));
        ScriptAssert.Equal(20, Run("temporary", 2));
        ScriptAssert.Equal(6, Run("access", ScriptDatum.FromObject(new ScriptInt32Array(1))));
        ScriptAssert.Equal(2, Run("nullStore", ScriptDatum.Null));
        Assert.Throws<AuroraRuntimeException>(() => Run("arraySize", ScriptDatum.FromObject(a)));
        ScriptAssert.Equal(new object?[] { 8, 2, 4, 6, 7, null, true }, Run("effects"));
        ScriptAssert.Equal(new object[] { 4, 9, true }, Run("escaping", 9));
        ScriptAssert.Equal(5.5, Run("compare", raw));
        ScriptAssert.Equal(new object[] { 3 }, Run("send", 3));
        var exact = Assert.IsType<ScriptArray>(Run("precise", raw).Object);
        Assert.Equal(long.MinValue, exact.GetElement(0).Int64);
        Assert.Equal(ulong.MaxValue, exact.GetElement(1).UInt64);
        var yes = Assert.IsType<ScriptArray>(Run("branch", raw, ScriptDatum.True).Object);
        ScriptAssert.Equal(3, yes.GetElement(0));
        Assert.Same(other, yes.GetElement(1).Object);
        var no = Assert.IsType<ScriptArray>(Run("branch", raw, ScriptDatum.False).Object);
        Assert.True(double.IsNegative(no.GetElement(0).Number));
        Assert.Same(a, no.GetElement(1).Object);
        ScriptAssert.Equal(5, Run("branchMixed", raw, ScriptDatum.True));
        ScriptAssert.Equal(new object[] { 3 }, Run("readThrough"));
        ScriptAssert.Equal(new object[] { 1, 8, 8 }, Run("mutate"));
        var failure = Assert.IsType<ScriptArray>(Run("order", ScriptDatum.FromString("bad")).Object);
        ScriptAssert.Equal(11, failure.GetElement(0));
        Assert.Contains("float64", failure.GetElement(1).StringText);
        foreach (var key in new[] { "n", "b", "s", "i", "a" })
        {
            var original = input.GetPropertyValue(key);
            input.SetPropertyValue(key, new ScriptObject());
            var direct = Assert.Throws<AuroraRuntimeException>(() => Run("via", raw));
            var indirect = Assert.Throws<AuroraRuntimeException>(() => Run("compare", raw));
            Assert.Equal(indirect.Message, direct.Message);
            if (key == "i") Assert.Throws<AuroraRuntimeException>(() => Run("branch", raw, ScriptDatum.True));
            input.SetPropertyValue(key, original);
        }
#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        MethodBase[] Calls(string name) => IlReader.GetCalls(methods.Single(m => m.Name == name + "$typed")).ToArray();
        var via = Calls("via");
        Assert.DoesNotContain(Calls("temporary"), m => m.IsConstructor &&
            (m.DeclaringType == typeof(ScriptArray) || m.DeclaringType == typeof(ScriptObject)) ||
            m.Name is "GetDestructureElement" or "GetElementIndex" or "GetProperty" or "CreateObject3");
        Assert.Contains(via, m => m.Name == "accept$native");
        Assert.Contains(via, m => m.Name == "add$native");
        Assert.DoesNotContain(via, m => m.DeclaringType == typeof(CallOps));
        Assert.Single(via, m => m.Name == "FromNumber");
        Assert.Single(via, m => m.Name == "ToInt32Storage");
        Assert.DoesNotContain(Calls("branch"), m => m.Name is "get_Number" or "FromNumber" or "CheckNumberValue" ||
            m.DeclaringType == typeof(PackedArrayBoundaryOps));
        Assert.DoesNotContain(Calls("send"), m => m.Name is "get_Number" or "FromNumber" or "CheckNumberValue");
        Assert.Single(Calls("read"), m => m.Name == "CheckArray");
        Assert.Single(Calls("readThrough"), m => m.Name is "CheckArrayValue" or "CheckArray");
        Assert.DoesNotContain(Calls("access"), m => m.Name == "ToInt32Storage");
        Assert.Single(Calls("arraySize"), m => m.Name is "CheckArrayValue" or "CheckArray" or "GetNullableNativeObject");
#endif
    }
}
