using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Host;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class GlobalTypeBindingTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CompiledAndDynamicCallsObserveTheSameType(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func direct() { Array = {}; }
            export func member() { global.Array = { withCapacity: n => [1,2,3] }; }
            export func copy() { Object.assign(global, { Array: 42 }); }
            export func remove() { delete global.Array; }
            export func replaceFactory() { global.Array.withCapacity = n => [1]; }
            export func writeKey(key) { var g = global; g[key] = {}; }
            export func deleteKey(key) { delete global[key]; }
            export func read() {
                var alias = Array;
                return [Array.withCapacity(4).length, alias.withCapacity(4).length,
                        global.Array.withCapacity(4).length];
            }
            export func local() {
                var Array = { withCapacity: n => [1,2] };
                global.service = null;
                global.service = Array;
                var value = global.service.withCapacity(4);
                value.push(3);
                delete global.service;
                return value.length;
            }
            """, mode, nativeTypes: true);
        using var scope = domain;

        foreach (var method in new[] { "direct", "member", "copy", "remove" })
            AssertProtected("Array", () => TestWorkspace.Execute(domain, method));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "replaceFactory"));
        foreach (var key in new[] { "Array", "Int32Array", "Object", "Proxy", "Number", "String", "Math", "console", "Vec2" })
        {
            var original = engine.Global.GetPropertyValue(key);
            Assert.IsAssignableFrom<ScriptType>(original);
            foreach (var method in new[] { "writeKey", "deleteKey" })
                AssertProtected(key, () => TestWorkspace.Execute(domain, method, arguments: [ScriptDatum.FromString(key)]));
            Assert.False(domain.Global.HasOwnProperty(key));
            Assert.Same(original, domain.Global.GetPropertyValue(key));
        }
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "local"));
        Assert.False(domain.Global.HasOwnProperty("service"));
        ScriptAssert.Equal(new object[] { 0, 0, 0 }, TestWorkspace.Execute(domain, "read"));
    }

    [Fact]
    public void HostWritesRespectTypeBindingsIncludingForcedCopiesAndClrAliases()
    {
        using var workspace = new TestWorkspace();
        var engine = workspace.CreateEngine(configureRuntime: r => r.RegisterCLRType<ClrDirectCompilationTests.Host>("Host"));
        var env = engine.NewEnvironment();
        foreach (var global in new[] { engine.Global, env })
        foreach (var key in new[] { "Array", "Host" })
        {
            ScriptObject target = global;
            var source = new ScriptObject();
            source.Define(key, ScriptDatum.Null);
            AssertProtected(key, () => global.Define(key, (object)42));
            AssertProtected(key, () => global.SetPropertyValue(key, 42));
            AssertProtected(key, () => target.Define(key, source));
            AssertProtected(key, () => target.Define(key, ScriptDatum.Null));
            AssertProtected(key, () => target.SetPropertyValue(key, source));
            AssertProtected(key, () => target.CopyPropertysFrom(source, force: true));
            AssertProtected(key, () => target.CopyEnumerablePropertysFrom(source, force: true));
            AssertProtected(key, () => target.DeletePropertyValue(key));
        }
        Assert.Same(ScriptArray.Type, env.GetPropertyValue("Array"));
    }

    [Fact]
    public void RuntimeRegistrationsAndOrdinaryObjectsRespectTheirOwnWritePolicy()
    {
        using var workspace = new TestWorkspace();
        var engine = workspace.CreateEngine();
        var env = engine.NewEnvironment();
        Vec2.Register(env);
        AssertProtected("Vec2", () => env.SetPropertyValue("Vec2", 42));
        var other = engine.NewEnvironment();
        Vec2.Register(other, writeable: true);
        var replacement = new ScriptObject();
        other.SetPropertyValue("Vec2", replacement);
        Assert.Same(replacement, other.GetPropertyValue("Vec2"));
        Assert.Same(Vec2.Type, env.GetPropertyValue("Vec2"));

        var child = new ScriptObject(engine.Global);
        child.SetPropertyValue("Array", replacement);
        Assert.Same(replacement, child.GetPropertyValue("Array"));
        Assert.Same(ScriptArray.Type, engine.Global.GetPropertyValue("Array"));
    }

    [Fact]
    public async Task DomainsRequireAnEnvironmentFromTheCompilingEngine()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("@module(TEST);", nativeTypes: true);
        using var scope = domain;
        Assert.Throws<ArgumentException>(() => engine.CreateDomain(engine.Global));
        Assert.Throws<ArgumentException>(() => engine.CreateDomain(workspace.CreateEngine().NewEnvironment()));
        using var other = engine.CreateDomain(engine.NewEnvironment());
        Assert.Same(Vec2.Type, other.Global.GetPropertyValue("Vec2"));
    }

    [Fact]
    public void CompiledBlocksCannotUseAnotherEnginesTypeBindings()
    {
        using var workspace = new TestWorkspace();
        var engine = workspace.CreateEngine(nativeTypes: true);
        using var block = engine.CompileBlock("return new Vec2(2,3).x;");
        using var own = engine.CreateEmptyDomain(null);
        using var foreign = workspace.CreateEngine().CreateEmptyDomain(null);
        ScriptAssert.Equal(2, block.Invoke(own));
        Assert.Throws<AuroraException>(() => block.Invoke(foreign));
        Assert.Throws<AuroraException>(() => block.Invoke(foreign, Array.Empty<ScriptObject>()));
        Assert.Throws<AuroraException>(() => block.Invoke(new ScriptContext(foreign), ReadOnlySpan<ScriptDatum>.Empty));
    }

    [Fact]
    public async Task PatchesCanChangeArrayUsageButCannotReplaceGlobalTypes()
    {
        using var workspace = new TestWorkspace();
        const string numeric = """
            @module(TEST);
            export func run() {
                var a = Array.withCapacity(3);
                for (var i = 0; i < 3; i++) a.push(i);
                var sum = 0;
                for (var j = 0; j < a.length; j++) sum += a[j];
                return sum;
            }
            """;
        var (engine, domain) = await workspace.CompileModuleAsync(numeric, enableHotReload: true);
        using var scope = domain;
        using var other = engine.CreateDomain();
        void Patch(string source, HotPatchType mode) => domain.DynamicPatch(workspace.MemorySource("main.as", source), mode);

        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "run"));
        AssertProtected("Array", () => Patch("@module(TEST); global.Array = {};", HotPatchType.Incremental));
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "run"));
        Patch("""
            @module(TEST);
            export func run() {
                var a = Array.withCapacity(3);
                var b = a;
                b.push("changed");
                return a[0];
            }
            """, HotPatchType.Incremental);
        ScriptAssert.Equal("changed", TestWorkspace.Execute(domain, "run"));
        ScriptAssert.Equal(3, TestWorkspace.Execute(other, "run"));
        Patch(numeric, HotPatchType.Replace);
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "run"));
    }

    private static void AssertProtected(string key, Action write)
    {
        var error = Assert.Throws<AuroraRuntimeException>(write);
        Assert.Contains($"'{key}'", error.Message, StringComparison.Ordinal);
    }
}
