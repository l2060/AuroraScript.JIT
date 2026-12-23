using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class Float32Tests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task StoresRoundAndArithmeticWidens(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Point { float32 x; }
            var float32 globalValue = 0.1;
            const float32 initial = 0.1;
            native func single(float32 n = 0.1) float32 { return n; }
            native func add(float32 n) float32 { return n + 1; }
            export func run() {
                var float32 n = 16777217;
                var p = new Point { x: 16777217 };
                var wide = n + 1;
                n += 1;
                p.x += 1;
                globalValue += 1;
                return [typeof n, n, wide, ++n, n, p.x, ++p.x, p.x, initial, globalValue,
                    single(), single(0.1), add(16777216), (float32)0.1, 0.1 as float32];
            }
            export func capture() {
                var float32 n = 16777216;
                func bump() { n += 1; }
                bump();
                return n;
            }
            """, mode);
        const double rounded = 16777216;
        const double fraction = (double)0.1f;
        ScriptAssert.Equal(new object[] { "float64", rounded, rounded + 1, rounded, rounded, rounded,
            rounded, rounded, fraction, (double)1.1f, fraction, fraction, rounded, fraction, fraction },
            TestWorkspace.Execute(domain, "run"));
        ScriptAssert.Equal(rounded, TestWorkspace.Execute(domain, "capture"));
    }

    [Fact]
    public async Task DynamicAndCallableBoundariesRejectOverflowAndNonnumericValues()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type SingleMap(float32 n) float32;
            func identity(n) { return n; }
            export native func echo(float32 n) float32 { return n; }
            export func via(n) { return echo(n); }
            export func direct(float32 n) { return n; }
            export func result(n) float32 { return n; }
            export func cast(n) { return (float32)n; }
            export func check(n) { return n as float32; }
            export func local(n) { var float32 x = 0; x = n; return x; }
            export func indirect(n) { const SingleMap f = identity; return f(n); }
            export func isSingle(n) { return n is float32; }
            """);
        foreach (var name in new[] { "echo", "via", "direct", "result", "cast", "check", "local", "indirect" })
        {
            ScriptDatum Run(ScriptDatum arg) => TestWorkspace.Execute(domain, name, arguments: [arg]);
            foreach (var x in new[] { 0.1, 16777217d, -0d, float.Epsilon, float.MaxValue, double.Epsilon, double.PositiveInfinity })
            {
                var value = Run(ScriptDatum.FromNumber(x));
                Assert.Equal(ValueKind.Number, value.Kind);
                Assert.Equal(BitConverter.DoubleToInt64Bits((float)x), BitConverter.DoubleToInt64Bits(value.Number));
            }
            Assert.True(double.IsNaN(Run(ScriptDatum.FromNumber(double.NaN)).Number));
            Assert.Equal((double)(float)ulong.MaxValue, Run(ScriptDatum.FromUInt64(ulong.MaxValue)).Number);
            Assert.Throws<AuroraRuntimeException>(() => Run(ScriptDatum.FromNumber(double.MaxValue)));
            Assert.Throws<AuroraRuntimeException>(() => Run(ScriptDatum.FromString("1")));
            Assert.Throws<AuroraRuntimeException>(() => Run(ScriptDatum.Null));
        }
        foreach (var x in new[] { 0.5, 0.1, 16777217d, double.MaxValue })
            ScriptAssert.Equal((double)(float)x == x, TestWorkspace.Execute(domain, "isSingle", arguments: [ScriptDatum.FromNumber(x)]));
    }

    [Fact]
    public async Task ConstantsAndDocumentTagsPreserveTheDeclaredWidth()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func limits() {
                return [float32.MIN_VALUE, float32.MAX_VALUE, float32.MIN_SAFE_INTEGER, float32.MAX_SAFE_INTEGER];
            }
            export func doc() {
                var data = tdoc { Float32 n 0.1, float32 count 16777217, Float64 wide 16777217 };
                var copy = TDoc.parse(TDoc.stringify(data));
                copy.count = 16777219;
                return [copy.n, copy.count, copy.wide, TDoc.stringify(copy)];
            }
            """);
        ScriptAssert.Equal(new object[] { (double)float.MinValue, (double)float.MaxValue, -16777215, 16777215 },
            TestWorkspace.Execute(domain, "limits"));
        ScriptAssert.Equal(new object[] { (double)0.1f, 16777220, 16777217,
            "{Float32 n 0.1,Float32 count 16777220,Float64 wide 16777217}" }, TestWorkspace.Execute(domain, "doc"));
        Assert.Throws<TypedDocumentException>(() => TypedDocumentSerializer.Deserialize(engine, "{Float32 x 1e100}"));
    }

    [Fact]
    public async Task AssignmentResultsReflectTheRoundedDocumentField()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var doc = TDoc.parse("{Float32 x 16777216}");
                var key = "x";
                return [++doc.x, doc.x, ++doc[key], doc[key], doc.x += 1, doc[key] = 16777217, doc.x];
            }
            """);
        ScriptAssert.Equal(new object[] { 16777216, 16777216, 16777216, 16777216, 16777216, 16777216, 16777216 },
            TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task NativeFloatParametersFieldsAndImportedMethodsRoundOnce()
    {
        using var workspace = new TestWorkspace();
        var engine = new AuroraEngine(EngineOptions.Default
            .WithCompiler(c => c.SourceResolver = AuroraScript.Core.ScriptSources.FileSystem(workspace.Root))
            .WithCompiler(c => c.WithNativeTypes(typeof(SingleFixture))));
        workspace.WriteSource("main.as", """
            @module(TEST);
            export native func widen(float32 x) float64 { return x + 1; }
            export func run(n) {
                var v = new SingleFixture(n);
                var a = v.read();
                v.x = 16777216;
                v.x += 1;
                var f = SingleFixture.echo;
                return [a, ++v.x, v.x, SingleFixture.echo(n), SingleFixture.echo(0.1),
                    SingleFixture.echo(), f(n), widen(16777217)];
            }
            export func set(n) { return SingleFixture.echo(n); }
            """);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        const double f = (double)0.1f;
        ScriptAssert.Equal(new object[] { f, 16777216, 16777216, f, f, f, f, 16777217 },
            TestWorkspace.Execute(domain, "run", "TEST", 0.1));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "set", "TEST", double.MaxValue));
        using var block = engine.CompileBlock("import m from './main'; return m.widen(16777217);",
            new CompileBlockOptions { Domain = domain });
        ScriptAssert.Equal(16777217, block.Invoke(ReadOnlySpan<ScriptDatum>.Empty));
    }

    [Theory]
    [InlineData("func bad() { var float32 x = 1e100; }")]
    [InlineData("func bad() { return tdoc Float32 1e100; }")]
    [InlineData("func bad() { return (float32)1e100; }")]
    public async Task LiteralOverflowIsDiagnosed(string source)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync("@module(TEST); " + source));
    }
}

[NativeType("SingleFixture")]
public sealed partial class SingleFixture : ScriptObject
{
    [Export("x")] public float X;

    [Export]
    public SingleFixture(float x) : base(NativePrototype) => X = x;

    [Export("read")]
    public float Read() => X;

    [Export("echo")]
    public static float Echo(float x = 0.1f) => x;
}
