using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ModuleLookupTests
{
    [Fact]
    public void LookupTracksCurrentSlotsAndVisibility()
    {
        using var workspace = new TestWorkspace();
        using var domain = workspace.CreateEngine().CreateEmptyDomain(null);
        var global = domain.Global;
        var first = global.EnsureModule("FIRST", new ScriptSourceReference(workspace.Root, "first.as"));
        var second = global.EnsureModule("SECOND", new ScriptSourceReference(workspace.Root, "second.as"));
        var third = global.EnsureModule("THIRD", new ScriptSourceReference(workspace.Root, "third.as"));
        var path = second.Source.FullPath;
        Assert.Same(second, domain.GetModule("SECOND"));
        Assert.True(global.Modules.DeletePropertyValue(first.Source.FullPath));
        Assert.Same(second, domain.GetModule("SECOND"));
        Assert.Same(third, domain.GetModule("THIRD"));
        Assert.Same(second, domain.GetModule("SECOND"));

        var replacement = new ScriptModule("SECOND", second.Source);
        global.Modules.Define(path, replacement);
        Assert.Same(replacement, domain.GetModule("SECOND"));
        global.Modules.Define(path, replacement, enumerable: false);
        Assert.Same(ScriptObject.Null, domain.GetModule("SECOND"));
        Assert.Same(replacement, global.GetModuleByPath(path));

        var reads = 0;
        global.Modules.Define(path, ScriptDatum.FromBondingGetter((ScriptObject _, ref ScriptDatum value) =>
            value = ScriptDatum.FromObject(++reads == 1 ? second : replacement)));
        Assert.Same(second, domain.GetModule("SECOND"));
        Assert.Same(replacement, domain.GetModule("SECOND"));
        Assert.Equal(2, reads);
        Assert.True(global.Modules.DeletePropertyValue(path));
        Assert.Same(ScriptObject.Null, domain.GetModule("SECOND"));
        Assert.Null(global.GetModuleByPath(path));
        Assert.Same(third, domain.GetModule("THIRD"));
    }

    [Fact]
    public void RegistryGetterCanReplaceALaterModuleDuringLookup()
    {
        using var workspace = new TestWorkspace();
        using var domain = workspace.CreateEngine().CreateEmptyDomain(null);
        var global = domain.Global;
        var first = global.EnsureModule("FIRST", new ScriptSourceReference(workspace.Root, "first.as"));
        var next = global.EnsureModule("NEXT", new ScriptSourceReference(workspace.Root, "next.as"));
        var replacement = new ScriptModule("NEXT", next.Source);
        var reads = 0;
        var symbol = new ScriptMethodSymbol("NEXT", "value");
        next.DefineExport("value", ScriptDatum.FromFunction(new ClosureFunction(
            domain, next, _ => ScriptDatum.FromNumber(1), [])), true, false, false);
        replacement.DefineExport("value", ScriptDatum.FromFunction(new ClosureFunction(
            domain, replacement, _ => ScriptDatum.FromNumber(2), [])), true, false, false);
        // Warm the later position before installing a getter on the earlier entry.
        Assert.Same(next, domain.GetModule("NEXT"));
        ScriptAssert.Equal(1, domain.Execute(symbol));
        var bound = domain.BindMethod(symbol);
        global.Modules.Define(next.Source.FullPath, replacement);
        ScriptAssert.Equal(2, bound.Invoke());
        global.Modules.Define(next.Source.FullPath, next);
        ScriptAssert.Equal(1, bound.Invoke());
        global.Modules.Define(first.Source.FullPath, ScriptDatum.FromBondingGetter(
            (ScriptObject _, ref ScriptDatum value) =>
            {
                global.Modules.Define(next.Source.FullPath, ++reads == 1 ? replacement : next);
                value = ScriptDatum.Null;
            }));
        Assert.Same(replacement, domain.GetModule("NEXT"));
        Assert.Same(next, domain.GetModule("NEXT"));
        Assert.Equal(2, reads);
        reads = 0;
        ScriptAssert.Equal(2, domain.Execute(symbol));
        ScriptAssert.Equal(1, domain.Execute(symbol));
        Assert.Equal(2, reads);
        reads = 0;
        var deferred = domain.BindMethod(symbol);
        Assert.Equal(0, reads);
        ScriptAssert.Equal(2, bound.Invoke());
        ScriptAssert.Equal(1, deferred.Invoke());
        Assert.Equal(2, reads);
    }

    [Fact]
    public void RegistrationUsesOneIdentityPerPathAndChecksExplicitNames()
    {
        using var workspace = new TestWorkspace();
        using var domain = workspace.CreateEngine().CreateEmptyDomain(null);
        var global = domain.Global;
        var source = new ScriptSourceReference(workspace.Root, "Mixed.as");
        var other = new ScriptSourceReference(workspace.Root, "other.as");
        var module = new ScriptModule("TEST", source);
        global.RegisterModule(17, module);
        Assert.Same(module, global.EnsureModule(null, source));
        Assert.Same(module, global.EnsureModule("TEST", source));
        global.RegisterModule(19, new ScriptModule("TEST", source));
        Assert.Equal(source.FullPath, global.sourcePathHash[19].Source.FullPath);
        Assert.Same(module, domain.GetModule("TEST"));
        Assert.Same(ScriptObject.Null, domain.GetModule("test"));
        Assert.Same(ScriptObject.Null, domain.GetModule(source.FullPath));
        Assert.Same(OperatingSystem.IsWindows() ? module : null, global.GetModuleByPath(source.FullPath.ToUpperInvariant()));
        Assert.Throws<AuroraRuntimeException>(() => global.EnsureModule("CHANGE", source));
        Assert.Throws<AuroraRuntimeException>(() => global.RegisterModule(21, new ScriptModule("TEST", other)));
        Assert.Null(global.GetModuleByPath(other.FullPath));
        Assert.False(global.sourcePathHash.ContainsKey(21));
        Assert.Same(module, domain.GetModule("TEST"));
    }

    [Fact]
    public async Task RepeatedCallsResolvePatchedExportsInTheCorrectDomain()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func value() { return 1; }
            export func read() { return global.getModule("TEST").value(); }
            """, enableHotReload: true);
        using var scope = domain;
        using var other = engine.CreateDomain();
        var old = domain.GetMethod("TEST", "value");
        ScriptAssert.Equal(1, domain.Execute("TEST", "read"));
        var path = Path.Combine(workspace.Root, "main.as");
        domain.IncrementalPatch(path, "@module(TEST); export func value() { return 2; }");
        Assert.NotSame(old, domain.GetMethod("TEST", "value"));
        ScriptAssert.Equal(2, domain.Execute("TEST", "read"));
        domain.ReplacePatch(path, "@module(TEST); export func value() { return 3; }");
        ScriptAssert.Equal(3, domain.Execute("TEST", "value"));
        ScriptAssert.Equal(1, other.Execute("TEST", "value"));
        Assert.NotSame(domain.GetModule("TEST"), other.GetModule("TEST"));
    }

    [Fact]
    public async Task WarmLookupsAndDatumCallsDoNotAllocate()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func empty(int32 count = 1) { }
            """);
        using var scope = domain;
        var global = domain.Global;
        for (int i = 0; i < 32; i++)
            global.EnsureModule("M" + i, new ScriptSourceReference(workspace.Root, $"m{i}.as"));
        var last = (ScriptModule)domain.GetModule("M31");
        var path = last.Source.FullPath;
        var alternate = path.ToUpperInvariant();
        var expected = OperatingSystem.IsWindows() ? last : null;
        ScriptDatum[] args = [ScriptDatum.FromNumber(1)];
        bool Lookup()
        {
            if (domain.GetMethod("TEST", "empty") == null ||
                domain.GetModule("M31") != last || domain.GetModule("M31") != last ||
                domain.GetModule("MISSING") != ScriptObject.Null ||
                global.GetModuleByPath(path) != last || global.GetModuleByPath(alternate) != expected ||
                global.GetModuleByPath("missing.as") != null) return false;
            domain.Execute("TEST", "empty", args);
            return true;
        }

        for (int i = 0; i < 64; i++) Assert.True(Lookup());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var success = true;
        for (int i = 0; i < 1000; i++) success &= Lookup();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(success);
        Assert.Equal(0, bytes);
    }
}
