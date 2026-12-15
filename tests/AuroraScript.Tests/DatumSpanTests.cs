using AuroraScript.Runtime;
using AuroraScript.Runtime.Builtin;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class DatumSpanTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task MixedArgumentsAreBorrowedInOrderAndSpreadUsesTheAdapter(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var path = Path.Combine(workspace.Root, "span.dll");
        var engine = workspace.CreateEngine(mode, assemblyOut: path, output: output, nativeTypes: true);
        workspace.WriteSource("main.as", """
            @module(TEST);
            console.log(true, false, 1, 2, 3, null);
            export func forward(Number n, Boolean b, String s, x) {
                console.log(n, b, s, x, n, null);
            }
            export func nested() {
                var i = 0;
                var empty = console.log(i++, console.log(i++, i++), i++);
                console.log(1, 2, 3, 4, 5, 6, 7, 8);
                return empty == null;
            }
            export func large() {
                console.log(1, 2, 3, 4, 5, 6, 7, 8, 9);
                return Stats.spanCount(1, 2, 3, 4, 5, 6, 7, 8, 9);
            }
            func mayFail(i) {
                if (i == 1) throw "skip";
                return i;
            }
            export func retry() {
                var count = 0;
                for (var i = 0; i < 3; i++) {
                    try { count += Stats.spanCount(0, 1, 2, 3, mayFail(i), 5, 6, 7, 8); }
                    catch (error) { }
                }
                return count;
            }
            export func variadic() {
                var data = [9223372036854775807L, 18446744073709551615UL, {x:1}, null];
                console.log(data[0], data[1], data[2], data[3]);
                console.log(...data);
                return [Stats.spanCount(), Stats.spanCount(true, null), Stats.spanCount(...data)];
            }
            """);
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        TestWorkspace.Execute(domain, "forward", arguments: [
            ScriptDatum.FromNumber(42), ScriptDatum.True, ScriptDatum.FromString("s"), ScriptDatum.Null]);
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "forward",
            arguments: [ScriptDatum.False, ScriptDatum.True, ScriptDatum.Null, ScriptDatum.Null]));
        ScriptAssert.Equal(true, TestWorkspace.Execute(domain, "nested"));
        ScriptAssert.Equal(9, TestWorkspace.Execute(domain, "large"));
        ScriptAssert.Equal(18, TestWorkspace.Execute(domain, "retry"));
        ScriptAssert.Equal(new object[] { 0, 2, 4 }, TestWorkspace.Execute(domain, "variadic"));
        var lines = output.ToString().Split(Environment.NewLine);
        Assert.Equal(new[] {
            "True, False, 1, 2, 3, null", "42, True, s, null, 42, null", "1, 2", "0, null, 3",
            "1, 2, 3, 4, 5, 6, 7, 8", "1, 2, 3, 4, 5, 6, 7, 8, 9"
        }, lines.Take(6));
        Assert.Equal(9, lines.Length);
        Assert.StartsWith("9223372036854775807, 18446744073709551615, ", lines[6]);
        Assert.Equal(lines[6], lines[7]);
#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(path)).GetTypes().SelectMany(t => t.GetMethods()).ToArray();
        MethodInfo Method(string name) => methods.Single(m => m.Name == name);
        static bool SpanLog(MethodBase m) => m.DeclaringType == typeof(ConsoleSupport) &&
            m.Name == nameof(ConsoleSupport.LogCore) && m.GetParameters()[^1].ParameterType == typeof(ReadOnlySpan<ScriptDatum>);
        foreach (var name in new[] { "Initialize", "forward$typed", "nested$typed" })
        {
            var calls = IlReader.GetCalls(Method(name), op => Assert.False(op == OpCodes.Newarr || op == OpCodes.Box));
            Assert.Equal(name == "nested$typed" ? 3 : 1, calls.Count(SpanLog));
            Assert.DoesNotContain(calls, m => m.Name.StartsWith("InvokeProperty", StringComparison.Ordinal) ||
                m.Name is "RentArguments" or "PrepareArguments" or "GetGlobal");
            if (name == "forward$typed")
            {
                Assert.Contains(calls, m => m.Name == "CheckNumber");
                Assert.DoesNotContain(calls, m => m.Name is "CheckNumberValue" or "FromNumber" or "FromBoolean" or "FromNullableString");
            }
        }
        var retry = IlReader.GetCalls(Method("retry$typed"));
        Assert.Contains(retry, m => m.Name == "PrepareArguments");
        Assert.Contains(retry, m => m.Name == "ReturnArguments");
        var large = IlReader.GetCalls(Method("large$typed"));
        Assert.Contains(large, SpanLog);
        Assert.Contains(large, m => m.Name == "SpanCountCore");
        Assert.Contains(large, m => m.Name == "ReturnArguments");
        Assert.DoesNotContain(large, m => m.Name.StartsWith("InvokeProperty", StringComparison.Ordinal));
        Assert.Contains(IlReader.GetCalls(Method("variadic$typed")), m => m.Name.StartsWith("InvokeProperty", StringComparison.Ordinal));
#endif
    }
}
