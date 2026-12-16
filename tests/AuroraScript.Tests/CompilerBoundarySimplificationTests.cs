using AuroraScript.Compiler.Backend.Code;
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

public sealed class CompilerBoundarySimplificationTests
{
    private static readonly string[] Comparisons = ["Equal", "NotEqual", "Less", "LessEqual", "Greater", "GreaterEqual"];

    [Fact]
    public void MetadataBindsCoreMethodsWithoutRemovingCompatibilityEntryPoints()
    {
        Assert.Equal(typeof(ScriptDatum).GetMethod(nameof(ScriptDatum.TypeOf)), TypedRuntimeMetadata.TypeOf);
        Assert.Equal(9, TypedRuntimeMetadata.ResolveClosureDelegate.Length);
        for (var index = 0; index < 9; index++)
        {
            var name = index == 0 ? "Resolve" : "Resolve" + (index - 1);
            var method = TypedRuntimeMetadata.ResolveClosureDelegate[index];
            Assert.Equal(typeof(DynamicMethodRegistry).GetMethod(name), method);
            Assert.Equal(typeof(ClosureOps).GetMethod(name)!.ReturnType, method.ReturnType);
        }
        foreach (var name in Comparisons)
        {
            Assert.Null(typeof(TypedRuntimeMetadata).GetField(name));
            Assert.NotNull(typeof(ValueOps).GetMethod(name));
        }
        Assert.NotNull(typeof(ValueOps).GetMethod(nameof(ValueOps.TypeOf)));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ComparisonsTypeOfAndClosuresKeepTheirResults(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func input() { return 2; }
            var a = input();
            func other() { return 3; }
            var b = other();
            var comparisons = [a == b, a != b, a < b, a <= b, a > b, a >= b];
            var kind = typeof a;
            var condition = (a < b) && (a != b);
            var sum = 4;
            sum += a < b;
            var sameDate = Date.parse(1000) == Date.parse(1000);
            func make() { var captured = 5; return x => x + captured; }
            export func classify(value) { return typeof value; }
            export func run() {
                var closure = make();
                return [comparisons, kind, condition, sum, sameDate, closure(4)];
            }
            """, mode);
        ScriptAssert.Equal(new object[] { new object[] { false, true, true, true, false, false },
            "number", true, 5, true, 9 }, TestWorkspace.Execute(domain, "run"));
        ScriptAssert.Equal("string", TestWorkspace.Execute(domain, "classify", arguments: [ScriptDatum.FromString("text")]));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            var calls = StringOptimizationTests.GetCalls(methods.Single(m => m.Name == "Initialize"));
            foreach (var name in Comparisons)
            {
                Assert.Contains(calls, m => m.DeclaringType == typeof(ValueOps) && m.Name == name + "Boolean");
                Assert.DoesNotContain(calls, m => m.DeclaringType == typeof(ValueOps) && m.Name == name);
            }
            Assert.Contains(calls, m => m.DeclaringType == typeof(ScriptDatum) && m.Name == nameof(ScriptDatum.TypeOfString));
            var classify = StringOptimizationTests.GetCalls(methods.Single(m => m.Name == "classify$typed"));
            Assert.Contains(classify, m => m.DeclaringType == typeof(ScriptDatum) && m.Name == nameof(ScriptDatum.TypeOf));
            Assert.DoesNotContain(calls, m => m.DeclaringType == typeof(ValueOps) && m.Name == nameof(ValueOps.TypeOf));
        }
#endif
    }

    private sealed class ArrayLike : ScriptObject
    {
        protected internal override ScriptDatum TypeOfValue => TypeNames.Array;
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BranchStoragePredicatesAndTypeGuardsRespectDynamicValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func arrayTest(v) { return typeof v == "array"; }
            func recur(v) {
                if (v == null) return "null";
                var kind = typeof v;
                if (kind == "number" || kind == "string") return "" + v;
                if (arrayTest(v)) {
                    var items = [];
                    for (var i = 0; i < v.length; i++) items.push(recur(v[i]));
                    return "[" + items.join(", ") + "]";
                }
                if (kind != "object") return v + "";
                var pieces = [];
                pieces.push(v.key + ": " + recur(v.value));
                return "{" + pieces.join(", ") + "}";
            }
            export func run() { return recur([1, null, {key: "a", value: "x"}]); }
            export func lookup(v) {
                var t = typeof v;
                if (t == "array") return v.length;
                if (typeof v == "string") return v.toUpperCase();
                return -1;
            }
            export func changed(v) {
                var t = typeof v;
                v = "abc";
                if (t == "array") return v.length;
                return -1;
            }
            export func predicateValue(v) { return arrayTest(v); }
            export func once() {
                var count = 0;
                func argument() { count++; return []; }
                if (arrayTest(argument())) return count;
                return -count;
            }
            export func compare(String a, String b) { return [a == b, a != b, "" + a, b + ""]; }
            export func branch(v) {
                if (v) { var data = []; data = "changed"; return data.length; }
                return 0;
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal("[1, null, {a: x}]", TestWorkspace.Execute(domain, "run"));
        ScriptAssert.Equal(1, TestWorkspace.Execute(domain, "once"));
        ScriptAssert.Equal(7, TestWorkspace.Execute(domain, "branch", arguments: [ScriptDatum.FromBoolean(true)]));
        var array = ScriptDatum.FromObject(new ScriptArray(0));
        ScriptAssert.Equal(0, TestWorkspace.Execute(domain, "lookup", arguments: [array]));
        ScriptAssert.Equal("ABC", TestWorkspace.Execute(domain, "lookup", arguments: [ScriptDatum.FromString("abc")]));
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "changed", arguments: [array]));
        var impostor = new ArrayLike();
        impostor.Define("length", ScriptDatum.FromNumber(21));
        ScriptAssert.Equal(21, TestWorkspace.Execute(domain, "lookup", arguments: [ScriptDatum.FromObject(impostor)]));
        ScriptAssert.Equal(new object[] { true, false, "null", "null" },
            TestWorkspace.Execute(domain, "compare", arguments: [ScriptDatum.Null, ScriptDatum.Null]));
        ScriptAssert.Equal(new object[] { false, true, "null", "" },
            TestWorkspace.Execute(domain, "compare", arguments: [ScriptDatum.Null, ScriptDatum.FromString("")]));
        domain.GetModule("TEST").Define("arrayTest", ScriptDatum.FromBonding(
            (ScriptContext _, ScriptObject _, Span<ScriptDatum> _, ref ScriptDatum r) => r = ScriptDatum.FromBoolean(false)));
        ScriptAssert.Equal(-1, TestWorkspace.Execute(domain, "once"));
        domain.GetModule("TEST").Define("arrayTest", ScriptDatum.FromBonding(
            (ScriptContext _, ScriptObject _, Span<ScriptDatum> _, ref ScriptDatum r) => r = ScriptDatum.FromString("host")));
        ScriptAssert.Equal("host", TestWorkspace.Execute(domain, "predicateValue", arguments: [array]));
#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        var recur = methods.Single(m => m.Name == "recur$typed");
        Assert.Equal(typeof(ScriptDatum), recur.GetParameters()[1].ParameterType);
        var calls = StringOptimizationTests.GetCalls(recur);
        Assert.Contains(calls, c => c.Name == nameof(ClosureFunction.MatchesModuleEntry));
        Assert.Contains(calls, c => c.Name == nameof(ScriptDatum.TypeOfString));
        Assert.Contains(calls, c => c.DeclaringType == typeof(string) && c.Name == nameof(string.Equals));
        Assert.DoesNotContain(calls, c => c.Name is "FromNullableString" or "CheckArrayValue" or "EqualBoolean"
            or "GetStringValue" or "FormatString" or "FromObject" or "Add");
        var lookup = StringOptimizationTests.GetCalls(methods.Single(m => m.Name == "lookup$typed"));
        Assert.Contains(lookup, m => m.DeclaringType == typeof(ScriptArray) && m.Name == "get_Length");
        Assert.Contains(lookup, m => m.DeclaringType == typeof(StringValue) && m.Name == "ToUpperCaseCore");
#endif
    }
}
