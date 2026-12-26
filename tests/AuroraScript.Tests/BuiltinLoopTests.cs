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

public sealed class BuiltinLoopTests
{
    [Fact]
    public async Task TypedGlobalReadIsCheckedBeforeEvaluatingConstructorArguments()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("global.as", "@global(); declare var String StringBuffer;");
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func read() { return new StringBuffer("abc"); }
            """);
        using var scope = domain;
        var error = Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "read"));
        Assert.Contains("expected String", error.Message);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DirectConstructionRequiresAnExactUnshadowedBuiltin(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func text() {
                var b = new StringBuffer("xy");
                b.append('z');
                return b.stringAndRelease();
            }
            export func empty() { return new StringBuffer(); }
            export func map() { return new HashMap(7); }
            export func shadow(StringBuffer) { return new StringBuffer("x"); }
            export func alias(type) { return new type("y"); }
            export func nullable(String s) { return new StringBuffer(s).stringAndRelease(); }
            export func convert(v) { return new StringBuffer(v).stringAndRelease(); }
            export func spread() { return new StringBuffer(...["uv"]).stringAndRelease(); }
            export func extra() {
                var i = 0;
                var b = new StringBuffer("a", ++i);
                return [b.stringAndRelease(), i];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal("xyz", domain.Execute("TEST", "text"));
        Assert.IsType<StringBuffer>(domain.Execute("TEST", "empty").Object);
        Assert.IsType<ScriptHashMap>(domain.Execute("TEST", "map").Object);
        foreach (var name in new[] { "shadow", "alias" })
            Assert.IsType<ScriptHashMap>(domain.Execute("TEST", name, ScriptDatum.FromObject(ScriptHashMap.Type)).Object);
        ScriptAssert.Equal("null", domain.Execute("TEST", "nullable", ScriptDatum.Null));
        ScriptAssert.Equal("false", domain.Execute("TEST", "convert", ScriptDatum.FromBoolean(false)));
        ScriptAssert.Equal("uv", domain.Execute("TEST", "spread"));
        ScriptAssert.Equal(new object[] { "a", 1 }, domain.Execute("TEST", "extra"));
        foreach (var name in new[] { "StringBuffer", "HashMap" })
            Assert.Throws<AuroraRuntimeException>(() => engine.CreateDomain(g => g.Define(name, 42)));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = LoadMethods(workspace);
            foreach (var name in new[] { "text", "empty", "map" })
            {
                var calls = IlReader.GetCalls(methods.Single(m => m.Name == name + "$typed"));
                Assert.Contains(calls, m => m.IsConstructor && m.DeclaringType ==
                    (name == "map" ? typeof(ScriptHashMap) : typeof(StringBuffer)));
                Assert.DoesNotContain(calls, m => m.Name is "New0" or "New1" or "CheckNativeReceiver");
            }
            foreach (var name in new[] { "shadow", "alias", "nullable", "convert", "spread", "extra" })
                Assert.DoesNotContain(IlReader.GetCalls(methods.Single(m => m.Name == name + "$typed")),
                    m => m.IsConstructor && m.DeclaringType == typeof(StringBuffer));
            var dynamicCalls = IlReader.GetCalls(methods.Single(m => m.Name == "convert$typed"));
            Assert.Single(dynamicCalls, m => m.Name == "New1");
            Assert.DoesNotContain(dynamicCalls, m => m.Name == "GetGlobal");
        }
#endif
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RepeatedCallsRespectLoopBoundsAndSideEffects(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func runs(Number start, Number limit) {
                var b = new StringBuffer(">");
                var i = start;
                for (; i <= limit; ++i) { b.append("中"); }
                var stop = limit + 4;
                while (i < stop) { b.append("."); i++; }
                return [b.stringAndRelease(), i];
            }
            export func emit(StringBuffer b, int32 n) {
                for (var p = 0; p < n; p++) b.append("a");
            }
            export func overflow(StringBuffer b, int32 i, int32 n) {
                while (i <= n) {
                    b.append("x");
                    i++;
                }
            }
            export func wide(Number first, Number last) {
                var b = new StringBuffer();
                for (var x = first; x < last; ++x) b.append("v");
                return [b.stringAndRelease(), x];
            }
            export func exact(float64 i, float64 n) {
                var b = new StringBuffer();
                while (i < n) { b.append("y"); ++i; }
                return [b.stringAndRelease(), i];
            }
            export func changing() {
                var b = new StringBuffer();
                for (var i = 0; i < 5; i++) {
                    if (i == 2) continue;
                    b.append("z");
                }
                for (var k = 0; k < 3; k++) b.append("xy");
                var n = 4;
                for (var j = 0; j < n--; j++) b.append("q");
                return [b.stringAndRelease(), n];
            }
            """, mode);
        using var scope = domain;
        foreach (var (start, end) in new[] { (0d, 0d), (1d, -15d), (-3d, 5d), (0.5, 3.7),
            (1d, double.NaN), (2147483646d, 2147483648d), (1d, 10000d) })
        {
            var i = start;
            var text = new System.Text.StringBuilder(">");
            for (; i <= end; i++) text.Append('中');
            while (i < end + 4) { text.Append('.'); i++; }
            ScriptAssert.Equal(new object[] { text.ToString(), i },
                domain.Execute("TEST", "runs", ScriptDatum.FromNumber(start), ScriptDatum.FromNumber(end)));
        }
        domain.Execute("TEST", "emit", ScriptDatum.Null, ScriptDatum.FromInt32(0));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "emit", ScriptDatum.Null, ScriptDatum.FromInt32(1)));
        var buffer = new StringBuffer();
        var error = Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "overflow",
            ScriptDatum.FromObject(buffer), ScriptDatum.FromInt32(int.MaxValue - 2), ScriptDatum.FromInt32(int.MaxValue)));
        Assert.Equal("xxx", buffer.ToString());
        Assert.Contains(error.StackTrace, frame => frame.Method == "overflow" && frame.Line == 16);
        const long first = 9007199254740992;
        var wide = (ScriptArray)domain.Execute("TEST", "wide",
            ScriptDatum.FromInt64(first), ScriptDatum.FromInt64(first + 3)).Object;
        Assert.Equal("vvv", wide[0].StringText);
        Assert.Equal(ValueKind.Int64, wide[1].Kind);
        Assert.Equal(first + 3, wide[1].Int64);
        ScriptAssert.Equal(new object[] { "yyy", 5.5 }, domain.Execute("TEST", "exact",
            ScriptDatum.FromNumber(2.5), ScriptDatum.FromNumber(5)));
        ScriptAssert.Equal(new object[] { "zzzzxyxyxyqq", 1 }, domain.Execute("TEST", "changing"));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var calls = IlReader.GetCalls(LoadMethods(workspace).Single(m => m.Name == "runs$typed"));
            Assert.Equal(2, calls.Count(m => m.DeclaringType == typeof(StringBuffer) &&
                m.Name == nameof(StringBuffer.AppendCore) && m.GetParameters() is [{ ParameterType: var c }] &&
                c == typeof(string)));
            Assert.DoesNotContain(calls, m => m.Name is "CheckNativeReceiver" or "New1");
        }
#endif
    }

#if NET9_0_OR_GREATER
    private static MethodInfo[] LoadMethods(TestWorkspace workspace) =>
        Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(type => type.GetMethods()).ToArray();
#endif
}
