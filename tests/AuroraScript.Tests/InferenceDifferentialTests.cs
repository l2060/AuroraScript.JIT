using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static AuroraScript.Compiler.Backend.Code.FlowValueTypeFacts;

namespace AuroraScript.Tests;

public sealed class InferenceDifferentialTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task IntegerContractsRunAfterAllCallArguments(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func signed(int32 first, second) Number { return first; }
            native func unsigned(uint32 first, second) Number { return first; }
            native func wide(int64 first, second) int64 { return first; }
            native func positive(uint64 first, second) uint64 { return first; }
            export func exact(int64 a, uint64 b) {
                var hits = 0;
                var x = null;
                var y = null;
                try { x = wide(b, ++hits); } catch (e) { x = 'rejected'; }
                try { y = positive(a, ++hits); } catch (e) { y = 'rejected'; }
                return [x, y, hits];
            }
            native func combine(Number a, int32 b, uint32 c, int64 d) Number { return a * 100 + b * 10 + c; }
            export func mixed(Number b, Number c) {
                var step = 0;
                var result = -1;
                try { result = combine(++step, b, c, ++step, ++step); } catch (e) { result = -2; }
                return [step, result];
            }
            export func run(Number value) {
                var hits = 0;
                var caught = 0;
                try { signed(value, ++hits, ++hits); } catch (e) { caught++; }
                try { unsigned(value, ++hits); } catch (e) { caught++; }
                try { wide(value, ++hits); } catch (e) { caught++; }
                try { positive(value, ++hits); } catch (e) { caught++; }
                return [hits, caught];
            }
            """, mode);
        using var scope = domain;
        Assert.Equal($"[9007199254740993L,9007199254740993UL,{Snapshot(2)}]",
            Snapshot(TestWorkspace.Execute(domain, "exact", arguments: [9007199254740993L, 9007199254740993UL])));
        ScriptAssert.Equal(new object[] { "rejected", "rejected", 2 },
            TestWorkspace.Execute(domain, "exact", arguments: [-1L, ulong.MaxValue]));
        foreach (var (b, c, result) in new[] { (2.0, 3.0, 123), (1.5, 3.0, -2), (2.0, -1.0, -2) })
            ScriptAssert.Equal(new object[] { 3, result }, TestWorkspace.Execute(domain, "mixed", arguments: [b, c]));
        foreach (var (value, failures) in new[] { (1.5, 4), (-1.0, 2), (42.0, 0) })
            ScriptAssert.Equal(new object[] { 5, failures }, TestWorkspace.Execute(domain, "run", arguments: [value]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RecursiveCallsPreserveWeakValuesUntilTheDeclaredBoundary(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func leaf(int32 value) Number { return value; }
            native func left(int32 depth, value) Number {
                if (depth == 0) return leaf(value);
                return right(depth - 1, value);
            }
            native func right(int32 depth, value) Number {
                if (depth == 0) return leaf(value);
                return left(depth - 1, value);
            }
            export func run(int32 depth, value) {
                var alias = left;
                var direct = null;
                var indirect = null;
                var exits = 0;
                try { direct = left(depth, value); } catch (e) { direct = 'rejected'; } finally { exits++; }
                try { indirect = alias(depth, value); } catch (e) { indirect = 'rejected'; } finally { exits++; }
                return [direct, indirect, exits, value];
            }
            """, mode);
        using var scope = domain;
        foreach (var depth in new[] { 0, 1, 2, 15, 32 })
        foreach (var (source, value) in Inputs)
        {
            var accepted = value.IsNumberStorage && value.Number is >= int.MinValue and <= int.MaxValue &&
                value.Number == Math.Truncate(value.Number) && BitConverter.DoubleToInt64Bits(value.Number) != long.MinValue;
            var result = Snapshot(accepted ? value : ScriptDatum.FromString("rejected"));
            var expected = $"[{result},{result},{Snapshot(2)},{Snapshot(value)}]";
            var actual = Snapshot(TestWorkspace.Execute(domain, "run", arguments: [depth, value]));
            if (actual != expected) Assert.Fail($"{mode} depth={depth} value={source} expected={expected} actual={actual}");
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task SpreadCannotProvidePositionalCoercionEvidence(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func selectValue(a, b, c) String { if (b) return c; return 'off'; }
            native func forward(x) String { return selectValue(...[1, 2], x); }
            export func run() { return forward('ok'); }
            """, mode);
        using (domain)
            ScriptAssert.Equal("ok", TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task WeakNegationPreservesExactIntegers(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func negate(x) int64 { return -x; }
            native func unsignedNegate(x) uint64 { return -x; }
            export func run() { return [negate(9007199254740993L), unsignedNegate(18446744073709551615UL)]; }
            """, mode);
        using (domain)
            Assert.Equal("[-9007199254740993L,1UL]", Snapshot(TestWorkspace.Execute(domain, "run")));
    }

    [Fact]
    public void FlowMergeIsIndependentOfBranchOrderAndGrouping()
    {
        var types = Enum.GetValues<FlowValueType>();
        foreach (var a in types)
        {
            Assert.Equal(a, Merge(a, a));
            Assert.Equal(a, Merge(a, FlowValueType.None));
            Assert.Equal(FlowValueType.Dynamic, Merge(a, FlowValueType.Dynamic));
            foreach (var b in types)
            {
                Assert.Equal(Merge(a, b), Merge(b, a));
                foreach (var c in types)
                    Assert.Equal(Merge(Merge(a, b), c), Merge(a, Merge(b, c)));
            }
        }
        Assert.Equal(FlowValueType.Number, Merge(FlowValueType.Int32, FlowValueType.UInt32));
        Assert.Equal(FlowValueType.Number | FlowValueType.Int64, Merge(FlowValueType.Int64, FlowValueType.Number));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task OperationsAndContractsHaveIndependentExpectations(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            native func checkedArg(Number x = 7) Number { return x; }
            native func predicate(Boolean x) Boolean { return x; }
            native func shift(Number x) Number { return x >> 1; }
            export func check(x) { return x as int32; }
            export func call(x) { return checkedArg(x); }
            export func localNumber(x) { var v = x; return checkedArg(v); }
            export func localBoolean(x) { var v = x; return predicate(v); }
            export func localShift(x) { var v = x; return shift(v); }
            export native func copies(Number x) Number {
                var a = x; var b = a; var c = b;
                return shift(c);
            }
            export func mixed(Number x) {
                var a = x; var b = a; var c = b;
                return [shift(c), a, b];
            }
            export func concat(x) { var v = true; return v + x; }
            export func store(x) {
                var v = x;
                var a = new Int32Array(1);
                if (v) a[0] = v;
                return a[0];
            }
            export func run(x) {
                var n = 1 as int32;
                n = x;
                return [1 + '2', null + 1, true + 1, '12' * 2, (int32)x, n, (1.75 * 2) | 0,
                        2147483647 + 1, 1L + 1, checkedArg(), typeof 4294967295, typeof 0xFFFFFFFF];
            }
            """, mode);
        using (domain)
        {
            ScriptAssert.Equal(new object[] { "12", 1, 2, 24, 1, 1.5, 3, 2147483648d, 2L, 7, "float64", "float64" },
                TestWorkspace.Execute(domain, "run", arguments: [1.5]));
            foreach (var value in new[] { 1.5, -0d, double.NaN, 2147483648d })
                Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "check", arguments: [value]));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "call", arguments: [ScriptDatum.Null]));
            Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "call", arguments: [ScriptDatum.FromString("1")]));
            foreach (var method in new[] { "localNumber", "localBoolean", "localShift" })
                Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, method, arguments: [ScriptDatum.FromString("1")]));
            ScriptAssert.Equal(1, TestWorkspace.Execute(domain, "copies", arguments: [3.75]));
            ScriptAssert.Equal(new object[] { 1, 3.75, 3.75 },
                TestWorkspace.Execute(domain, "mixed", arguments: [3.75]));
            ScriptAssert.Equal("True2", TestWorkspace.Execute(domain, "concat", arguments: [ScriptDatum.FromString("2")]));
            ScriptAssert.Equal(42, TestWorkspace.Execute(domain, "store", arguments: [42]));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NumberBoundariesMatchIndependentArithmetic(CompilationMode mode)
    {
        const int seed = 3109;
        var random = new Random(seed);
        double[] edges = [0d, -0d, 1, -1, 0.5, -1.5, int.MinValue, int.MaxValue, 2147483648d,
            uint.MaxValue, 4294967296d, -4294967297d, 9007199254740991d, -9007199254740991d,
            9007199254740992d, -9007199254740992d, 9007199254740994d, -9007199254740994d,
            double.Epsilon, -double.Epsilon, double.MaxValue, double.NaN, double.PositiveInfinity, double.NegativeInfinity];
        const string body = """
            var v = x;
            if (y < 0) v += 1; else v -= 1;
            var t = x;
            var old = t++;
            return [x + y, x - y, x * y, x / y, x % y, -x, x | 0, x << y, x >> y, x >>> y,
                    (x - x % 3) / 3, (x - x % 64) / 64, v, old, t, --t];
            """;
        var source = new StringBuilder("@module(TEST);\n")
            .AppendLine($"export func weak(x, y) {{ {body} }}")
            .AppendLine($"export func typed(Number x, Number y) {{ {body} }}");
        for (var i = 0; i < edges.Length; i++)
        {
            var literal = edges[i] switch
            {
                double.NaN => "0 / 0",
                double.PositiveInfinity => "1 / 0",
                double.NegativeInfinity => "-1 / 0",
                _ => edges[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "D"
            };
            source.AppendLine($"export func literal{i}(Number y) {{ var x = {literal}; {body} }}");
        }

        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(source.ToString(), mode);
        using var scope = domain;
        int cases = int.Parse(Environment.GetEnvironmentVariable("AURORA_DIFFERENTIAL_CASES") ?? "1024");
        for (var i = 0; i < cases; i++)
        {
            int index = i % edges.Length;
            double x = edges[index];
            double y = i < edges.Length * edges.Length ? edges[i / edges.Length] :
                BitConverter.Int64BitsToDouble(random.NextInt64() ^ (i % 2 == 0 ? long.MinValue : 0));
            Check($"literal{index}", x, y, [y], i);
            if (i >= edges.Length * edges.Length)
                x = random.Next(3) switch { 0 => Math.BitIncrement(x), 1 => Math.BitDecrement(x), _ => x };
            Check("weak", x, y, [x, y], i);
            Check("typed", x, y, [x, y], i);
        }

        // BigInteger truncates towards zero. Masking keeps the low bits even for
        // values outside Int64 without calling any engine conversion helpers.
        static int Bits(double n) => double.IsFinite(n)
            ? unchecked((int)(uint)(new System.Numerics.BigInteger(n) & uint.MaxValue)) : 0;

        void Check(string name, double x, double y, ScriptDatum[] args, int index)
        {
            var a = Bits(x);
            var b = Bits(y);
            ReadOnlySpan<double> expected = [x + y, x - y, x * y, x / y, x % y, -x, a, a << b, a >> b, (uint)a >> b,
                (x - x % 3) / 3, (x - x % 64) / 64, y < 0 ? x + 1 : x - 1, x, x + 1, (x + 1) - 1];
            var array = Assert.IsType<ScriptArray>(TestWorkspace.Execute(domain, name, arguments: args).Object);
            Assert.Equal(expected.Length, array.Length);
            for (int k = 0; k < expected.Length; k++)
            {
                var actual = array.GetElement(k);
                if (!actual.IsNumberStorage || !(double.IsNaN(expected[k]) && double.IsNaN(actual.Number) ||
                    BitConverter.DoubleToInt64Bits(expected[k]) == BitConverter.DoubleToInt64Bits(actual.Number)))
                    Assert.Fail($"seed={seed} case={index} mode={mode} {name} x={x:R} y={y:R} item={k} " +
                        $"expected={expected[k]:R} actual={Snapshot(actual)}\n{body}");
            }
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task Exact64OperatorsKeepWidthAndSignedness(CompilationMode mode)
    {
        const string body = """
            var v = x;
            v *= y;
            return [x + y, x - y, v, x / y, x % y, x << y, x >> y, x >>> y, x ^ y];
            """;
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            export func weak(x, y) { {{body}} }
            export func signed(int64 x, int64 y) { {{body}} }
            export func unsigned(uint64 x, uint64 y) { {{body}} }
            """, mode);
        using var scope = domain;
        long[] edges = [long.MinValue, long.MinValue + 1, -9007199254740993, -1, 0, 1, 31, 32, 63, 64, 9007199254740993, long.MaxValue];
        foreach (var x in edges)
        foreach (var y in edges)
        {
            unchecked
            {
                ulong u = (ulong)x, v = (ulong)y;
                int shift = (int)y;
                if (y == 0)
                {
                    Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "signed", arguments: [x, y]));
                    Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "unsigned", arguments: [u, v]));
                    continue;
                }
                Check("signed", x, y, [x + y, x - y, x * y, y == -1 ? -x : x / y, y == -1 ? 0L : x % y,
                    x << shift, x >> shift, u >> shift, x ^ y]);
                Check("unsigned", u, v, [u + v, u - v, u * v, u / v, u % v, u << shift, u >> shift, u >> shift, u ^ v]);
            }
        }

        void Check(string method, ScriptDatum x, ScriptDatum y, ScriptDatum[] expected)
        {
            foreach (var name in new[] { method, "weak" })
            {
                var result = TestWorkspace.Execute(domain, name, arguments: [x, y]);
                var array = Assert.IsType<ScriptArray>(result.Object);
                Assert.Equal(expected.Length, array.Length);
                for (int i = 0; i < expected.Length; i++)
                    if (Snapshot(expected[i]) != Snapshot(array.GetElement(i)))
                        Assert.Fail($"{mode} {name}({Snapshot(x)}, {Snapshot(y)}) item={i} " +
                            $"expected={Snapshot(expected[i])} actual={Snapshot(array.GetElement(i))}");
            }
        }
    }

    private static readonly (string Source, ScriptDatum Value)[] Inputs =
    [
        ("null", ScriptDatum.Null), ("false", false), ("true", true), ("'2'", ScriptDatum.FromString("2")),
        ("0", 0), ("-0.0", -0d), ("1.75", 1.75), ("-1.75", -1.75),
        ("2147483647", int.MaxValue), ("-2147483648", int.MinValue), ("4294967295", uint.MaxValue),
        ("9007199254740993L", 9007199254740993L), ("18446744073709551615UL", ulong.MaxValue),
        ("0 / 0", double.NaN), ("1 / 0", double.PositiveInfinity), ("-1 / 0", double.NegativeInfinity)
    ];

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ModuleNumericPredictionsPreserveDynamicWritesAndEvaluationOrder(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var rate = 1;
            var exact = 1L;
            var mask = 1UL;
            func replace(next) { rate = next; return rate; }
            export func run(value) {
                rate = value;
                exact = value;
                mask = value;
                var pair = rate + rate;
                var sum = rate + 1;
                var product = exact * exact;
                var bits = mask ^ mask;
                var changed = rate + replace(2.5);
                rate += 1;
                return [pair, sum, product, bits, changed, rate];
            }
            """, mode);
        using var scope = domain;
        foreach (var (source, value) in Inputs)
        {
            ScriptDatum[] expected = [ValueOps.Add(value, value), ValueOps.Add(value, 1),
                ValueOps.Multiply(value, value), ValueOps.BitwiseXor(value, value), ValueOps.Add(value, 2.5), 3.5];
            var actual = Snapshot(TestWorkspace.Execute(domain, "run", arguments: [value]));
            var reference = "[" + string.Join(",", Array.ConvertAll(expected, Snapshot)) + "]";
            Assert.True(reference == actual, $"{mode} run({source}) expected={reference} actual={actual}");
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ClosureAndAliasWritesMatchControlFlow(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(value, Boolean detach, int32 stop) {
                var root = { v: 7 };
                var alias = root;
                var cell = 7;
                var hits = 0;
                var write = (x) => { hits++; cell = x; alias.v = x; };
                var makeRead = () => () => [cell, root.v, alias.v, hits];
                var read = makeRead();
                var before = read();
                var caught = null;
                var cleanup = null;
                try {
                    if (detach) alias = { v: 8 };
                    if (stop == 0) throw 'before';
                    write(value);
                    if (stop == 1) throw 'after';
                } catch (err) {
                    caught = read();
                    write('catch');
                } finally {
                    cleanup = read();
                    write(42);
                }
                return [before, caught, cleanup, read()];
            }
            """, mode);
        using var scope = domain;
        foreach (var (source, value) in Inputs)
        foreach (var detach in new[] { false, true })
        for (int stop = 0; stop < 3; stop++)
        {
            // Model snapshots independently of the engine's binding and flow analysis.
            var cell = ScriptDatum.FromNumber(7);
            var root = cell;
            var alias = cell;
            int hits = 0;
            string Read() => $"[{Snapshot(cell)},{Snapshot(root)},{Snapshot(alias)},{Snapshot(ScriptDatum.FromNumber(hits))}]";
            void Write(ScriptDatum x)
            {
                hits++;
                cell = alias = x;
                if (!detach) root = x;
            }

            var before = Read();
            if (detach) alias = ScriptDatum.FromNumber(8);
            if (stop > 0) Write(value);
            var caught = stop < 2 ? Read() : "null";
            if (stop < 2) Write(ScriptDatum.FromString("catch"));
            var cleanup = Read();
            Write(ScriptDatum.FromNumber(42));
            var expected = $"[{before},{caught},{cleanup},{Read()}]";
            var actual = Snapshot(TestWorkspace.Execute(domain, "run", arguments: [value, detach, stop]));
            if (actual != expected)
                Assert.Fail($"{mode} value={source} detach={detach} stop={stop} expected={expected} actual={actual}");
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task CopyChainsKeepPreviousIterationValuesWhenTypesChange(CompilationMode mode)
    {
        const int length = 80;
        var source = new StringBuilder("@module(TEST);\n");
        foreach (var name in new[] { "text", "fraction", "input" })
        {
            source.AppendLine($"export func {name}(int32 count, value) {{");
            for (int i = length - 1; i >= 0; i--) source.AppendLine($"var v{i} = 0;");
            source.AppendLine("for (var i = 0; i < count; i++) {");
            for (int i = length - 1; i > 0; i--) source.AppendLine($"v{i} = (v{i - 1});");
            var seed = name switch { "text" => "'end'", "fraction" => "0.5", _ => "value" };
            source.AppendLine($"v0 = {seed}; }} return v{length - 1} + 1; }}");
        }
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(source.ToString(), mode);
        using var scope = domain;
        foreach (var count in new[] { 0, length - 1, length, length + 1 })
        {
            var reached = count >= length;
            ScriptAssert.Equal(reached ? (object)"end1" : 1, TestWorkspace.Execute(domain, "text", arguments: [count, 0]));
            ScriptAssert.Equal(reached ? 1.5 : 1d, TestWorkspace.Execute(domain, "fraction", arguments: [count, 0]));
            ScriptAssert.Equal(reached ? (object)"x1" : 1,
                TestWorkspace.Execute(domain, "input", arguments: [count, ScriptDatum.FromString("x")]));
        }
    }

    [Fact]
    public async Task DynamicInputsAndSpecializableExpressionsAgree()
    {
        const int seed = 1729;
        var random = new Random(seed);
        var cases = int.Parse(Environment.GetEnvironmentVariable("AURORA_DIFFERENTIAL_CASES") ?? "1024");
        Assert.True(cases > 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        const string header = "@module(TEST); var hits = 0; export func trace() { return hits; }\n";
        const int batch = 64;
        for (var start = 0; start < cases; start += batch * Inputs.Length)
        {
            int count = Math.Min(cases - start, batch * Inputs.Length);
            var pairs = new string[(count + Inputs.Length - 1) / Inputs.Length];
            var source = new StringBuilder(header);
            for (int i = 0; i < pairs.Length; i++)
            {
                var x = Inputs[i % Inputs.Length];
                int k = random.Next(1, 32);
                // Rotate templates across batches so every literal meets every operation.
                int pair = start / Inputs.Length + i;
                string body = ((pair + pair / Inputs.Length) % 12) switch
                {
                    0 => $"return [(x * {k}) | 0, x + y, x - y, -x, x * y, x >> {k}, x >>> {k}, x ^ {k}, ~x, x + (x = 0)];",
                    1 => $"if (y) {{ hits++; x = x + {k}; }} return x;",
                    2 => $"var a = x; y && (hits = hits + {k}) && (a = y); return [x, a];",
                    3 => $"var i = 0; while (i < 3) {{ i++; if (y && i == 2) break; hits++; x = x * {k}; }} return x;",
                    4 => $"var a = {{ v: x }}; var b = a; if (y) {{ b.v = y; hits += {k}; }} return [a.v, x];",
                    5 => $"var f = z => (z * {k}) | 0; return [f(x), f(y)];",
                    6 => $"if (x) hits += {k}; return y as int32;",
                    7 => $"var v = 1; var r = 0; for (var item in [(v = 0), 1]) {{ r = v + {k}; v = x; hits++; }} return [v, r];",
                    8 => $"var c = 0; var b = 0; var a = 0; for (var i = 0; i < 3; i++) {{ c = b; b = a; a = x; hits++; }} return c + {k};",
                    9 => $"var a = x; var b = y; var c = 0; for (var i = 0; i < 4; i++) {{ var t = c; c = b; b = a; a = t; hits++; }} return [a, b, c + {k}];",
                    10 => $"var a = x; var r = (y || x || {k}) && a && y && (a = {k}) && (hits = hits + 1); return [r, a];",
                    _ => $"var read = () => x; if (y) {{ x = y; hits += {k}; }} return read();"
                };
                pairs[i] = $"export func weak{i}(x, y) {{ hits = 0; {body} }}\n" +
                    $"export func fast{i}(y) {{ hits = 0; var x = {x.Source}; {body} }}\n";
                source.Append(pairs[i]);
            }

            var expected = new string[count];
            foreach (var mode in new[] { CompilationMode.Dynamic, CompilationMode.OnlyRun,
#if NET9_0_OR_GREATER
                CompilationMode.Persistence
#endif
            })
            {
                using var workspace = new TestWorkspace();
                var (_, domain) = await workspace.CompileModuleAsync(source.ToString(), mode, cancellationToken: timeout.Token);
                using var lifetime = domain;
                for (int j = 0; j < count; j++)
                {
                    var i = j / Inputs.Length;
                    var x = Inputs[i % Inputs.Length];
                    var y = Inputs[j % Inputs.Length];
                    var weak = Observe(domain, $"weak{i}", x.Value, y.Value);
                    var fast = Observe(domain, $"fast{i}", y.Value);
                    expected[j] ??= weak;
                    if (weak != expected[j] || fast != weak)
                        Assert.Fail($"seed={seed} case={start + j} mode={mode} expected={expected[j]} weak={weak} fast={fast}\n" +
                            $"{header}{pairs[i]}// weak{i}({x.Source}, {y.Source}) vs fast{i}({y.Source})");
                }
            }
        }
    }

    private static string Observe(ScriptDomain domain, string name, params ScriptDatum[] args)
    {
        string result;
        try { result = Snapshot(TestWorkspace.Execute(domain, name, arguments: args)); }
        catch (AuroraRuntimeException e) when (e.Message.StartsWith("Type check failed", StringComparison.Ordinal))
        {
            result = e.Message;
        }
        return result + " hits=" + Snapshot(TestWorkspace.Execute(domain, "trace"));
    }

    private static string Snapshot(ScriptDatum value)
    {
        if (value.Kind == ValueKind.Array)
        {
            var array = (ScriptArray)value.Object;
            var items = new string[array.Length];
            for (int i = 0; i < items.Length; i++) items[i] = Snapshot(array.GetElement(i));
            return "[" + string.Join(",", items) + "]";
        }
        return value.Kind switch
        {
            ValueKind.Null => "null",
            ValueKind.Boolean => value.Boolean.ToString(),
            ValueKind.Number or ValueKind.Int32 => double.IsNaN(value.Number) ? "NaN" : $"number({BitConverter.DoubleToInt64Bits(value.Number):X16})",
            ValueKind.Int64 => $"{value.Int64}L",
            ValueKind.UInt64 => $"{value.UInt64}UL",
            ValueKind.String => $"'{value.String.Value}'",
            _ => throw new InvalidOperationException(value.Kind.ToString())
        };
    }
}
