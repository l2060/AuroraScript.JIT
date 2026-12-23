using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using AuroraScript.Tests.Infrastructure;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ExpressionBodyTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ContractsApplyToArgumentsAndResults(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func add(a,b) => a+b;
            func sum(Number a, Number b) => a+b;
            func ints(int32 a,int32 b) => a+b;
            func checkedSum(int32 a,int32 b) int32 => a+b;
            export func run() => [add("1",2), add(1.25,2), sum(1.25,2), sum(9007199254740993L,1),
                sum(18446744073709551615UL,1), ints(2147483647,1), typeof ints(1,2), typeof checkedSum(1,2)];
            export func invalid(x) => sum(x,1);
            export func direct(int32 x, int32 y) => [add(x,y), sum(x,y), ints(x,y)];
            export func dynamicArgs(x,y) => [add(x,y), sum(x,y)];
            export func test(x,y) {
                if (sum(x,y)) return true;
                return false;
            }
            var order = "";
            func mark(x) {
                order += x;
                return x;
            }
            export func ordered(x,y) => ints(mark(x), mark(y));
            export func log() => order;
            export func fractional(x) => ints(1,x);
            export func overflow(x) => checkedSum(x,1);
            export func capture(x) {
                func offset(y=2) => x+y;
                return offset();
            }
            export func makeAdder(x) => y => x+y;
            var total = 0;
            func store(x) void => total = x;
            native func doubleIt(int32 x) int32 => x+x;
            export func effects() {
                store(doubleIt(4));
                return [total, makeAdder(2)(3)];
            }
            """, mode);
        using var scope = domain;
        ScriptDatum Run(string name, params ScriptDatum[] args) => TestWorkspace.Execute(domain, name, arguments: args);
        ScriptAssert.Equal(new object[] { "12", 3.25, 3.25, 9007199254740994L, 0UL, 2147483648d, "float64", "int32" }, Run("run"));
        ScriptAssert.Equal(5, Run("capture", ScriptDatum.FromInt32(3)));
        ScriptAssert.Equal(new object[] { 8, 5 }, Run("effects"));
        var one = ScriptDatum.FromInt32(1);
        var negative = ScriptDatum.FromInt32(-1);
        var wide = ScriptDatum.FromInt64(9007199254740993L);
        ScriptAssert.Equal(new object[] { 2147483648d, 2147483648d, 2147483648d },
            Run("direct", ScriptDatum.FromInt32(int.MaxValue), one));
        ScriptAssert.Equal(new object[] { 9007199254740994L, 9007199254740994L }, Run("dynamicArgs", wide, one));
        ScriptAssert.Equal(new object[] { 0UL, 0UL }, Run("dynamicArgs", ScriptDatum.FromUInt64(ulong.MaxValue), one));
        ScriptAssert.Equal(false, Run("test", one, negative));
        ScriptAssert.Equal(true, Run("test", one, one));
        ScriptAssert.Equal(3, Run("ordered", ScriptDatum.FromInt64(1), ScriptDatum.FromNumber(2d)));
        ScriptAssert.Equal("12", Run("log"));
        Assert.Throws<AuroraRuntimeException>(() => Run("ordered", ScriptDatum.FromString("x"), one));
        ScriptAssert.Equal("12x1", Run("log"));
        Assert.Throws<AuroraRuntimeException>(() => Run("test", one, ScriptDatum.True));
        Assert.Throws<AuroraRuntimeException>(() => Run("invalid", ScriptDatum.FromString("1")));
        Assert.Throws<AuroraRuntimeException>(() => Run("fractional", ScriptDatum.FromNumber(1.25)));
        Assert.Throws<AuroraRuntimeException>(() => Run("overflow", ScriptDatum.FromInt32(int.MaxValue)));

        domain.GetModule("TEST").Define("sum", ScriptDatum.FromBonding(
            (ScriptContext _, ScriptObject _, Span<ScriptDatum> args, ref ScriptDatum result) => result = args[1]));
        ScriptAssert.Equal(new object[] { 3, 2, 3 }, Run("direct", one, ScriptDatum.FromInt32(2)));
        ScriptAssert.Equal(true, Run("test", one, negative));
    }

    [Theory]
    [InlineData("func bad() => ;")]
    [InlineData("func bad() => 1")]
    [InlineData("func bad() => return 1;")]
    [InlineData("func bad(a) => a; func bad(int32 a) => a;")]
    public async Task RejectInvalidDeclarations(string declaration)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); " + declaration));
    }

#if NET9_0_OR_GREATER
    [Theory]
    [InlineData("")]
    [InlineData("Number ")]
    [InlineData("int32 ")]
    public async Task ExpressionAndBlockUseSameArithmetic(string type)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            export func expr({{type}}a,{{type}}b) => a+b;
            export func block({{type}}a,{{type}}b) { return a+b; }
            func local({{type}}a,{{type}}b) => a+b;
            export func caller(int32 x, int32 y) => local(x,y);
            """, CompilationMode.Persistence);
        using var scope = domain;
        var assembly = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")));
        var methods = assembly.GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        var direct = new List<OpCode>();
        var inlined = IlReader.GetCalls(methods.Single(m => m.Name == "caller$typed"), direct.Add);
        Assert.Contains(inlined, c => c.Name == nameof(ClosureFunction.MatchesModuleEntry));
        Assert.Contains(OpCodes.Add, direct);
        Assert.DoesNotContain(inlined, c => c.Name == nameof(ValueOps.Add));
        var expr = methods.Single(m => m.Name == "expr$typed");
        var block = methods.Single(m => m.Name == "block$typed");
        var ops = new List<OpCode>();
        var blockOps = new List<OpCode>();
        var calls = IlReader.GetCalls(expr, ops.Add);
        Assert.Equal(IlReader.GetCalls(block, blockOps.Add), calls);
        Assert.Equal(blockOps, ops);
        if (type == "int32 ")
            Assert.Contains(OpCodes.Add, ops);
        else
            Assert.Contains(calls, c => c.DeclaringType == typeof(ValueOps) && c.Name == nameof(ValueOps.Add));
    }
#endif
}
