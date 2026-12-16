using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class NarrowIntegerTests
{
    [Theory]
    [InlineData("int8", -128, 127)]
    [InlineData("uint8", 0, 255)]
    [InlineData("int16", -32768, 32767)]
    [InlineData("uint16", 0, 65535)]
    public async Task ExactBoundaries(string type, int min, int max)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            export native func echo({{type}} value) {{type}} { return value; }
            export func direct(value) { return echo(value); }
            export func check(value) { return value as {{type}}; }
            export func result(value) {{type}} { return value; }
            export func assign(value) { var {{type}} n = 0; n = value; return n; }
            """);
        foreach (var name in new[] { "echo", "direct", "check", "result", "assign" })
        {
            ScriptDatum Run(ScriptDatum arg) => TestWorkspace.Execute(domain, name, arguments: [arg]);
            foreach (var n in new[] { min, 0, max })
                ScriptAssert.Equal(n, Run(ScriptDatum.FromNumber(n)));
            foreach (var n in new[] { min - 1, max + 1, -0.0, 0.5, double.NaN, double.PositiveInfinity })
                Assert.Contains(type, Assert.Throws<AuroraRuntimeException>(() => Run(ScriptDatum.FromNumber(n))).Message);
            Assert.Throws<AuroraRuntimeException>(() => Run(ScriptDatum.FromString("1")));
            Assert.Throws<AuroraRuntimeException>(() => Run(ScriptDatum.Null));
        }
    }

    [Fact]
    public async Task CompiledImportsRetainTheNativeContract()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export native func widen(uint8 x) uint16 { return x + x; }
            """);
        using var valid = engine.CompileBlock("import m from './main'; return m.widen(255);",
            new CompileBlockOptions { Domain = domain });
        ScriptAssert.Equal(510, valid.Invoke(System.ReadOnlySpan<ScriptDatum>.Empty));
        using var invalid = engine.CompileBlock("import m from './main'; return m.widen(256);",
            new CompileBlockOptions { Domain = domain });
        Assert.Throws<AuroraRuntimeException>(() => invalid.Invoke(System.ReadOnlySpan<ScriptDatum>.Empty));
    }

    [Fact]
    public async Task NumericStorageDoesNotProveNarrowParameterAndCallbackContracts()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type ByteMap(uint8 x) uint8;
            var int32 hits = 0;
            native func take(uint8 x, int32 other) uint8 { return x; }
            func identity(x) { return x; }
            func invalid(x) { return x + 1; }
            export func direct(int32 x) { return take(x, ++hits); }
            export func count() { return hits; }
            export func indirect(int32 x) { const ByteMap f = identity; return f(x); }
            export func output() { const ByteMap f = invalid; return f(255); }
            export func lambda() { const ByteMap f = x => x + 1; return f(255); }
            export func local(int32 x) { var uint8 n = 0; n += x; return n; }
            """);
        foreach (var name in new[] { "direct", "indirect", "local" })
        {
            ScriptAssert.Equal(255, TestWorkspace.Execute(domain, name, arguments: [ScriptDatum.FromNumber(255)]));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, name, arguments: [ScriptDatum.FromNumber(256)]));
        }
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "count"));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "output"));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "lambda"));
    }

    [Theory]
    [InlineData("func f() { var int8 n = -129; }")]
    [InlineData("func f() { const uint8 n = 256; }")]
    [InlineData("func f() int16 { return 32768; }")]
    [InlineData("func f(uint16 n = -1) {}")]
    [InlineData("func f() { return 1.5 as uint8; }")]
    [InlineData("func f() { return -0 as int8; }")]
    [InlineData("native func g(uint8 n) {} func f() { g(256); }")]
    public async Task InvalidLiteralsFailAtCompilation(string source)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); " + source));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ArithmeticWidensAndStoresValidateBeforeMutation(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Pixel { uint8 r; }
            var uint8 channel = 255;
            var Pixel pixel = new Pixel { r: 255 };
            native func widen(uint8 n) uint16 { return n + n; }
            export func run() {
                var bytes = new UInt8Array(1);
                bytes[0] = 511;
                const uint8 value = bytes[0];
                return [value, typeof value, value + value, widen(value), widen(channel)];
            }
            export func local() { var uint8 n = 255; return ++n; }
            export func module() { channel++; }
            export func add() { channel += 1; }
            export func field() { pixel.r += 1; }
            export func set(value) { pixel.r = value; }
            export func state() { return [channel, pixel.r]; }
            export func captured() {
                var uint8 n = 255;
                func bump() { n++; }
                bump();
            }
            """, mode);
        ScriptAssert.Equal(new object[] { 255, "number", 510, 510, 510 }, TestWorkspace.Execute(domain, "run"));
        foreach (var method in new[] { "local", "module", "add", "field", "set", "captured" })
        {
            var error = Assert.Throws<AuroraRuntimeException>(() =>
                TestWorkspace.Execute(domain, method, arguments: [ScriptDatum.FromNumber(256)]));
            Assert.Contains("uint8", error.Message);
            ScriptAssert.Equal(new object[] { 255, 255 }, TestWorkspace.Execute(domain, "state"));
        }
    }
}
