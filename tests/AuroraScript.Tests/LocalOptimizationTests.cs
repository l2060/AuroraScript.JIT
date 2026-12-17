using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class LocalOptimizationTests
{
    private const string Source = """
        @module(TEST);
        export func fields(int32 n) {
            var total = 0;
            for (var i=0; i<n; i++) {
                var record = { x: i, y: i+1 };
                record.sum = record.x + record.y;
                total = total + record.sum;
            }
            return total;
        }
        export func ordered() {
            var i=0;
            var pair={a:i++,b:i++};
            pair.c=pair.b+pair.a+i++;
            return [pair.a,pair.b,pair.c,i];
        }
        export func numericEdges() {
            var pair={zero: -0.0, invalid: 0.0 / 0.0};
            return [1.0/pair.zero, pair.invalid];
        }
        export func rewritten() {
            var p={x:2};
            p.x=p.x+1;
            var first=p.x;
            delete p.x;
            return [first,p.x];
        }
        export func escape() {
            var a={x:1};
            var b=a;
            b.x=3;
            return [a==b,a.x];
        }
        export func missing(flag) {
            var a={x:1};
            if (flag) { a.y=2; }
            return a.y;
        }
        export func folded() {
            const part="ar"+"ray";
            var unused;
            for (var i=0;i<3;i++) unused="never"+part;
            return part+"s";
        }
        export func effects() {
            var i=0;
            var x=i++;
            x=i++;
            return i;
        }
        export func cells() {
            func build() {
                var x=1;
                var y=x+1;
                return () => { x=x+y; y=y*2; return x; };
            }
            var first=build();
            var second=build();
            return [first(),first(),second(),first()];
        }
        export func shared() {
            func build() { var x=1;return () => { x=x+1;return x; }; }
            var a=build();
            var b=a;
            return [a(),b(),a()];
        }
        export func escaping() {
            func build() { var x=1;return () => { x=x+1;return x; }; }
            var a=build();
            return a;
        }
        export func useEscaped() { var a=escaping();return [a(),a()]; }
        func provide() {
            var p=new Float64Array(2);
            p[0]=3;
            p[1]=5;
            return p;
        }
        export func reduce() {
            var a=provide();
            var sum=0;
            for (var i=0;i<2;i++) sum=sum+a[i];
            return sum;
        }
        export func prefix(Int32Array a) {
            var n=a.length;
            var dest=new Int32Array(n);
            for(var i=0;i<n;i++) {
                var j=i;
                while(j>0) {
                    dest[j]=dest[j-1]+1;
                    j--;
                }
            }
            return dest;
        }
        export func tooShort(Int32Array a) {
            var dest=new Int32Array(a.length-1);
            for(var i=0;i<a.length;i++) dest[i]=1;
        }
        export func increased(Int32Array a) {
            for(var i=0;i<a.length;i++) {
                var j=i;
                j++;
                a[j]=0;
            }
        }
        export func repeated() {
            var a=provide();
            var sum=0;
            var i=0;
            while (i<2) { sum=sum+a[i]; i++; }
            return sum;
        }
        export func changing() {
            var a=provide();
            var sum=0;
            for (var i=0;i<2;i++) {
                sum=sum+a[i];
                a=[7,11];
            }
            return sum;
        }
        """;

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task LocalOptimizationsPreserveEffectsIdentityAndDynamicCalls(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Source, mode, enableHotReload: true);
        using var scope = domain;
        ScriptDatum Run(string name, params ScriptDatum[] args) => TestWorkspace.Execute(domain, name, arguments: args);
        ScriptAssert.Equal(100, Run("fields", ScriptDatum.FromNumber(10)));
        ScriptAssert.Equal(new object[] { 0, 1, 3, 3 }, Run("ordered"));
        var edges = Assert.IsType<ScriptArray>(Run("numericEdges").Object);
        Assert.True(double.IsNegativeInfinity(edges[0].Number));
        Assert.True(double.IsNaN(edges[1].Number));
        ScriptAssert.Equal(new object?[] { 3, null }, Run("rewritten"));
        ScriptAssert.Equal(new object[] { true, 3 }, Run("escape"));
        ScriptAssert.Equal(null, Run("missing", ScriptDatum.FromBoolean(false)));
        ScriptAssert.Equal(2, Run("missing", ScriptDatum.FromBoolean(true)));
        ScriptAssert.Equal("arrays", Run("folded"));
        ScriptAssert.Equal(2, Run("effects"));
        ScriptAssert.Equal(new object[] { 3, 7, 3, 15 }, Run("cells"));
        ScriptAssert.Equal(new object[] { 2, 3, 4 }, Run("shared"));
        ScriptAssert.Equal(new object[] { 2, 3 }, Run("useEscaped"));
        var input = ScriptDatum.FromObject(new ScriptInt32Array(4));
        var prefix = Assert.IsType<ScriptInt32Array>(Run("prefix", input).Object);
        for (int i = 0; i < 4; i++) Assert.Equal(i, prefix.GetElement(i));
        Assert.Throws<AuroraRuntimeException>(() => Run("tooShort", input));
        Assert.Throws<AuroraRuntimeException>(() => Run("increased", input));
        ScriptAssert.Equal(8, Run("reduce"));
        ScriptAssert.Equal(8, Run("repeated"));
        ScriptAssert.Equal(14, Run("changing"));
        var next = ScriptDatum.FromArray(new ScriptArray(new[] { ScriptDatum.FromString("a"), ScriptDatum.FromString("b") }));
        int calls = 0;
        domain.GetModule("TEST").Define("provide", ScriptDatum.FromBonding(
            (ScriptContext _, ScriptObject _, Span<ScriptDatum> _, ref ScriptDatum r) => { calls++; r = next; }));
        ScriptAssert.Equal("0ab", Run("reduce"));
        ScriptAssert.Equal("0ab", Run("repeated"));
        next = ScriptDatum.Null;
        Assert.Throws<AuroraRuntimeException>(() => Run("reduce"));
        Assert.Equal(3, calls);

#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        MethodInfo Entry(string name) => methods.Single(m => m.Name == name + "$typed");
        Assert.DoesNotContain(IlReader.GetCalls(Entry("fields")), m => m.DeclaringType == typeof(ScriptObject));
        Assert.DoesNotContain(IlReader.GetCalls(Entry("folded")), m => m.Name == "Concat");
        Assert.DoesNotContain(IlReader.GetCalls(Entry("cells")), m => m.Name == "Invoke0");
        Assert.Contains(IlReader.GetCalls(Entry("shared")), m => m.Name == "Invoke0");
        bool directLoad = false, directStore = false;
        var prefixCalls = IlReader.GetCalls(Entry("prefix"), op =>
        {
            directLoad |= op == OpCodes.Ldelem_I4;
            directStore |= op == OpCodes.Stelem_I4;
        });
        Assert.True(directLoad && directStore);
        Assert.DoesNotContain(prefixCalls, m => m.DeclaringType == typeof(ScriptPackedArray));
        Assert.DoesNotContain(IlReader.GetCalls(Entry("increased")), m => m.DeclaringType == typeof(ScriptPackedArray));
        bool direct = false;
        var reads = IlReader.GetCalls(Entry("reduce"), op => direct |= op == OpCodes.Ldelem_R8);
        Assert.True(direct);
        Assert.Contains(reads, m => m.Name == "GetElementIndex");
        Assert.DoesNotContain(reads, m => m.Name == "ToFloat64Array");
#endif
    }
}
