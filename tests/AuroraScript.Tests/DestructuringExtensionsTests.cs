using AuroraScript.Tests.Infrastructure;
#if NET9_0_OR_GREATER
using AuroraScript.Runtime;
using System.IO;
using System.Linq;
using System.Reflection;
#endif
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class DestructuringExtensionsTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DeclarationsAndAssignmentsShareTheSamePatterns(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export const [, first, ...middle, , last] = [1, 2, 3, 4, 5, 6];
            var {value: initial, ...other} = {value: 40, n: 7};
            [initial] = [initial + 2];
            export func run() {
                var [a,,b] = [1, 2, 3];
                [a, b] = [b, a];
                const {source: alias} = {source: 9};
                var tail;
                var data = {x: 10, y: 11, z: 12};
                ({x: initial, y: tail, ...other} = data);
                other.z++;
                return [first, middle.join(','), last, a, b, alias,
                    initial, tail, other.z, data.z, 'x' in other, 'y' in other];
            }
            export func before() { return [initial, other.n, 'value' in other]; }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 42, 7, false }, TestWorkspace.Execute(domain, "before"));
        ScriptAssert.Equal(new object[] { 2, "3,4", 6, 3, 1, 9, 10, 11, 13, 12, false, false },
            TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task LocalArrayAssignmentsKeepSimultaneousReadsAndOrderedWrites(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export native func rotate(int32 first, int32 second, int32 third) float64 {
                var int32 a = first, int32 b = second, int32 c = third;
                [a, b, c] = [b, c, a];
                return a * 100 + b * 10 + c;
            }
            export func run() {
                var int32 a = 1, int32 b = 2, int32 c = 3;
                [a, b, c] = [b, c, a];
                var rotation = a * 100 + b * 10 + c;
                [a, b] = [a + b, a - b];
                var arithmetic = a * 10 + b;
                [a, a] = [b, a];
                var finalWrite = a;
                [a,,b] = [c++, c++, c++, c++];
                var order = a * 100 + b * 10 + c;
                var saved = [a, b] = [b, a];
                a = 9;
                return [rotation, arithmetic, finalWrite, order, saved[0], saved[1], b, rotate(4, 5, 6)];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 231, 49, 5, 135, 3, 1, 1, 564 }, TestWorkspace.Execute(domain, "run"));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var method = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(t => t.GetMethods()).Single(m => m.Name == "rotate$native");
            Assert.DoesNotContain(method.GetMethodBody()!.LocalVariables, l => l.LocalType == typeof(ScriptDatum));
            Assert.DoesNotContain(IlReader.GetCalls(method),
                call => call.DeclaringType == typeof(TypeCheckOps) || call.DeclaringType == typeof(ScriptDatum));
        }
#endif
    }

    [Fact]
    public async Task ScalarAssignmentsPreserveRangesRoundingAndPartialWrites()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var int32 a = 1, int32 b = 2;
                var uint32 u = 9;
                [a, b] = [1 ?? 2, b > a ? 3 : 4];
                var choice = a * 10 + b;
                var failures = 0;
                try { [a, u] = [3, -0.0]; } catch { failures++; }
                var partial = a * 10 + u;
                try { [u, a] = [4294967296D, 42]; } catch { failures++; }
                var float32 rounded = 1;
                [rounded] = [16777217D];
                var Boolean t = true, Boolean f = false;
                [t, f] = [f, t];
                var int32 x = 0, int32 y = 2147483647;
                for (var i = 0; i < 1; i++) [x, y] = [y, x];
                return [choice, failures, partial, u, a, rounded, t, f, x + 1];
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 13, 2, 39, 9, 3, 16777216, false, true, 2147483648L },
            TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task LaterEvaluationFailurePrecedesChecksAndFailedWritesKeepEarlierStores()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var count = 0;
            func fail() { count++; throw 'source'; }
            export func run() {
                var int32 a = 2, int32 b = 3;
                try { [a, b] = [1.5, fail()]; } catch {}
                var before = a * 10 + b;
                try { [a, b] = [b, a + 2147483647]; } catch {}
                var after = a * 10 + b;
                var int8 small = 1;
                try { [b, small] = [8, 128]; } catch {}
                var int64 u = 9007199254740993L, int64 v = 9007199254740994L;
                [u, v] = [v, u];
                var String x = null, String y = 'ok';
                [x, y] = [y, x];
                return [count, before, after, b, small, u, v, x, y];
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object?[] { 1, 23, 33, 8, 1, 9007199254740994L, 9007199254740993L, "ok", null },
            TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task EvaluatesTheSourceOnceBeforePublishingTargetsAndReturnsIt()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var count = 0;
                var a = 10;
                var b = 20;
                var rest;
                func make() { count++; return [b, 1, 2, 3, a]; }
                func swap() { return [a,,...rest,b] = make(); }
                var source = swap();
                var [,,item,] = [count++, count++, 4];
                var newValue;
                { key: newValue } = { key: 'done' };
                return [a, b, rest.join(','), source[0], source[4], count, item, newValue];
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 20, 10, "2,3", 20, 10, 3, 4, "done" },
            TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task EmptyRemaindersProduceArraysAndHolesStillRequireAnArray()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var [a,,...rest] = [1];
                var [...head, b] = [2];
                var rejected = false;
                try { var [,,] = 1; } catch { rejected = true; }
                return [a, rest.length, head.length, b, rejected];
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 1, 0, 0, 2, true }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task AssignmentRetainsTypeContractsAndInvalidatesPreviousValues()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var Number checkedValue = 1;
                var value = 2;
                var rejected = false;
                [value] = ['new'];
                try { [checkedValue] = ['bad']; } catch { rejected = true; }
                return [rejected, checkedValue, value];
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { true, 1, "new" }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("const x = 0; [x] = [1];")]
    [InlineData("const {v: x} = {v: 0}; ({v: x} = {v: 1});")]
    [InlineData("const x = 0; func write() { [...x] = [1]; }")]
    [InlineData("var {a: x, b: x} = {};")]
    [InlineData("var { ...a, b } = {};")]
    [InlineData("var [ ...a, ...b ] = [];")]
    [InlineData("var [x];")]
    [InlineData("var {x: y};")]
    [InlineData("[unknown] = [1];")]
    [InlineData("({x: unknown} = {x: 1});")]
    [InlineData("var a; [a, 42] = [0, 1];")]
    public async Task RejectsInvalidPatternsAndTargets(string body)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); export func run() { " + body + " }"));
    }
}
