using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class TypeInferenceRegressionTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DivisionProofPreservesRoundingAndOperandEffects(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func quotients(int32 input) {
                var n = input;
                var d = 4;
                var truncated = (n - n % (2 + 2)) / d;
                var changed = (n - n++ % 4) / 4;
                var other = (n - n % 3) / d;
                var exact = 4294967296 / 4;
                var decimalValue = 7 / 2;
                return [truncated, changed, n, other, exact, decimalValue, n / 1];
            }
            export func signedZero() { return 0 / -2; }
            export func rounded() {
                var n = 9007199254740994;
                return (n - n % 3) / 3;
            }
            """, mode);
        using var scope = domain;
        foreach (var n in new[] { int.MinValue, -7, -1, 0, 7, int.MaxValue })
        {
            var next = n + 1d;
            ScriptAssert.Equal(new object[] { n / 4, n / 4, next, (next - next % 3) / 4, 1073741824, 3.5, next },
                TestWorkspace.Execute(domain, "quotients", arguments: [ScriptDatum.FromNumber(n)]));
        }
        Assert.Equal(long.MinValue, System.BitConverter.DoubleToInt64Bits(TestWorkspace.Execute(domain, "signedZero").Number));
        const double wide = 9007199254740994d;
        ScriptAssert.Equal((wide - wide % 3) / 3, TestWorkspace.Execute(domain, "rounded"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BranchScopesKeepShadowedLocalsAndClosureParents(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(Boolean flag) {
                var x = 1;
                var read = null;
                if (flag) {
                    var x = 7;
                    if (flag) { x++; }
                    if (flag) { read = () => x; }
                } else {
                    try { throw 'caught'; }
                    catch (e) { if (!flag) { read = () => e.message; } }
                }
                return [x, read()];
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { 1, 8 }, TestWorkspace.Execute(domain, "run", arguments: [true]));
            ScriptAssert.Equal(new object[] { 1, "caught" }, TestWorkspace.Execute(domain, "run", arguments: [false]));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task LogicalChainsPreserveOperandValuesAndConditionalWrites(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(Boolean flag) {
                var x = 0;
                var y = 0;
                var a = flag && x < 10 && x >= 0 && (x = 2147483647) && x > 1;
                var b = flag || y < 0 || y > 9 || (y = 2147483647) || (y = 42);
                return [a, b, x + 1, y + 1];
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { true, true, 2147483648d, 1 },
                TestWorkspace.Execute(domain, "run", arguments: [true]));
            ScriptAssert.Equal(new object[] { false, 2147483647, 1, 2147483648d },
                TestWorkspace.Execute(domain, "run", arguments: [false]));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task InterleavedCopiesKeepTheLastIterationsValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        const int count = 300;
        var script = new System.Text.StringBuilder("@module(TEST); export func run() {");
        for (var parity = 0; parity < 2; parity++)
            for (var i = parity; i < count; i += 2)
                script.AppendLine($"var v{i} = 0;");
        script.AppendLine($"for (var i = 0; i < {count + 1}; i++) {{");
        for (var i = count - 1; i > 0; i--)
            script.AppendLine($"v{i} = (v{i - 1});");
        script.AppendLine($"v0 = i; }} return [v0, v{count - 1} + 1]; }}");
        var (_, domain) = await workspace.CompileModuleAsync(script.ToString(), mode);
        using (domain)
            ScriptAssert.Equal(new object[] { count, 2 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task SkippedDeclarationsKeepTheirInitialNull(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(Boolean flag) {
                if (flag) var x = 7;
                var i = 0;
                while (flag && i++ < 1) var y = 9;
                var fromLoop;
                for (var value in [1]) { if (flag) fromLoop = value; }
                var fromTry;
                try {
                    if (!flag) throw 'skipped';
                    fromTry = 11;
                } catch (e) {}
                return [x, y, fromLoop, fromTry];
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object?[] { null, null, null, null }, TestWorkspace.Execute(domain, "run", arguments: [false]));
            ScriptAssert.Equal(new object[] { 7, 9, 1, 11 }, TestWorkspace.Execute(domain, "run", arguments: [true]));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NestedLoopCopiesRespectEarlyExitsAndOverflow(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var end = 0;
                var mid = 0;
                var start = 0;
                for (var i = 0; i < 4; i++) {
                    for (var j = 0; j < 2; j++) {
                        if (j == 0) continue;
                        end = mid;
                        mid = start;
                        try {
                            if (i == 1) throw 'wide';
                            start = i;
                        } catch (error) { start = 2147483647; }
                        break;
                    }
                }
                return [end + 1, mid, start];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 2147483648d, 2, 3 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ReadsBeforeDeclarationObserveNull(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var first = x;
                var x = 7;
                var y = y == null;
                return [first, x, y];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object?[] { null, 7, true }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CatchAndFunctionBindingsKeepTheirImplicitValuesUntilReassigned(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func nested() {
                func f() { return 3; }
                var before = f();
                f = 8;
                return [before, f];
            }
            export func run() {
                try { throw 'first'; }
                catch (error) {
                    var message = error.message;
                    error = 42;
                    return [message, error];
                }
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { "first", 42 }, TestWorkspace.Execute(domain, "run"));
            ScriptAssert.Equal(new object[] { 3, 8 }, TestWorkspace.Execute(domain, "nested"));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RebindingAWeakLocalDropsThePreviousObjectShape(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Point { Number x; }
            export func direct() {
                var p = new Point {x: 1};
                p = {x: 'ok'};
                return p.x + 1;
            }
            export func closure() {
                var p = null;
                var replace = () => { p = {x: 'ok'}; };
                p = new Point {x: 1};
                replace();
                return p.x + 1;
            }
            export func finalRead() {
                var p = new Point {x: 1};
                var result = null;
                try { p = {x: 'ok'}; throw 'done'; }
                catch (e) {}
                finally { result = p.x + 1; }
                return result;
            }
            export func caught() {
                var p = new Point {x: 1};
                try { p = {x: 'ok'}; throw 'done'; }
                catch (e) { return p.x + 1; }
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal("ok1", TestWorkspace.Execute(domain, "finalRead"));
            ScriptAssert.Equal("ok1", TestWorkspace.Execute(domain, "caught"));
            ScriptAssert.Equal("ok1", TestWorkspace.Execute(domain, "closure"));
            ScriptAssert.Equal("ok1", TestWorkspace.Execute(domain, "direct"));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ForInSourceWritesDoNotDescribeLaterIterations(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var x = 1;
                var result = 0;
                for (var item in [(x = 0), 1]) {
                    result = x + 1;
                    x = 2147483647;
                }
                return result;
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(2147483648d, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task AccumulationBoundUsesTheActualInductionVariable(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var i = 0;
                var total = 0;
                for (var unrelated = 2; i < 3; i++) {
                    total += 1000000000;
                }
                return total;
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(3000000000d, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NumberBitwiseConversionsAgreeAcrossCallBoundaries(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func fallback(left, Number x) Number { return left | x; }
            export func defaults(x) { return [fallback(null, x), fallback(2, x)]; }
            export native func signed(Number x) Number { return x >> 1; }
            export native func unsigned(Number x) Number { return x >>> 1; }
            export func run(x) {
                return [x | 0, x >> 1, x >>> 1, x << 1, ~x, signed(x), unsigned(x)];
            }
            export func weak(x) { return [x >> 1, x << 1, x ^ 1, x & 1]; }
            """, mode);
        using (domain)
        {
            foreach (var (x, bits) in new (double, int)[] {
                (uint.MaxValue, -1), (2147483648d, int.MinValue), (-4294967297.5, -1),
                (9223372036854777856d, 2048), (double.PositiveInfinity, 0), (double.NaN, 0) })
            {
                var signed = bits >> 1;
                var unsigned = (uint)bits >> 1;
                ScriptAssert.Equal(new object[] { bits, signed, unsigned, bits << 1, ~bits, signed, unsigned },
                    TestWorkspace.Execute(domain, "run", arguments: [x]));
                ScriptAssert.Equal(signed, TestWorkspace.Execute(domain, "signed", arguments: [x]));
                ScriptAssert.Equal(unsigned, TestWorkspace.Execute(domain, "unsigned", arguments: [x]));
            }
            ScriptAssert.Equal(new object[] { 1.75, 3 }, TestWorkspace.Execute(domain, "defaults", arguments: [1.75]));
            ScriptAssert.Equal(new object[] { double.NaN, double.NaN, double.NaN, double.NaN },
                TestWorkspace.Execute(domain, "weak", arguments: [ScriptDatum.FromString("2")]));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task Int32ConsumersPreserveCompoundWrites(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func pass(int32 n) int32 { return n; }
            export func run(int32 x) {
                var a = x;
                var b = x;
                var first = (a += 1) as int32;
                var second = pass(b -= 1);
                return [first, a, second, b];
            }
            export func caught(int32 x) {
                var a = x;
                try { return (a += 1) as int32; } catch (error) { return a; }
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { 8, 8, 6, 6 }, TestWorkspace.Execute(domain, "run", arguments: [7]));
            ScriptAssert.Equal(2147483648d, TestWorkspace.Execute(domain, "caught", arguments: [int.MaxValue]));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PackedUpdatesAgreeWithDynamicAccessAndEvaluateTheIndexOnce(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func weak(a, value) {
                var i = 0;
                a[0] = value;
                var before = a[0];
                var result = a[i++] += 1.5;
                return [i, before, result, a[0]];
            }
            export func run(Number value) {
                var a = new Int32Array(1);
                var i = 0;
                a[0] = value;
                var before = a[0];
                var result = a[i++] += 1.5;
                return [[i, before, result, a[0]], weak(a, value)];
            }
            export func overflow() {
                var a = new UInt32Array(1);
                a[0] = 4294967295u;
                var pre = ++a[0];
                var post = a[0]--;
                var shifted = a[0] >> 1;
                return [pre, post, shifted, a[0]];
            }
            export func exact() {
                var a = new Int64Array(1);
                var x = a[0] += 2;
                var y = a[0] += 3L;
                return [typeof x, x, typeof y, Number(y), Number(a[0])];
            }
            """, mode);
        using (domain)
        {
            foreach (var (x, bits, stored) in new (double, int, int)[] {
                (uint.MaxValue, -1, 0), (int.MaxValue, int.MaxValue, int.MinValue),
                (-4294967298d, -2, 0), (double.NaN, 0, 1), (double.NegativeInfinity, 0, 1) })
            {
                object[] expected = [1, bits, bits + 1.5, stored];
                ScriptAssert.Equal(new object[] { expected, expected }, TestWorkspace.Execute(domain, "run", arguments: [x]));
            }
            ScriptAssert.Equal(new object[] { 4294967296d, 0, -1, uint.MaxValue }, TestWorkspace.Execute(domain, "overflow"));
            ScriptAssert.Equal(new object[] { "int64", 2L, "int64", 5L, 5L }, TestWorkspace.Execute(domain, "exact"));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PackedStorageDoesNotNarrowCompoundResults(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var a = new Int32Array(1);
                var b = new UInt32Array(1);
                var c = new UInt8Array(1);
                var x = a[0] += 1.75;
                var y = b[0] += 2.75;
                var z = c[0] += 3.75;
                return [x, a[0], y, b[0], z, c[0]];
            }
            export func check() {
                var a = new Int32Array(1);
                return (a[0] += 1.75) as int32;
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { 1.75, 1, 2.75, 2, 3.75, 3 }, TestWorkspace.Execute(domain, "run"));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "check"));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task AWriteInTheRightOperandCannotNarrowAnEarlierRead(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func add(Number x) Number { return x + (x = 0); }
            native func nested(Number x) Number { return (x + 1) + (x = -1); }
            export func run(x) { return [add(x), nested(x)]; }
            """, mode);
        using (domain)
        {
            foreach (var x in new[] { 1.75, -2.25, 2147483648d, double.NaN, double.PositiveInfinity })
                ScriptAssert.Equal(new object[] { x, x }, TestWorkspace.Execute(domain, "run", arguments: [x]));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task HoistedReadsAndNestedWritersKeepTheSharedCellDynamic(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func early() {
                var before = read();
                var x = 7;
                func read() { return x; }
                return [before, read()];
            }
            export func run() {
                var x = 8;
                var read = () => x + 1;
                var makeWriter = () => () => { x = 'new'; };
                var write = makeWriter();
                var first = read();
                write();
                return [early(), first, read()];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object?[] { new object?[] { null, 7 }, 9, "new1" }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CapturedWritesInvalidateSiblingAndInheritedReads(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var x = 7;
                var read = () => x + 1;
                var make = () => () => x + 1;
                var inner = make();
                var change = (v = (x = 'a')) => v;
                return [read(), change(3), inner(), change(), read(), inner()];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 8, 3, 8, "a", "a1", "a1" }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NumericCallSitesDoNotConstrainUnseenNativeArguments(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func shift(x) Number { return x >> 1; }
            native func arithmetic(x) Number { return (x * 2) | 0; }
            native func plus(x) Number { return (x + 1) | 0; }
            native func truth(x) Number { if (x) return 1; return 0; }
            export func run() {
                var a = shift;
                var b = arithmetic;
                var c = plus;
                var d = truth;
                return [shift(8), arithmetic(1.75), plus(1.75), truth(0),
                    a('8'), b('2'), c('2'), d('foo')];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 4, 3, 2, 0, double.NaN, 4, double.NaN, 1 },
                TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BitwiseConversionHappensAfterArithmetic(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func multiply(Number x) Number { return (x * 2) | 0; }
            native func add(Number left, Number right) Number { return (left + right) | 0; }
            native func forward(Number x) Number { return multiply(x); }
            native func shift(Number x) Number { return (x + 0.5) << 1; }
            export func run() {
                var f = x => (x * 2) | 0;
                return [multiply(1.75), forward(-1.75), shift(1.75), f(1.75), add(1.75, 1.75)];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 3, -3, 4, 3, 3 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NumberReturnsKeepFractionsAcrossSideEffectsAndLoopExits(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func nested() Number { var x = 1; var a = [x = 3.5]; return x; }
            native func skipped() Number { var x = 2.5; false && (x = 1); return x; }
            native func earlyExit() Number {
                var x = 1;
                var y = 0;
                while (y < 1) { y++; x = 3.5; if (y == 1) break; x = 1; }
                return x;
            }
            export func run() { return [nested(), skipped(), earlyExit()]; }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 3.5, 2.5, 3.5 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task LaterObjectWritesDoNotChangeEarlierValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var o = 'hello';
                var n = o.length;
                o = new Array(2);
                var a = o.length;
                o = null;
                o = new Array(3);
                return [n, a, o.length];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 5, 2, 3 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ObjectReadsRespectSkippedWritesAndLoopBackEdges(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func read(value) {
                var initial = value.length;
                value = new Array(2);
                return initial + value.length;
            }
            export func run() {
                var skipped = 'hello';
                false && (skipped = new Array(2));
                var item = new Array(2);
                var sum = 0;
                for (var i = 0; i < 2; i++) {
                    sum += item.length;
                    item = 'abc';
                }
                var caught = new Array(2);
                var length = 0;
                try { caught = 'abcd'; throw 'stop'; }
                catch (error) { length = caught.length; }
                return [skipped.length, sum, length, read('abc')];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 5, 5, 4, 5 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PackedFieldProofDoesNotSurviveAliases(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var o = { a: new Int32Array(2) };
                var p = o;
                p.a = 'abc';
                var b = { a: new Int32Array(2) };
                var list = [b];
                list[0].a = [1, 2, 3, 4];
                return [o.a.length, b.a.length];
            }
            """, mode);
        using (domain)
            ScriptAssert.Equal(new object[] { 3, 4 }, TestWorkspace.Execute(domain, "run"));
    }
}
