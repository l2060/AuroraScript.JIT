using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class VariableContractTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ImportedAndComputedWritesRespectTheSameContract(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("rates.as", """
            @module(RATES);
            type Point { Number x; }
            export var Number rate = 1.5;
            export var Point point = new Point { x: 2 };
            export func read() { return rate + point.x; }
            """);
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import rates from './rates';
            export func run(key) {
                var failures = 0;
                rates.rate = 3.5;
                try { rates[key] = '2'; } catch { failures++; }
                try { rates.point = { x: 'bad' }; } catch { failures++; }
                return [failures, rates.read()];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 2, 5.5 }, TestWorkspace.Execute(domain, "run",
            arguments: [ScriptDatum.FromString("rate")]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task TypedLocalsPreserveExactValuesAndNullableReferences(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const int64 unit = 1;
            export func run(value) {
                var int64 start = 2;
                var captured = () => start + unit;
                var String name = null;
                var Array a = null;
                a = [value];
                var Int32Array packed = new Int32Array(1);
                packed[0] = 5;
                var int64 n = 9007199254740993L;
                n += 1L;
                var Number x = value;
                x += 1;
                var Number y = x;
                y = 1.5;
                return [name, a[0], packed[0], n == 9007199254740994L, x, y, captured() == 3L];
            }
            """, mode, enableModuleConstInlining: true);
        using var scope = domain;
        ScriptAssert.Equal(new object?[] { null, 2.25, 5, true, 3.25, 1.5, true },
            TestWorkspace.Execute(domain, "run", arguments: [2.25]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task TypedModuleAndLocalBindingsCheckEveryWrite(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var Number rate = 1.5;
            const Number scale = 2;
            var weak = 1;
            export func price(Number n) { return rate * n; }
            export func increase(Number n) { return rate += n; }
            export func setRate(value) { return rate = value; }
            export func run(value) {
                var Number x = rate;
                var Number total = 0;
                for (var int32 i = 0; i < 3; i++) total += x;
                var failures = 0;
                try { x = value; } catch { failures++; }
                try { rate += value; } catch { failures++; }
                try { var Number y = value; } catch { failures++; }
                weak = value;
                rate++;
                return [failures, x, rate, weak + 1, scale * total];
            }
            """, mode, enableModuleConstInlining: true);
        using var scope = domain;
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "price", arguments: [2]));
        ScriptAssert.Equal(1.75, TestWorkspace.Execute(domain, "increase", arguments: [0.25]));
        ScriptAssert.Equal(2.25, TestWorkspace.Execute(domain, "setRate", arguments: [2.25]));
        Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "setRate", arguments: [ScriptDatum.Null]));
        ScriptAssert.Equal(new object[] { 3, 2.25, 3.25, "a1", 13.5 },
            TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromString("a")]));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            var calls = StringOptimizationTests.GetCalls(methods.Single(m => m.Name == "increase$typed"));
            Assert.DoesNotContain(calls, m => m.DeclaringType == typeof(ValueOps) && m.Name == nameof(ValueOps.Add));
            Assert.Single(calls, m => m.DeclaringType == typeof(ScopeOps) && m.Name == nameof(ScopeOps.GetModule));
            Assert.Single(calls, m => m.DeclaringType == typeof(ScopeOps) && m.Name == nameof(ScopeOps.SetModule));
        }
#endif
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CapturesLoopsAndOverflowPreserveOldValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(value) {
                var Number n = 2;
                func set(v) { n = v; }
                set(3.5);
                var int32 limit = 2147483647;
                var Array items = [1, 2, value];
                var Number sum = 0;
                var failures = 0;
                try { set(value); } catch { failures++; }
                try { limit++; } catch { failures++; }
                try { for (var Number x in items) sum += x; } catch { failures++; }
                return [failures, n, limit, sum];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 3, 3.5, int.MaxValue, 3 },
            TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromString("2")]));
    }

    [Theory]
    [InlineData("var Number bad = '2';")]
    [InlineData("const Number bad = '2';")]
    [InlineData("var Unknown bad = 1;")]
    [InlineData("var void bad = 1;")]
    [InlineData("var Number bad;")]
    [InlineData("func bad() { var int32 x = 1; x = 1.5; }")]
    [InlineData("var Number x = 1; func bad() { x = '2'; }")]
    public async Task InvalidContractsAreRejected(string source)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); " + source, enableModuleConstInlining: true));
    }
}
