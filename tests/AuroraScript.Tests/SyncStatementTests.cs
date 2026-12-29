using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class SyncStatementTests
{
    public static TheoryData<CompilationMode> Modes => new()
    {
        CompilationMode.Dynamic,
        CompilationMode.OnlyRun,
#if NET9_0_OR_GREATER
        CompilationMode.Persistence,
#endif
    };

    [Theory, MemberData(nameof(Modes))]
    public async Task NestedIfKeepsElseAndEvaluatesOperandsOnceInOrder(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            var log = "";
            export func getGate() { return gate; }
            func target() { log += "g"; return gate; }
            func wait(t) { log += "t"; return t; }
            export func run(enabled, t) {
                log = "";
                if (enabled) sync (target(), wait(t)) { log += "s"; }
                failed { log += "f"; }
                else { log += "e"; }
                if (enabled) sync (gate, 0) { log += "a"; } else { log += "b"; }
                return log;
            }
            export native func attempt(int32 timeout) Boolean {
                sync (gate, timeout) { return true; } failed { return false; }
            }
            """, mode);
        using var scope = domain;
        var gate = TestWorkspace.Execute(domain, "getGate").Object;
        ScriptDatum Run(bool enabled, int t) => TestWorkspace.Execute(domain, "run",
            arguments: [ScriptDatum.FromBoolean(enabled), ScriptDatum.FromInt32(t)]);
        ScriptAssert.Equal("eb", Run(false, -2));
        ScriptAssert.Equal("gtsa", Run(true, -1));
        ScriptAssert.Equal("gtsa", Run(true, 0));
        ScriptAssert.Equal("gtsa", Run(true, 1));
        WithContendedGate(gate, () =>
        {
            ScriptAssert.Equal("gtf", Run(true, 0));
            ScriptAssert.Equal("gtf", Run(true, 1));
            ScriptAssert.Equal(false, TestWorkspace.Execute(domain, "attempt", arguments: ScriptDatum.FromInt32(1)));
        });
        ScriptAssert.Equal(true, TestWorkspace.Execute(domain, "attempt", arguments: ScriptDatum.FromInt32(0)));
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task NestedAcquisitionsAndNonLocalExitsReleaseOnlyTheirOwnMonitor(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {}, other = {};
            export func getGate() { return gate; }
            export native func run() Number {
                var sum = 0;
                for (var i = 0; i < 5; i++) {
                    sync (gate) {
                        if (i == 0) continue;
                        if (i == 3) break;
                        switch (i) {
                            case 1: sync (gate, 0) { sum += 10; break; } failed { return -1; }
                            default: sum += i;
                        }
                    }
                    sum++;
                }
                sync (gate) { sync (gate, 1) { return sum; } failed { return -2; } }
            }
            export func changeTarget() {
                var x = gate;
                sync (x) { x = other; return 23; }
            }
            export func finallyReturn() {
                sync (gate) { try { return 1; } finally { return 42; } }
            }
            """, mode);
        using var scope = domain;
        var gate = TestWorkspace.Execute(domain, "getGate").Object;
        lock (gate)
        {
            ScriptAssert.Equal(14, TestWorkspace.Execute(domain, "run"));
            ScriptAssert.Equal(23, TestWorkspace.Execute(domain, "changeTarget"));
            ScriptAssert.Equal(42, TestWorkspace.Execute(domain, "finallyReturn"));
            Assert.True(Monitor.IsEntered(gate));
        }
        Assert.False(Monitor.IsEntered(gate));
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task BodyAndOperandErrorsPropagateWithoutRunningFailed(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            var hits = 0;
            export func getGate() { return gate; }
            func boom() { throw "boom"; }
            export func run() {
                try { sync (gate) { boom(); } } catch { hits++; }
                try { sync (gate, 0) { boom(); } failed { hits += 100; } } catch { hits++; }
                try { sync (boom(), 0) {} failed { hits += 100; } } catch { hits++; }
                try { sync (gate, boom()) {} failed { hits += 100; } } catch { hits++; }
                return hits;
            }
            export func propagate() { sync (gate, 1) { boom(); } failed { throw "busy"; } }
            """, mode);
        using var scope = domain;
        var gate = TestWorkspace.Execute(domain, "getGate").Object;
        ScriptAssert.Equal(4, TestWorkspace.Execute(domain, "run"));
        var error = Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "propagate"));
        Assert.Contains("boom", error.Message);
        Assert.False(Monitor.IsEntered(gate));
        WithContendedGate(gate, () =>
            Assert.Contains("busy", Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "propagate")).Message));
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task ConcurrentWritersShareOneGateAndUpdateBothFields(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const state = { count: 0, twice: 0 };
            export native func add(int32 count) void {
                const alias = state;
                for (var i = 0; i < count; i++) {
                    sync (alias) {
                        state.count++;
                        state.twice += 2;
                        if (state.count * 2 != state.twice) throw "torn update";
                    }
                }
            }
            export func read() { sync (state) { return [state.count, state.twice]; } }
            """, mode);
        using var scope = domain;
        const int workers = 4, iterations = 4096;
        var add = domain.BindMethod("TEST", "add");
        using var start = new Barrier(workers);
        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Factory.StartNew(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            add.Invoke(ScriptDatum.FromInt32(iterations));
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        ScriptAssert.Equal(new object[] { workers * iterations, workers * iterations * 2 },
            TestWorkspace.Execute(domain, "read"));
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task RepeatedAndContendedEntriesDoNotAllocateAfterWarmup(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const a = {}, b = {};
            export func target() { return a; }
            export native func batch(int32 wait) Number {
                const x = a, y = b;
                var result = 0;
                for (var i = 0; i < 128; i++) {
                    sync (y) { result++; }
                    sync (x, 0) { result += 2; } failed { result += 4; }
                    sync (x, wait) { result += 8; }
                }
                return result;
            }
            """, mode);
        using var scope = domain;
        var batch = domain.BindMethod("TEST", "batch");
        void Measure(int expected)
        {
            var timeout = ScriptDatum.FromInt32(0);
            for (var i = 0; i < 16; i++) ScriptAssert.Equal(expected, batch.Invoke(timeout));
            var before = GC.GetAllocatedBytesForCurrentThread();
            double sum = 0;
            for (var i = 0; i < 64; i++) sum += batch.Invoke(timeout).Number;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(64 * expected, sum);
            Assert.Equal(0, allocated);
        }
        Measure(128 * 11);
        WithContendedGate(TestWorkspace.Execute(domain, "target").Object, () => Measure(128 * 5));
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task ReferencesAcrossDomainsUseIdentityAndDoNotAliasIndependentGates(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            export func own() { return gate; }
            export func other() { return {}; }
            export func array() { return []; }
            export func attempt(value) { sync (value, 0) { return 1; } failed { return 0; } }
            """, mode);
        using var scope = domain;
        using var second = engine.CreateDomain();
        var original = domain.Execute("TEST", "own");
        var another = second.Execute("TEST", "own");
        Assert.NotSame(original.Object, another.Object);
        foreach (var target in new[] { original, domain.Execute("TEST", "array") })
        {
            WithContendedGate(target.Object, () =>
            {
                ScriptAssert.Equal(0, second.Execute("TEST", "attempt", target));
                ScriptAssert.Equal(1, domain.Execute("TEST", "attempt", another));
                ScriptAssert.Equal(1, domain.Execute("TEST", "attempt", domain.Execute("TEST", "other")));
            });
            ScriptAssert.Equal(1, second.Execute("TEST", "attempt", target));
        }
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task ReuseOnlyStableGateReferencesAndReadTheirFieldsUnderTheLock(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const stock = { count: 0 };
            const audit = [];
            var current = stock;
            export func restock() { sync (stock) { stock.count++; } }
            export native func take(int32 wait = 0) Boolean {
                sync (stock, wait) {
                    if (stock.count == 0) return false;
                    stock.count--;
                    return true;
                } failed { return false; }
            }
            export func shadow() {
                sync (stock) {
                    sync (stock, 0) { const stock = { count: 7 }; stock.count++; }
                    sync (audit) { audit[0] = stock.count; }
                    return stock.count;
                }
            }
            export func local() {
                const item = stock;
                sync (item) { return item.count; }
            }
            export func captured() {
                var item = stock;
                const replace = () => { item = { count: 9 }; return 0; };
                sync (item, replace()) { return item.count; }
            }
            export func identity() { return stock; }
            func change() { current = { count: 42 }; return 0; }
            export func rebind() {
                sync (current, change()) { return current.count; }
            }
            export func getter() { sync (current) { return current; } }
            """, mode);
        using var scope = domain;
        domain.Execute("TEST", "restock");
        ScriptAssert.Equal(1, domain.Execute("TEST", "shadow"));
        ScriptAssert.Equal(1, domain.Execute("TEST", "local"));
        ScriptAssert.Equal(9, domain.Execute("TEST", "captured"));
        Assert.False(Monitor.IsEntered(domain.Execute("TEST", "identity").Object));
        ScriptAssert.Equal(true, domain.Execute("TEST", "take"));
        ScriptAssert.Equal(false, domain.Execute("TEST", "take"));
        ScriptAssert.Equal(42, domain.Execute("TEST", "rebind"));
        Assert.True(domain.Global.TryGetModule("TEST", out var module));
        var first = new ScriptObject();
        var second = new ScriptObject();
        int reads = 0;
        module.DefineInternal("current", ScriptDatum.FromObject(new BondingGetter(
            (ScriptObject _, ref ScriptDatum value) =>
                value = ScriptDatum.FromObject(++reads == 1 ? first : second))), true, false, true);
        Assert.Same(second, domain.Execute("TEST", "getter").Object);
        Assert.Equal(2, reads);
        Assert.False(Monitor.IsEntered(first));
#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(type => type.GetMethods()).ToArray();
        foreach (var entry in new[] { "restock$typed", "take$native", "local$typed" })
        {
            var calls = IlReader.GetCalls(methods.Single(m => m.Name == entry));
            Assert.Single(calls, m => m.DeclaringType == typeof(ScopeOps) && m.Name == nameof(ScopeOps.GetModule));
            var enter = calls.FindIndex(m => m.DeclaringType == typeof(Monitor) && m.Name is "Enter" or "TryEnter");
            var read = calls.FindIndex(m => m.DeclaringType == typeof(ObjectOps) && m.Name == nameof(ObjectOps.GetProperty));
            Assert.True(enter >= 0 && read > enter);
        }
        var shadow = IlReader.GetCalls(methods.Single(m => m.Name == "shadow$typed"));
        // One load per module constant, including the outer binding used inside the inner block.
        Assert.Equal(2, shadow.Count(m => m.DeclaringType == typeof(ScopeOps) && m.Name == nameof(ScopeOps.GetModule)));
#endif
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task NumericTimeoutsKeepTheirNativeRepresentationAndValidateBeforeEntry(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            export func target() { return gate; }
            export native func take(int32 wait = 0) Boolean {
                sync (gate, wait) { return true; } failed { return false; }
            }
            export func local(int32 wait) {
                const int32 ms = wait;
                sync (gate, (ms)) { return true; } failed { return false; }
            }
            export native func unsigned(uint32 wait) Boolean {
                sync (gate, wait) { return true; } failed { return false; }
            }
            export native func wide(int64 wait) Boolean {
                sync (gate, wait) { return true; } failed { return false; }
            }
            export native func unsignedWide(uint64 wait) Boolean {
                sync (gate, wait) { return true; } failed { return false; }
            }
            export native func number(Number wait) Boolean {
                sync (gate, wait) { return true; } failed { return false; }
            }
            export func dynamicWait(wait = 100) {
                sync (gate, wait) { return true; } failed { return false; }
            }
            export func callDefault() { return take(); }
            """, mode);
        using var scope = domain;
        var gate = domain.Execute("TEST", "target").Object;
        ScriptAssert.Equal(true, domain.Execute("TEST", "callDefault"));
        ScriptAssert.Equal(true, domain.Execute("TEST", "dynamicWait"));
        WithContendedGate(gate, () =>
        {
            ScriptAssert.Equal(false, domain.Execute("TEST", "take"));
            ScriptAssert.Equal(false, domain.Execute("TEST", "callDefault"));
        });
        void Check(string name, ScriptDatum valid, params ScriptDatum[] invalid)
        {
            ScriptAssert.Equal(true, domain.Execute("TEST", name, valid));
            foreach (var value in invalid)
            {
                var error = Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", name, value));
                Assert.Contains("sync timeout", error.Message);
                Assert.False(Monitor.IsEntered(gate));
            }
        }
        Check("take", ScriptDatum.FromInt32(int.MaxValue), ScriptDatum.FromInt32(-2), ScriptDatum.FromInt32(int.MinValue));
        Check("local", ScriptDatum.FromInt32(0), ScriptDatum.FromInt32(-2));
        Check("unsigned", ScriptDatum.FromNumber(int.MaxValue), ScriptDatum.FromNumber(2147483648d), ScriptDatum.FromNumber(uint.MaxValue));
        Check("wide", ScriptDatum.FromInt64(int.MaxValue), ScriptDatum.FromInt64(-2), ScriptDatum.FromInt64(4294967296L));
        Check("unsignedWide", ScriptDatum.FromUInt64(int.MaxValue), ScriptDatum.FromUInt64(4294967296UL), ScriptDatum.FromUInt64(ulong.MaxValue));
        Check("number", ScriptDatum.FromNumber(int.MaxValue), ScriptDatum.FromNumber(-2), ScriptDatum.FromNumber(-0d), ScriptDatum.FromNumber(0.5),
            ScriptDatum.FromNumber(double.NaN), ScriptDatum.FromNumber(double.PositiveInfinity), ScriptDatum.FromNumber(2147483648d));
        Check("dynamicWait", ScriptDatum.FromInt32(0), ScriptDatum.Null, ScriptDatum.False, ScriptDatum.FromNumber(-0d), ScriptDatum.FromString("-1"));
        ScriptAssert.Equal(true, domain.Execute("TEST", "take", ScriptDatum.FromInt32(-1)));
        ScriptAssert.Equal(true, domain.Execute("TEST", "local", ScriptDatum.FromInt32(-1)));
        ScriptAssert.Equal(true, domain.Execute("TEST", "wide", ScriptDatum.FromInt64(-1)));
        ScriptAssert.Equal(true, domain.Execute("TEST", "number", ScriptDatum.FromNumber(-1)));

#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(type => type.GetMethods()).ToArray();
        foreach (var entry in new[] { "take$native", "local$typed", "unsigned$native", "wide$native", "unsignedWide$native", "number$native" })
        {
            var calls = IlReader.GetCalls(methods.Single(m => m.Name == entry));
            Assert.Contains(calls, m => m.DeclaringType == typeof(Monitor) && m.Name == nameof(Monitor.TryEnter));
            Assert.DoesNotContain(calls, m => m.DeclaringType == typeof(ScriptDatum) &&
                m.Name is "FromInt32" or "FromNumber" or "FromInt64" or "FromUInt64");
        }
#endif
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task TimeoutExpressionsPreserveSideEffectsAndDoNotTruncateBeforeValidation(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            var calls = 0;
            func next(int32 wait) int32 { calls++; return wait; }
            export func target() { return gate; }
            export func attempt(int32 wait = 0) {
                calls = 0;
                sync (gate, next(wait)) { return calls; } failed { return -calls; }
            }
            export func compute(int32 wait) {
                sync (gate, wait + 1) { return 1; } failed { return -1; }
            }
            export func choose(flag, ms) {
                sync (gate, flag ? ms : 0) { return 2; } failed { return -2; }
            }
            """, mode);
        using var scope = domain;
        var gate = domain.Execute("TEST", "target").Object;
        ScriptAssert.Equal(1, domain.Execute("TEST", "attempt"));
        WithContendedGate(gate, () => ScriptAssert.Equal(-1, domain.Execute("TEST", "attempt")));
        ScriptAssert.Equal(1, domain.Execute("TEST", "compute", ScriptDatum.FromInt32(-1)));
        Assert.Contains("sync timeout", Assert.Throws<AuroraRuntimeException>(() =>
            domain.Execute("TEST", "compute", ScriptDatum.FromInt32(int.MaxValue))).Message);
        var bad = ScriptDatum.FromNumber(1.5);
        ScriptAssert.Equal(2, domain.Execute("TEST", "choose", ScriptDatum.False, bad));
        Assert.Contains("sync timeout", Assert.Throws<AuroraRuntimeException>(() =>
            domain.Execute("TEST", "choose", ScriptDatum.True, bad)).Message);
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task TimeoutChecksNumericRangeWithoutCoercingOrWrapping(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            export func target(x) { sync (x) { return 1; } }
            export func timed(x) { sync (gate, x) { return 2; } failed { return 3; } }
            export func constant() { sync (gate, -2) {} failed { return 4; } }
            export func missing() { sync (gate, null) {} failed { return 4; } }
            export func limits() {
                sync (gate, 2147483647) { sync (gate, 0UL) { sync (gate, 1L) { return 5; } } }
            }
            """, mode);
        using var scope = domain;
        foreach (var value in new[] { ScriptDatum.Null, ScriptDatum.True, ScriptDatum.False, ScriptDatum.FromNumber(1),
            ScriptDatum.FromInt32(0), ScriptDatum.FromInt64(2), ScriptDatum.FromUInt64(3), ScriptDatum.FromString("key") })
            Assert.Contains("sync target", Assert.Throws<AuroraRuntimeException>(() =>
                domain.Execute("TEST", "target", value)).Message);
        foreach (var value in new[] { ScriptDatum.Null, ScriptDatum.True, ScriptDatum.FromString("0"),
            ScriptDatum.FromObject(new ScriptObject()), ScriptDatum.FromNumber(1.5), ScriptDatum.FromNumber(double.NaN),
            ScriptDatum.FromNumber(double.PositiveInfinity), ScriptDatum.FromNumber(double.NegativeInfinity),
            ScriptDatum.FromNumber(2147483648d), ScriptDatum.FromInt32(-2), ScriptDatum.FromInt64(long.MinValue),
            ScriptDatum.FromUInt64(ulong.MaxValue) })
            Assert.Contains("sync timeout", Assert.Throws<AuroraRuntimeException>(() =>
                domain.Execute("TEST", "timed", value)).Message);
        Assert.Contains("sync timeout", Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "constant")).Message);
        Assert.Contains("sync timeout", Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "missing")).Message);
        foreach (var value in new[] { ScriptDatum.FromInt32(-1), ScriptDatum.FromInt64(-1), ScriptDatum.FromNumber(-1),
            ScriptDatum.FromInt32(0), ScriptDatum.FromNumber(1), ScriptDatum.FromInt64(2),
            ScriptDatum.FromUInt64(int.MaxValue) })
            ScriptAssert.Equal(2, domain.Execute("TEST", "timed", value));
        ScriptAssert.Equal(5, domain.Execute("TEST", "limits"));
    }

    [Fact]
    public async Task ContextualNamesCallsCommentsAndNestedParenthesesAreUnambiguous()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var n = 0;
            func sync(x) { n++; return x; }
            func failed() { n += 10; }
            export func run() {
                var o = { sync: 2, failed: 3 };
                sync(o);
                sync /* header */ (sync((o)), sync(0)) { n += o.sync; } /* branch */ failed { n += 100; }
                sync (o) { n += o.failed; }
                failed();
                return n;
            }
            export func locals() {
                var sync = {}, failed = 4;
                sync (sync, 0) { return failed; } failed { return 0; }
            }
            """);
        using var scope = domain;
        ScriptAssert.Equal(18, TestWorkspace.Execute(domain, "run"));
        ScriptAssert.Equal(4, TestWorkspace.Execute(domain, "locals"));
    }

    [Fact]
    public async Task ModuleInitializerBlockAndPatchBindScopedLocals()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            var f, value = 9;
            sync (gate, 0) { var value = 4; f = () => value; }
            failed { var value = 3; f = () => value; }
            export func run() { return f() + value; }
            """, enableHotReload: true);
        using var scope = domain;
        ScriptAssert.Equal(13, TestWorkspace.Execute(domain, "run"));
        using var block = engine.CompileBlock("sync (input, 0) { return 8; } failed { return 9; }",
            new CompileBlockOptions { Domain = domain, Parameters = ["input"] });
        var obj = new ScriptObject();
        ScriptAssert.Equal(8, block.Invoke(ScriptDatum.FromObject(obj)));
        WithContendedGate(obj, () => ScriptAssert.Equal(9, block.Invoke(ScriptDatum.FromObject(obj))));
        domain.DynamicPatch(workspace.MemorySource("main.as", """
            @module(TEST);
            export func run() { sync (gate) { return f() * value; } }
            """), HotPatchType.Incremental);
        ScriptAssert.Equal(36, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("sync () {}")]
    [InlineData("sync (gate,) {}")]
    [InlineData("sync (, 0) {}")]
    [InlineData("sync (gate, 0, 1) {}")]
    [InlineData("sync (gate) {} failed {}")]
    [InlineData("sync (gate, 0) {} failed {} failed {}")]
    [InlineData("sync (gate, 0) {} else {}")]
    [InlineData("sync (gate, 0) {} failed return;")]
    [InlineData("sync (gate) { break; }")]
    [InlineData("sync (gate, 0) {} failed { continue; }")]
    [InlineData("sync (gate) { const x = 1; x++; }")]
    [InlineData("sync (gate, 1) {} failed { const n = 1; n++; }")]
    public async Task InvalidFormsAreRejected(string body)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync($"@module(TEST); export func run(gate) {{ {body} }}"));
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task TimedBranchesKeepIndependentLocalsAndJoinOnlyReachableWrites(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            export func target() { return gate; }
            export func read() {
                var optional, read, value;
                sync (gate, 0) { optional = 8; }
                sync (gate, 0) {
                    var local = 17;
                    read = () => local;
                    value = { x: 3 };
                } failed {
                    var local = 24;
                    read = () => local;
                    value = { x: "busy" };
                }
                return [optional, read(), value.x];
            }
            export func repeat() {
                var targets = [{}, gate, {}, gate];
                var log = "";
                for (var i = 0; i < 4; i++) {
                    sync (targets[i], 0) { log += "a"; }
                    failed {
                        log += "b";
                        if (i == 1) continue;
                        break;
                    }
                    log += ".";
                }
                return log;
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 8, 17, 3 }, TestWorkspace.Execute(domain, "read"));
        WithContendedGate(TestWorkspace.Execute(domain, "target").Object, () =>
        {
            ScriptAssert.Equal(new object?[] { null, 24, "busy" }, TestWorkspace.Execute(domain, "read"));
            ScriptAssert.Equal("a.ba.b", TestWorkspace.Execute(domain, "repeat"));
        });
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task InfiniteTimeoutWaitsForReleaseAndNeverRunsFailed(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        using var reached = new ManualResetEventSlim();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            export func target() { return gate; }
            func ready() { REACHED(); return gate; }
            export func literal() { sync (ready(), -1) { return 1; } failed { throw "busy"; } }
            export func dynamicWait(wait) { sync (ready(), wait) { return 1; } failed { throw "busy"; } }
            export native func nativeWait(int32 wait = -1) Boolean {
                sync (ready(), wait) { return true; } failed { return false; }
            }
            """, mode, configureGlobal: global => global.Define("REACHED", ScriptDatum.FromBonding(
                (ScriptContext _, ScriptObject _, Span<ScriptDatum> _, ref ScriptDatum result) => reached.Set()), false, false));
        using var scope = domain;
        var gate = domain.Execute("TEST", "target").Object;
        foreach (var name in new[] { "literal", "dynamicWait", "nativeWait" })
        {
            reached.Reset();
            Task<ScriptDatum> pending;
            lock (gate)
            {
                pending = Task.Factory.StartNew(() => name == "dynamicWait"
                    ? domain.Execute("TEST", name, ScriptDatum.FromNumber(-1))
                    : domain.Execute("TEST", name), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(reached.Wait(TimeSpan.FromSeconds(5)));
                Assert.False(SpinWait.SpinUntil(() => pending.IsCompleted, TimeSpan.FromMilliseconds(30)));
            }
            ScriptAssert.Equal(name == "nativeWait" ? (object)true : 1, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        }
#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var literal = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(type => type.GetMethods()).Single(m => m.Name == "literal$typed");
        Assert.Contains(IlReader.GetCalls(literal), m => m.DeclaringType == typeof(Monitor) && m.Name == nameof(Monitor.Enter));
#endif
    }

    [Fact]
    public async Task PositiveTimeoutActuallyWaitsAndBlockingEntryResumesAfterRelease()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const gate = {};
            export func target() { return gate; }
            export func wait() { sync (gate, 60) { return 1; } failed { return 2; } }
            export func enter() { sync (gate) { return 3; } }
            """);
        using var scope = domain;
        var gate = TestWorkspace.Execute(domain, "target").Object;
        var wait = domain.BindMethod("TEST", "wait");
        ScriptAssert.Equal(1, wait.Invoke());
        WithContendedGate(gate, () =>
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            ScriptAssert.Equal(2, wait.Invoke());
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 40);
        });

        using var started = new ManualResetEventSlim();
        Task<ScriptDatum> pending;
        lock (gate)
        {
            pending = Task.Factory.StartNew(() =>
            {
                started.Set();
                return TestWorkspace.Execute(domain, "enter");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(pending.IsCompleted);
        }
        ScriptAssert.Equal(3, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // A dedicated thread owns the monitor throughout the assertions. No timing race or thread-pool reentry.
    private static void WithContendedGate(object gate, Action check)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (gate)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        }) { IsBackground = true };
        holder.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            check();
        }
        finally
        {
            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
        }
    }
}
