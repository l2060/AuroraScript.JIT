using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class GeneralLoweringTests
{
    private const string Source = """
        @module(TEST);
        func source(Float64Array input) { return input; }
        export func aggregate(Float64Array input) {
            var count = input.length;
            var items = source(input);
            var total = 0.0;
            for (var i = 0; i < count; i++) { total = total + items[i]; }
            return total;
        }
        export func seeded(Float64Array input, seed) {
            var items = source(input);
            var count = input.length;
            var total = seed;
            var i = 0;
            while (i < count) { total = total + items[i]; i++; }
            return total;
        }
        export func partial(Float64Array input) {
            var items = source(input);
            var count = input.length + 1;
            var total = 0.0;
            try { for (var i = 0; i < count; i++) { total = total + items[i]; } }
            catch (err) { return total; }
            return -1;
        }
        export func observed(Float64Array input) {
            var items = source(input);
            var count = input.length;
            var total = 0.0;
            var prior = 0.0;
            for (var i = 0; i < count; i++) {
                prior = total;
                total = total + items[i];
            }
            return [prior, total];
        }
        export func counters() {
            var n = 0;
            return {next: () => ++n, read: () => n};
        }
        export func closures() {
            var a = counters();
            var b = counters();
            var list = [];
            for (var i = 0; i < 2; i++) {
                var local = i;
                list.push(() => ++local);
            }
            return [a.next(), b.read(), a.read(), list[0](), list[1](), list[0]()];
        }
        export func constant() { return `v=${1+2},${true},${null},${"ok"}`; }
        export func fraction() { return `v=${1.5}`; }
        export func edges(input) { var [first,...unused,last] = input; return first + last; }
        export func kept(input) { var [first,...middle,last] = input; return () => middle; }
        export func middle(input) { var [first,...rest,last] = input; return rest; }
        export func branch(a,b) {
            var hits = 0;
            if (a && ++hits || b && ++hits) { hits += 10; }
            return hits;
        }
        """;

    private static ScriptDatum Samples(params double[] values)
    {
        var array = new ScriptFloat64Array(values.Length);
        for (int i = 0; i < values.Length; i++) array.SetElement(i, values[i]);
        return ScriptDatum.FromObject(array);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NumericLoopsAndCapturedBindingsSurviveTypeChanges(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var path = workspace.WriteSource("main.as", Source);
        var output = Path.Combine(workspace.Root, "script.dll");
        var engine = workspace.CreateEngine(mode, enableHotReload: true, assemblyOut: output, stackTrace: false);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptDatum Run(string method, params ScriptDatum[] args) => TestWorkspace.Execute(domain, method, arguments: args);
        var pair = Samples(2, 3);
        ScriptAssert.Equal(5, Run("aggregate", pair));
        ScriptAssert.Equal(0, Run("aggregate", Samples()));
        Assert.True(double.IsNaN(Run("aggregate", Samples(double.NaN)).Number));
        ScriptAssert.Equal(15, Run("seeded", pair, 10));
        var negativeZero = ScriptDatum.FromNumber(-0.0);
        Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(Run("seeded", Samples(), negativeZero).Number));
        Assert.True(double.IsPositiveInfinity(Run("aggregate", Samples(double.PositiveInfinity)).Number));
        ScriptAssert.Equal(new object[] { 2, 5 }, Run("observed", pair));
        ScriptAssert.Equal("x23", Run("seeded", pair, ScriptDatum.FromString("x")));
        ScriptAssert.Equal(5, Run("partial", pair));
        ScriptAssert.Equal(new object[] { 1, 0, 1, 1, 2, 2 }, Run("closures"));
        ScriptAssert.Equal("v=3,True,null,ok", Run("constant"));
        ScriptAssert.Equal(5, Run("edges", pair));
        Assert.Throws<AuroraRuntimeException>(() => Run("edges", 1));
        ScriptAssert.Equal(new object[] { 4 }, Run("middle", Samples(2, 4, 3)));
        ScriptAssert.Equal(11, Run("branch", 1, 1));
        ScriptAssert.Equal(11, Run("branch", 0, 1));
        ScriptAssert.Equal(0, Run("branch", 0, 0));
        var original = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = culture;
            ScriptAssert.Equal("v=1,5", Run("fraction"));
        }
        finally { CultureInfo.CurrentCulture = original; }

        domain.IncrementalPatch(path, "@module(TEST); func source(Float64Array input) { return ['x', 'y']; }");
        ScriptAssert.Equal("0xy", Run("aggregate", pair));
        ScriptAssert.Equal(new object[] { "0x", "0xy" }, Run("observed", pair));
        ScriptAssert.Equal("axy", Run("seeded", pair, ScriptDatum.FromString("a")));
        domain.ReplacePatch(path, Source);
        ScriptAssert.Equal(5, Run("aggregate", pair));
    }

#if NET9_0_OR_GREATER
    [Fact]
    public async Task PersistedCodeKeepsDynamicFallbackAndElidesUnobservableWork()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("main.as", Source);
        var output = Path.Combine(workspace.Root, "script.dll");
        var engine = workspace.CreateEngine(CompilationMode.Persistence, enableHotReload: true, assemblyOut: output, stackTrace: false);
        await engine.BuildAsync(["main.as"]);
        var methods = Assembly.Load(File.ReadAllBytes(output)).GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        MethodInfo Method(string name) => methods.Single(m => m.Name == name + "$typed");
        var calls = IlReader.GetCalls(Method("aggregate"));
        Assert.Single(calls, m => m.DeclaringType == typeof(ValueOps) && m.Name == "Add");
        int arrays = 0;
        IlReader.GetCalls(Method("counters"), op => { if (op == OpCodes.Newarr) arrays++; });
        Assert.Equal(1, arrays);
        Assert.DoesNotContain(IlReader.GetCalls(Method("constant")), m => m.DeclaringType == typeof(System.Text.StringBuilder));
        Assert.DoesNotContain(IlReader.GetCalls(Method("edges")), m => m.Name == "SliceDestructureArray");
        Assert.Contains(IlReader.GetCalls(Method("kept")), m => m.Name == "SliceDestructureArray");
    }
#endif

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task IndexOperationsUseCallerStateAndArrayCallbacksSeeLiveStorage(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("main.as", """
            @module(TEST);
            context bag;
            var seen = 0;
            var a = new Proxy({}, {
                get: (o,key) => { seen=seen*10+bag.tag; return bag.tag; },
                set: (o,key,v) => { seen=seen*10+bag.tag; }
            });
            export func proxy(Number n, int32 i, k) {
                seen=0;
                a[n]=a[i]; a[0]++; a[k]+=1; ++a[k];
                return seen;
            }
            export func growing() {
                var data=[1,2];
                return data.filter((x,i)=>{ if(i==0) { data.push(3,4,5); } return true; });
            }
            export func mutate() {
                var data=[1,2];
                return data.filter((x,i)=>{ data[i]=9; return true; });
            }
            export func refill() {
                var data = [1,2];
                return data.filter((x,i) => {
                    if (i == 0) { data.length = 0; data.push(6,7,8,9,10); }
                    return true;
                });
            }
            export func last(input) {
                var hits=0;
                var index=input.findLastIndex((x,i)=>{hits=hits*10+i; return x==2;});
                return [index,hits];
            }
            """);
        var engine = workspace.CreateEngine(mode, assemblyOut: Path.Combine(workspace.Root, "script.dll"));
        await engine.BuildAsync(["main.as"]);
        static ScriptObject State(int tag)
        {
            var state = new ScriptObject();
            state.Define("tag", ScriptDatum.FromNumber(tag));
            return state;
        }
        using var domain = engine.CreateDomain(_ => { }, State(3));
        ScriptAssert.Equal(77777777, domain.Execute("TEST", "proxy", State(7), new ScriptDatum[] { 0, 0, 0 }));
        ScriptAssert.Equal(55555555, domain.Execute("TEST", "proxy", State(5), new ScriptDatum[] { 1, 1, 1 }));
        ScriptAssert.Equal(new object[] { 1, 2, 3, 4, 5 }, domain.Execute("TEST", "growing"));
        ScriptAssert.Equal(new object[] { 9, 9 }, domain.Execute("TEST", "mutate"));
        ScriptAssert.Equal(new object[] { 6, 7, 8, 9, 10 }, domain.Execute("TEST", "refill"));
        ScriptDatum Last(params ScriptDatum[] values) => TestWorkspace.Execute(domain, "last",
            arguments: [ScriptDatum.FromArray(new ScriptArray(values))]);
        ScriptAssert.Equal(new object[] { 2, 32 }, Last(2, 1, 2, 4));
        ScriptAssert.Equal(new object[] { -1, 0 }, Last());
        ScriptAssert.Equal(new object[] { -1, 10 }, Last(1, 1));
    }
}
