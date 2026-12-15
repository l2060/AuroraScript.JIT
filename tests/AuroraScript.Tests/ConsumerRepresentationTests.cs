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

public sealed class ConsumerRepresentationTests
{
    private const string Script = """
        @module(TEST);
        type Data {
            Number n;
            Boolean b;
            String text;
            int64 low;
            uint64 high;
            Int32Array items;
        }
        var Number rate = 1;
        var Int32Array shared = null;
        export func forward(raw) {
            var Number n = raw.n;
            const String text = raw.text;
            var flag = raw.b as Boolean;
            const int64 low = raw.low;
            const uint64 high = raw.high;
            var Int32Array items = raw.items;
            return [n, flag, text, low, high, items];
        }
        export func pass(fn, Number n, Boolean b, String s, Int32Array items) {
            return fn(n,b,s,items);
        }
        export func distribute(raw, target, list) {
            const Number n = raw.n;
            const first = n;
            const Number last = first;
            const Int32Array items = raw.items;
            target.value = last;
            list[0] = items;
            rate = last;
            shared = items;
            return [target.value, list[0], rate, shared];
        }
        export func moduleCopy(raw) {
            rate = raw.n;
            shared = raw.items;
            return [rate,shared];
        }
        export func dynamicCopy(raw) Data {
            return new Data { n: raw.n, b: raw.b, text: raw.text,
                low: raw.low, high: raw.high, items: raw.items };
        }
        export native func copy(Data a) Data {
            return new Data { n: a.n, b: a.b, text: a.text, low: a.low,
                high: a["high"], items: a.items };
        }
        export func run(raw) {
            const data = copy(dynamicCopy(raw));
            return pass((n,b,s,items) => [n,b,s,items], data.n, data.b, data.text, data.items);
        }
        export func mixed(raw) {
            var Number n = raw.n;
            var Int32Array items = raw.items;
            var original = items;
            n += 2;
            items[0] = 3;
            return [n, items[0], original == items];
        }
        export func capture(raw) {
            var Number n = raw.n;
            var Int32Array items = raw.items;
            func change(x) { n = x.n; items = x.items; }
            change(raw);
            return [n,items];
        }
        export func once(fn) { return [fn() as Number, fn() as Number]; }
        export func count() { var i = 0; return once(() => ++i); }
        export func checked(raw) Int32Array { return raw as Int32Array; }
        export native func alias(Int32Array raw) Int32Array {
            const Int32Array result = raw;
            return result;
        }
        type Pair { Int32Array left; Int32Array right; }
        export native func make(Int32Array a, int32 n) Pair {
            return new Pair { left: a, right: new Int32Array(n) };
        }
        export func exercise(raw) {
            const pair = make(alias(raw), 3);
            pair.right[1] = 7;
            return [pair.left == raw, pair.left.tag, pair.right.length, pair.right[1]];
        }
        """;

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ForwardingPreservesTagsIdentityChecksAndEffects(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Script, mode);
        using var scope = domain;
        var array = new ScriptInt32Array(3);
        array.Define("tag", ScriptDatum.FromString("kept"));
        var items = ScriptDatum.FromObject(array);
        var raw = new ScriptObject();
        raw.Define("n", ScriptDatum.FromNumber(-0.0));
        raw.Define("b", ScriptDatum.True);
        raw.Define("text", ScriptDatum.FromString("value"));
        raw.Define("low", ScriptDatum.FromInt64(long.MinValue));
        raw.Define("high", ScriptDatum.FromUInt64(ulong.MaxValue));
        raw.Define("items", items);
        ScriptDatum Invoke(string name, ScriptDatum arg) => TestWorkspace.Execute(domain, name, arguments: [arg]);
        ScriptArray Run(string name) => Assert.IsType<ScriptArray>(Invoke(name, ScriptDatum.FromObject(raw)).Object);
        var result = Run("forward");
        Assert.True(double.IsNegative(result.GetElement(0).Number));
        Assert.Equal(long.MinValue, result.GetElement(3).Int64);
        Assert.Equal(ulong.MaxValue, result.GetElement(4).UInt64);
        Assert.Same(array, result.GetElement(5).Object);
        var copied = Run("run");
        Assert.True(double.IsNegative(copied.GetElement(0).Number));
        ScriptAssert.Equal(true, copied.GetElement(1));
        ScriptAssert.Equal("value", copied.GetElement(2));
        Assert.Same(array, copied.GetElement(3).Object);
        var distributed = Assert.IsType<ScriptArray>(TestWorkspace.Execute(domain, "distribute", arguments:
            [ScriptDatum.FromObject(raw), ScriptDatum.FromObject(new ScriptObject()), ScriptDatum.FromObject(new ScriptArray())]).Object);
        Assert.True(double.IsNegative(distributed.GetElement(0).Number));
        Assert.Same(array, distributed.GetElement(1).Object);
        Assert.True(double.IsNegative(distributed.GetElement(2).Number));
        Assert.Same(array, distributed.GetElement(3).Object);
        Assert.Same(array, Run("moduleCopy").GetElement(1).Object);
        Assert.Same(array, Run("capture").GetElement(1).Object);
        ScriptAssert.Equal(new object[] { 2, 3, true }, Invoke("mixed", ScriptDatum.FromObject(raw)));
        ScriptAssert.Equal(new object[] { true, "kept", 3, 7 }, Invoke("exercise", items));
        ScriptAssert.Equal(new object[] { 1, 2 }, TestWorkspace.Execute(domain, "count"));
        ScriptAssert.Equal(null, Invoke("checked", ScriptDatum.Null));
        Assert.Same(array, Invoke("checked", items).Object);
        Assert.Throws<AuroraRuntimeException>(() => Invoke("checked", ScriptDatum.True));
        raw.SetPropertyValue("items", new ScriptFloat64Array(3));
        foreach (var name in new[] { "forward", "dynamicCopy", "moduleCopy", "mixed", "capture" })
            Assert.Throws<AuroraRuntimeException>(() => Run(name));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NativeReferencesCheckAtEntryAndRetainIdentity(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func relay(Vec2 point) Vec2 { return point; }
            export func measure(Vec2 point) Number {
                const Vec2 copy = point;
                return copy.length();
            }
            export func wrapped(raw) {
                const Vec2 point = raw;
                return [point, point];
            }
            """, mode, nativeTypes: true);
        using var scope = domain;
        var point = new Host.Vec2(3, 4);
        ScriptDatum Call(string name, ScriptDatum arg) => TestWorkspace.Execute(domain, name, arguments: [arg]);
        var datum = ScriptDatum.FromObject(point);
        Assert.Same(point, Call("relay", datum).Object);
        ScriptAssert.Equal(null, Call("relay", ScriptDatum.Null));
        ScriptAssert.Equal(5, Call("measure", datum));
        var pair = Assert.IsType<ScriptArray>(Call("wrapped", datum).Object);
        Assert.Same(point, pair.GetElement(0).Object);
        Assert.Same(point, pair.GetElement(1).Object);
        foreach (var name in new[] { "relay", "measure", "wrapped" })
            Assert.Throws<AuroraRuntimeException>(() => Call(name, ScriptDatum.FromObject(new ScriptObject())));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var assembly = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")));
            var methods = assembly.GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            var measure = IlReader.GetCalls(methods.Single(m => m.Name == "measure$typed"));
            Assert.Single(measure, c => c.Name == "GetNullableNativeObject");
            Assert.DoesNotContain(measure, c => c.Name is "CheckNativeObject" or "FromObject");
            var wrapped = IlReader.GetCalls(methods.Single(m => m.Name == "wrapped$typed"));
            Assert.Single(wrapped, c => c.Name == "CheckNativeObject");
            Assert.DoesNotContain(wrapped, c => c.Name == "GetNullableNativeObject");
        }
#endif
    }

#if NET9_0_OR_GREATER
    [Fact]
    public async Task DatumSinksRetainValidatedInputsAndNativeSinksRetainStorage()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Script, CompilationMode.Persistence);
        using var scope = domain;
        var assembly = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")));
        var methods = assembly.GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        MethodBase[] Calls(string name) => IlReader.GetCalls(methods.Single(m => m.Name == name)).ToArray();
        foreach (var name in new[] { "forward$typed", "pass$typed", "distribute$typed", "dynamicCopy$typed", "copy$native", "moduleCopy$typed", "checked$typed" })
        {
            var calls = Calls(name);
            Assert.DoesNotContain(calls, c => c.DeclaringType == typeof(PackedArrayBoundaryOps));
            Assert.DoesNotContain(calls, c => c.Name is "get_Number" or "get_Boolean" or "get_Int64" or
                "get_UInt64" or "FromNumber" or "FromBoolean" or "FromString" or "FromInt64" or
                "FromUInt64" or "GetStringValue" or "CheckInt64Value" or "CheckUInt64Value");
        }
        Assert.DoesNotContain(Calls("copy$native"), c => c.DeclaringType == typeof(TypeCheckOps));
        Assert.Single(Calls("checked$typed"), c => c.Name == "CheckInt32Array");
        Assert.Single(Calls("forward$typed"), c => c.Name == "CheckNumber");
        Assert.DoesNotContain(Calls("alias$native"), c => c.DeclaringType == typeof(PackedArrayBoundaryOps) ||
            c.DeclaringType == typeof(TypeCheckOps));
        var make = Calls("make$native");
        Assert.Single(make, c => c.DeclaringType == typeof(PackedArrayBoundaryOps) && c.Name == "FromInt32Storage");
        Assert.Single(make, c => c.IsConstructor && c.DeclaringType == typeof(ScriptInt32Array));
        Assert.DoesNotContain(make, c => c.Name is "ToInt32Storage" or "CheckInt32Array");
    }
#endif
}
