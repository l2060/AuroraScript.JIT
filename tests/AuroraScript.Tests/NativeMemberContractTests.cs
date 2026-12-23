using AuroraScript.Compiler.Backend;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Host;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class NativeMemberContractTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NativeMemberRulesSurviveAliasesAndDirectCalls(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("main.as", """
            @module(TEST);
            func replaceMethod(v) {
                var errors = 0;
                try { v.length = () => 77; } catch { errors++; }
                try { v["length"] = () => 78; } catch { errors++; }
                try { Object.assign(v, { length: () => 79 }); } catch { errors++; }
                return errors;
            }
            export func members() {
                var Vec2 v = new Vec2(3, 4);
                var errors = replaceMethod(v);
                var b2 = new IndexedBox();
                try { b2.limit = 20; } catch { errors++; }
                try { b2["size"] = 2; } catch { errors++; }
                b2.custom = () => 42;
                if (b2.custom() != 42) throw "explicitly writable method must remain dynamic";
                var a = v.length();
                var b = v["length"]();
                v.z = 9;
                Object.assign(v, { x: 7 });
                var keys = [];
                for (var k in v) keys.push(k);
                var copy = Object.assign({}, v);
                return [errors, b2.limit, b2.size, a, b, v.x, copy.x, copy.y, copy.z, Object.keys(v), keys, JSON.stringify(v)];
            }
            func weakSetX(v, value) { v.x = value; }
            export func numberField() {
                var Vec2 v = new Vec2(1000, 2000);
                v.x++;
                v.x += 65L;
                var errors = 0;
                try { v.x = 10086L; } catch { errors++; }
                try { weakSetX(v, 10086L); } catch { errors++; }
                var before = v.x;
                v.x = Number(10086L);
                return [errors, before, v.x];
            }
            func weakInc(v) { return ++v.count; }
            func weakWrite(v, n) { v.count = n; }
            export func integers() {
                var v = new IndexedBox();
                var errors = 0;
                v.count = 2147483647;
                try { ++v.count; } catch { errors++; }
                try { weakInc(v); } catch { errors++; }
                try { v.count += 2; } catch { errors++; }
                try { v["count"] = 1.75; } catch { errors++; }
                try { weakWrite(v, "3"); } catch { errors++; }
                try { weakWrite(v, -0.0); } catch { errors++; }
                var maximum = v.count;
                v.count = -2147483648;
                try { v.count--; } catch { errors++; }
                var minimum = v.count;
                v.count = 1;
                var first = v.count++;
                var next = ++v.count;
                return [errors, maximum, minimum, first, next, v.count];
            }
            func weakFreeze(v, b) {
                var errors = 0;
                try { v.x = 7; } catch { errors++; }
                try { v.value = 7; } catch { errors++; }
                try { b[0] = 7; } catch { errors++; }
                return errors;
            }
            export func frozen() {
                var v = new Vec2(3, 4);
                var b = new IndexedBox();
                b[0] = 2;
                Object.freeze(v);
                Object.freeze(b);
                var errors = weakFreeze(v, b);
                try { v.x++; } catch { errors++; }
                try { v.y += 3; } catch { errors++; }
                try { v.x = 9; } catch { errors++; }
                try { v.value = 2; } catch { errors++; }
                try { b[0] = 3; } catch { errors++; }
                try { b[0]++; } catch { errors++; }
                try { Object.assign(v, { x: 8 }); } catch { errors++; }
                return [errors, v.x, v.y, v.value, b[0]];
            }
            export func literal() {
                var Vec2 v = { x: 1, y: 2 };
                return v.x;
            }
            export func assertedLiteral() {
                var v = { x: 1, y: 2 };
                return (v as Vec2).x;
            }
            export func literalArgument() { return readNull({ x: 1, y: 2 }); }
            var calls = 0;
            func side() { calls++; return new Vec2(1, 1); }
            func directNull(Vec2 v) { try { v.add(side()); } catch {} }
            func weakNull(v) { try { v.add(side()); } catch {} }
            export func nullOrder() {
                directNull(null);
                var first = calls;
                calls = 0;
                weakNull(null);
                return [first, calls];
            }
            export func readNull(Vec2 v) { return v.x; }
            export func readIndex(IndexedBox b) { return b[0]; }
            """);
        var options = EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = mode;
            c.SourceResolver = ScriptSources.FileSystem(workspace.Root);
            c.WithNativeTypes(typeof(Vec2), typeof(IndexedBox));
        }).WithOutput(o => o.AssemblyFile = Path.Combine(workspace.Root, "native-members.dll"));
        var engine = new AuroraEngine(options);
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        ScriptDatum Execute(string name) => TestWorkspace.Execute(domain, name);
        var keys = new object[] { "x", "y", "z" };
        ScriptAssert.Equal(new object[] { 5, 10, 1, 5, 5, 7, 7, 4, 9, keys, keys, """{"x":7,"y":4,"z":9}""" },
            Execute("members"));
        ScriptAssert.Equal(new object[] { 0, 10086, 10086 }, Execute("numberField"));
        ScriptAssert.Equal(new object[] { 7, int.MaxValue, int.MinValue, 1, 3, 3 }, Execute("integers"));
        ScriptAssert.Equal(new object[] { 10, 3, 4, 0, 2 }, Execute("frozen"));
        foreach (var method in new[] { "literal", "assertedLiteral", "literalArgument" })
        {
            var error = Assert.Throws<AuroraRuntimeException>(() => Execute(method));
            Assert.Contains("Vec2", error.Message);
        }
        ScriptAssert.Equal(new object[] { 1, 1 }, Execute("nullOrder"));
        foreach (var (method, key) in new[] { ("readNull", "x"), ("readIndex", "0") })
        {
            var error = Assert.Throws<AuroraRuntimeException>(() =>
                TestWorkspace.Execute(domain, method, arguments: [ScriptDatum.Null]));
            Assert.Contains($"reading '{key}'", error.Message);
        }
    }

    [Fact]
    public void CompilationsShareOnlySelectedExportMetadata()
    {
        var options = EngineOptions.Default.WithCompiler(c => c.AddNativeType<Vec2>().AddNativeType<IndexedBox>());
        var first = HostExportCatalog.ForCompilation(options);
        var second = HostExportCatalog.ForCompilation(options);
        Assert.NotSame(first, second);
        Assert.NotSame(first.ClrTypes, second.ClrTypes);
        Assert.True(first.TryGetNativeObject("Vec2", out var a));
        Assert.True(second.TryGetNativeObject("Vec2", out var b));
        Assert.Same(a, b);
        Assert.True(first.TryGetNativeObject("IndexedBox", out _));
        Assert.False(first.TryGetNativeObject("Stats", out _));
        var other = HostExportCatalog.ForCompilation(options.WithCompiler(c => c.WithNativeTypes(typeof(StatsSupport))));
        Assert.False(other.TryGetNativeObject("Vec2", out _));
        Assert.True(other.TryGetNativeObject("Stats", out _));
        Assert.False(HostExportCatalog.ForCompilation(EngineOptions.Default).TryGetNativeObject("Vec2", out _));
    }

    [Fact]
    public void FixedNativeKeysDoNotAllocateOnEachEnumeration()
    {
        var v = new Vec2(1, 2);
        static int Count(Vec2 value)
        {
            var iterator = value.GetEnumerator();
            var count = 0;
            while (iterator.NextValue(out _)) count++;
            return count;
        }
        Assert.Equal(2, Count(v));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var count = 0;
        for (var i = 0; i < 1000; i++) count += Count(v);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(2000, count);
        Assert.Equal(0, bytes);
        v.Define("z", ScriptDatum.True);
        Assert.Equal(3, Count(v));
    }

    [Fact]
    public void NativeFieldsCannotAlsoOccupyDynamicSlots()
    {
        var v = new Vec2(1, 2);
        Assert.Throws<AuroraRuntimeException>(() => v.Define("x", ScriptDatum.FromNumber(3)));
        Assert.Throws<AuroraRuntimeException>(() => v.Define("length", ScriptDatum.Null));
        Assert.Equal(1, v.X);
    }
}
