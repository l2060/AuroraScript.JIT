using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class NativeEntryContractTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DiscardedExceptionsDoNotMaterializeErrors(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func throwTest() { throw 'first'; }
            export func swallow() {
                try { throwTest(); } finally {}
                var count = 0;
                try { throwTest(); } catch { count++; } finally { count++; }
                return count;
            }
            export func nested() {
                try { try { throwTest(); } finally { return 7; } } finally {}
                return 0;
            }
            export func loop() {
                var count = 0;
                for (var i = 0; i < 3; i++) {
                    try { try {} finally { if (i == 0) continue; break; } }
                    finally { count++; }
                }
                return count;
            }
            export func observed() {
                try { throw 'second'; } catch (e) { return e.message; }
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "swallow"));
        ScriptAssert.Equal(7, TestWorkspace.Execute(domain, "nested"));
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "loop"));
        ScriptAssert.Equal("second", TestWorkspace.Execute(domain, "observed"));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            var calls = StringOptimizationTests.GetCalls(methods.Single(m => m.Name == "swallow$typed"));
            Assert.DoesNotContain(calls, m => m.DeclaringType == typeof(ExceptionOps));
            Assert.Contains(StringOptimizationTests.GetCalls(methods.Single(m => m.Name == "observed$typed")),
                m => m.DeclaringType == typeof(ExceptionOps) && m.Name == nameof(ExceptionOps.ToScriptError));
        }
#endif
    }

    [Fact]
    public async Task SharedLocalFactsKeepShadowedCapturedAndDestructuredSlotsSeparate()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func step(int32 x) Number {
                var y = x++;
                { var y = 40; y++; }
                return y * 10 + x;
            }
            export func run() {
                var [first, second] = [2, 3];
                var read = () => second;
                { var second = 8; first += second; }
                return [first, read(), step(2)];
            }
            """);
        using (domain)
            ScriptAssert.Equal(new object[] { 10, 3, 23 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ImportedMembersRespectCapturedAndBlockBindings(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("lib.as", """
            export native func f() Number { return 11; }
            export const x = 11;
            """);
        workspace.WriteSource("main.as", """
            @module(TEST);
            import lib from './lib';
            func capture(lib) {
                var call = () => lib.f();
                var read = () => lib.x;
                return [call(), read()];
            }
            native func genuine() Number {
                { var lib = 3; }
                return lib.f() + lib.x;
            }
            export func run() {
                return [capture({ f: () => 23, x: 37 }), genuine()];
            }
            """);
        var path = Path.Combine(workspace.Root, "result.dll");
        var engine = workspace.CreateEngine(mode, assemblyOut: path, enableModuleConstInlining: true);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object[] { new object[] { 23, 37 }, 22 }, TestWorkspace.Execute(domain, "run"));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var method = Assembly.Load(File.ReadAllBytes(path)).GetTypes().SelectMany(t => t.GetMethods())
                .Single(m => m.Name == "genuine$native");
            Assert.Contains(StringOptimizationTests.GetCalls(method), call => call.Name == "f$native");
        }
#endif
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task KnownNullOperandsKeepEffectsAndSourceOrder(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var trace = 0;
            native func touch() void { trace = trace * 10 + 1; }
            native func get(Int32Array a) Int32Array { trace = trace * 10 + 2; return a; }
            native func take(Int32Array a) Boolean { return a == null; }
            native func right(Int32Array a) Boolean { return get(a) == touch(); }
            native func left(Int32Array a) Boolean { return touch() != get(a); }
            native func argument() Boolean { return take(touch()); }
            native func fail() void { throw 'expected'; }
            export func run() {
                var a = new Int32Array(1);
                var r = right(a);
                var l = left(a);
                var v = argument();
                var caught = false;
                try { take(fail()); } catch (e) { caught = true; }
                return [r, l, v, trace, caught];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { false, true, true, 21121, true }, TestWorkspace.Execute(domain, "run"));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            foreach (var name in new[] { "right", "left", "argument" })
            {
                var method = methods.Single(m => m.Name == name + "$native");
                var calls = StringOptimizationTests.GetCalls(method, op =>
                {
                    Assert.NotEqual(FlowControl.Cond_Branch, op.FlowControl);
                    Assert.False(op == OpCodes.Box || op == OpCodes.Newarr || op == OpCodes.Newobj);
                });
                Assert.Single(calls, call => call.Name == "touch$native");
            }
        }
#endif
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ImportedCallsUseTheActualParameterAndReturnRepresentations(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("math.as", """
            export native func amount(int32 value) Number { return value; }
            export native func shift(Number value) Number { return value >> 1; }
            """);
        workspace.WriteSource("main.as", """
            @module(TEST);
            import math from './math';
            export func run() { return [math.amount(7) + 0.5, math.shift(7.5) + 0.25]; }
            """);
        var engine = workspace.CreateEngine(mode, assemblyOut: Path.Combine(workspace.Root, "result.dll"));
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object[] { 7.5, 3.25 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NativeReturnsPassThroughCatchAndFinally(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func caught(Boolean fail) Number {
                try { if (fail) throw 'expected'; return 7; } catch (e) { return 8; }
            }
            native func cleanup() Number { try { return 7; } finally { var ignored = 1; } }
            native func overrideResult() Number { try { return 7; } finally { return 9; } }
            export native func swallowed() Number {
                try { throw 'ignored'; } finally { var ignored = 1; }
            }
            export func run() { return [caught(false), caught(true), cleanup(), overrideResult()]; }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { 7, 8, 7, 9 }, TestWorkspace.Execute(domain, "run"));
            // try/finally consumes the script exception, then the Number contract checks the implicit null.
            var error = Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "swallowed"));
            Assert.Contains("Number", error.Message);
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PackedArrayResultsPreserveIdentityAcrossNativeAndDatumCalls(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("buffers.as", """
            export native func same(Int32Array values) Int32Array { return values; }
            export native func make() Int32Array {
                try { return null; } finally { return new Int32Array(2); }
            }
            export native func absent() UInt8Array { return null; }
            export native func checkedArray(value) Int32Array { return value; }
            """);
        workspace.WriteSource("main.as", """
            @module(TEST);
            import buffers from './buffers';
            export func wrongArray(value) { return buffers.checkedArray(value); }
            export func run() {
                var a = buffers.make();
                var b = buffers.same(a);
                b[0] = 42;
                var closure = buffers.same;
                var c = closure(a);
                return [a.length, a[0], a == b, a == c, buffers.absent() == null];
            }
            """);
        var engine = workspace.CreateEngine(mode, assemblyOut: Path.Combine(workspace.Root, "result.dll"));
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object[] { 2, 42, true, true, true }, TestWorkspace.Execute(domain, "run"));
        var error = Assert.Throws<AuroraRuntimeException>(() =>
            TestWorkspace.Execute(domain, "wrongArray", arguments: [ScriptDatum.FromNumber(1)]));
        Assert.Contains("Int32Array", error.Message);
    }
}
