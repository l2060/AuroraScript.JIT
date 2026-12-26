using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Host;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ReceiverNullabilityTests
{
    private const string Source = """
        @module(TEST);
        export func build() {
            var map = new HashMap();
            map.set(1, true);
            map.set("AAA", "AAA");
            const copy = map;
            copy.set(3, 4);
            return [map.size, copy.get(3), copy != null];
        }
        export func adapted(capacity) {
            var map = new HashMap(capacity);
            map.set(1, true);
            map.set("AAA", "AAA");
            const copy = map;
            copy.set(3, 4);
            return [map.size, copy.get(3), copy != null];
        }
        export func write() {
            var Vec2 p = new Vec2(3,4);
            p.x = 4;
            p.y++;
            p.value = 6;
            var b = new IndexedBox();
            b[0] = 2;
            b[0]++;
            return [p.x,p.y,p.value,b[0]];
        }
        export func use(Vec2 p) { return p.length() + p.x + p.y; }
        export func guarded(Vec2 p) {
            if (null == p) return -1;
            return p.x + p.y;
        }
        export func choose(Boolean test) {
            var Vec2 p = null;
            if (test) p = new Vec2(1,2);
            else p = new Vec2(3,4);
            return p.length();
        }
        export func nullable(Boolean test) {
            var Vec2 p = new Vec2(1,2);
            if (test) p = null;
            return p.x;
        }
        export func shortCircuit(Vec2 p) {
            if (p != null && p.length() > 0) return 1;
            return p.x;
        }
        export func skipped(Vec2 p) {
            var value = false && p.length() > 0;
            return p.x;
        }
        export func afterLoop(Vec2 p, Boolean enter) {
            while (enter) { p.length(); break; }
            return p.x;
        }
        export func nextIteration() {
            var Vec2 p = new Vec2(1,2);
            for (var i=0; i<2; i++) { p.length(); p = null; }
        }
        export func recovered(Vec2 p) {
            try { p.length(); } finally {}
            return p.x;
        }
        export func caught(Vec2 p) {
            try { p.length(); } catch {}
            return p.x;
        }
        export func captured() {
            var Vec2 p = new Vec2(0,1);
            func clear() { p = null; }
            clear();
            return p.x;
        }
        export func changed(HashMap m) {
            m.set(1, m = null);
            return m.size;
        }
        export func side(HashMap m) {
            var n = 0;
            try { m.set(++n,++n); } catch (e) { return [n,e.message]; }
            return [n,"ok"];
        }
        export func update(IndexedBox b) { b[0] = 3; b[0]++; return b[0]; }
        export func change(Vec2 p) { p.x = 2; p.y = 3; return p.x+p.y; }
        export func rewrite(Vec2 p) {
            if (p != null && (p = null) == null) return p.x;
            return 0;
        }
        export func fieldAlias(Vec2 p) {
            var Vec2 a = p;
            if (a == null) return -1;
            var Vec2 b = a;
            a = null;
            return b.y;
        }
        export func badWrite(Vec2 p) { p.x = 7; }
        export func badIndex(IndexedBox b) { b[0] = 7; }
        """;

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task OnlyDominatingNonNullFactsRemoveGuards(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("main.as", Source);
        var file = Path.Combine(workspace.Root, "receivers.dll");
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = mode;
            c.SourceResolver = ScriptSources.FileSystem(workspace.Root);
            c.WithNativeTypes(typeof(Vec2), typeof(IndexedBox));
        }).WithOutput(o => o.AssemblyFile = file));
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        ScriptDatum Run(string name, params ScriptDatum[] args) => TestWorkspace.Execute(domain, name, arguments: args);
        void ExpectNull(string name, string member, params ScriptDatum[] args)
        {
            var error = Assert.Throws<AuroraRuntimeException>(() => Run(name, args));
            Assert.Contains("reading '" + member + "'", error.Message);
        }

        ScriptAssert.Equal(new object[] { 3, 4, true }, Run("build"));
        ScriptAssert.Equal(new object[] { 3, 4, true }, Run("adapted", ScriptDatum.FromNumber(4)));
        ScriptAssert.Equal(new object[] { 4, 5, 6, 3 }, Run("write"));
        var point = ScriptDatum.FromObject(new Vec2(3,4));
        ScriptAssert.Equal(12, Run("use", point));
        ScriptAssert.Equal(7, Run("guarded", point));
        ScriptAssert.Equal(-1, Run("guarded", ScriptDatum.Null));
        ScriptAssert.Equal(5, Run("choose", ScriptDatum.False));
        ScriptAssert.Equal(1, Run("nullable", ScriptDatum.False));
        ScriptAssert.Equal(1, Run("shortCircuit", point));
        ExpectNull("use", "length", ScriptDatum.Null);
        ExpectNull("nullable", "x", ScriptDatum.True);
        ExpectNull("afterLoop", "x", ScriptDatum.Null, ScriptDatum.False);
        ExpectNull("nextIteration", "length");
        ExpectNull("changed", "size", ScriptDatum.FromObject(new ScriptHashMap()));
        ScriptAssert.Equal(4, Run("update", ScriptDatum.FromObject(new IndexedBox())));
        ScriptAssert.Equal(4, Run("fieldAlias", point));
        ExpectNull("rewrite", "x", point);
        ScriptAssert.Equal(5, Run("change", point));
        ExpectNull("badWrite", "x", ScriptDatum.Null);
        ExpectNull("badIndex", "0", ScriptDatum.Null);
        foreach (var name in new[] { "shortCircuit", "skipped", "recovered", "caught", "captured" })
            ExpectNull(name, "x", ScriptDatum.Null);
        var side = Assert.IsType<ScriptArray>(Run("side", ScriptDatum.Null).Object);
        ScriptAssert.Equal(2, side.GetElement(0));
        Assert.Contains("reading 'set'", side.GetElement(1).StringText);

#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(file)).GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        MethodBase[] Calls(string name) => IlReader.GetCalls(methods.Single(m => m.Name == name + "$typed")).ToArray();
        foreach (var name in new[] { "write", "guarded", "choose", "fieldAlias" })
            Assert.DoesNotContain(Calls(name), m => m.Name is "CheckNativeReceiver" or "CheckNativeWrite" or "CheckNativeIndex");
        var build = Calls("build");
        Assert.Equal(3, build.Count(m => m.Name == "Put"));
        Assert.Single(build, m => m.IsConstructor && m.DeclaringType == typeof(ScriptHashMap));
        Assert.DoesNotContain(build, m => m.Name == "CheckNativeReceiver");
        Assert.DoesNotContain(build, m => m.Name is "NotEqual" or "NotEqualBoolean");
        // With a dynamic argument the adapter still needs the first guard.
        var adapted = Calls("adapted");
        Assert.Equal(3, adapted.Count(m => m.Name == "Put"));
        Assert.Single(adapted, m => m.Name == "New1");
        Assert.Single(adapted, m => m.Name == "CheckNativeReceiver");
        Assert.DoesNotContain(adapted, m => m.Name is "NotEqual" or "NotEqualBoolean");
        Assert.Single(Calls("change"), m => m.Name == "CheckNativeWrite");
        Assert.Single(Calls("change"), m => m.Name == "EnsureWritable");
        Assert.Single(Calls("update"), m => m.Name == "CheckNativeIndex");
        Assert.Single(Calls("update"), m => m.Name == "EnsureWritable");
        Assert.Equal(5, Calls("write").Count(m => m.Name == "EnsureWritable"));
        foreach (var name in new[] { "use", "shortCircuit", "nullable", "side" })
            Assert.Single(Calls(name), m => m.Name == "CheckNativeReceiver");
#endif
    }
}
