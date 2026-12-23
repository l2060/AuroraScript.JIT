using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class NumericContractTests
{
    [Fact]
    public void PublicNumericPredicateDoesNotExposeStorage()
    {
        Assert.NotNull(typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.IsNumeric)));
        Assert.Null(typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.IsNumberStorage)));
    }

    [Fact]
    public void NumericMaskDoesNotAcceptReferencesOrConvertPayloads()
    {
        Assert.Equal(16, Unsafe.SizeOf<ScriptDatum>());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScriptDatum { Kind = ValueKind.Numeric });
        foreach (var x in new[] { ScriptDatum.FromInt32(-7), ScriptDatum.FromNumber(-0d),
            ScriptDatum.NaN, ScriptDatum.FromInt64(long.MinValue), ScriptDatum.FromUInt64(ulong.MaxValue) })
        {
            Assert.True(x.IsNumeric);
            Assert.Equal(x.Kind, ScriptDatum.FromObject(ScriptDatum.ToObject(x)).Kind);
            Assert.Equal(x.Kind, TypeCheckOps.CheckNumber(x).Kind);
        }
        foreach (var x in new[] { ScriptDatum.True, ScriptDatum.Null, ScriptDatum.FromString("1") })
        {
            Assert.False(x.IsNumeric);
            Assert.Throws<AuroraRuntimeException>(() => TypeCheckOps.CheckNumber(x));
        }
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NumberPreservesTagsAndExactIntegerPayloads(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Box { Number value; }
            type Map(Number value) Number;
            func apply(Map map, Number value) Number { return map(value); }
            export func callback(x) { return apply(v => v, x); }
            export func invalid(x) { return apply(v => x, 1); }
            func identity(Number a) Number { return a; }
            native func through(Number a) Number { return a; }
            func step(Number a) { return a + 1; }
            export func direct() {
                return [typeof 1, typeof 1D, typeof 1.2, typeof 1L, typeof 1UL,
                        typeof Number(1), typeof new Number(1), typeof Number.valueOf(1),
                        typeof identity(1), typeof through(1), typeof (1 as int8),
                        typeof (1 as float64), typeof (1 as uint16), typeof (1 as uint32),
                        1 is Number, 1L is Number, 1UL is Number, 1 is float64, 1D is float64,
                        Number.isNumeric(1), Number.isNumeric(null), Number.isNumeric(true), Number.isNumeric("2"),
                        step(9007199254740993L), step(1.25), step(18446744073709551615UL)];
            }
            export func store(x) {
                var Number y = identity(x);
                var box = new Box { value: y };
                box.value = through(y);
                var a = [box.value];
                return a[0];
            }
            export func inspect(x) {
                return [typeof x, x is Number, Number.isNumeric(x), Number.isInteger(x),
                        typeof (x as Number), typeof Number(x), typeof Number.valueOf(x)];
            }
            func offset(Number a) Number { return a + 1; }
            export func increase(x) { return offset(x); }
            export func wrap(uint64 x, int32 y) { return x + y; }
            export func wrapDynamic(x, y) { return x + y; }
            export func match(x) { if (x is Number n) return n; return null; }
            export func decrease(Number x) { return x - 1; }
            export func twice(Number x) { return 2 * x; }
            export func floating(Number x) { return x + 1D; }
            export func replace() { step = x => "updated"; return step(1L); }
            """, mode);
        using var scope = domain;
        ScriptDatum Run(string method, params ScriptDatum[] args) => TestWorkspace.Execute(domain, method, arguments: args);
        ScriptAssert.Equal(new object[] { "int32", "float64", "float64", "int64", "uint64",
            "int32", "int32", "int32", "int32", "int32", "int32", "float64", "int32", "float64",
            true, true, true, false, true, true, false, false, false, 9007199254740994L, 2.25, 0UL }, Run("direct"));
        var wide = ScriptDatum.FromInt64(9007199254740993L);
        foreach (var (datum, name, integer) in new[] {
            (ScriptDatum.FromInt32(3), "int32", true), (ScriptDatum.FromNumber(1.2), "float64", false),
            (wide, "int64", true), (ScriptDatum.FromUInt64(ulong.MaxValue), "uint64", true) })
        {
            var stored = Run("store", datum);
            Assert.Equal(datum.Kind, stored.Kind);
            Assert.Equal(datum.Kind, Run("match", datum).Kind);
            Assert.Equal(datum.Kind, Run("callback", datum).Kind);
            Assert.Equal(datum, Run("callback", datum));
            Assert.Equal(datum, stored);
            ScriptAssert.Equal(new object[] { name, true, true, integer, name, name, name }, Run("inspect", datum));
        }
        foreach (var name in new[] { "wrap", "wrapDynamic" })
        {
            var result = Run(name, ScriptDatum.FromUInt64(0), ScriptDatum.FromInt32(-1));
            Assert.Equal(ValueKind.UInt64, result.Kind);
            Assert.Equal(ulong.MaxValue, result.UInt64);
        }
        Assert.Throws<AuroraRuntimeException>(() => Run("invalid", ScriptDatum.True));
        Assert.Equal(ValueKind.Int64, Run("increase", wide).Kind);
        Assert.Equal(9007199254740994L, Run("increase", wide).Int64);
        Assert.Equal(9007199254740992L, Run("decrease", wide).Int64);
        Assert.Equal(18014398509481986L, Run("twice", wide).Int64);
        Assert.Equal(ValueKind.Number, Run("floating", wide).Kind);
        Assert.Throws<AuroraRuntimeException>(() => Run("increase", ScriptDatum.FromString("123")));
        ScriptAssert.Equal("updated", Run("replace"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task PrimitiveConstantsAndWideLiteralsAreExact(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            const limit = uint64.MAX_VALUE;
            export func limits() {
                return [int8.MIN_VALUE, int8.MAX_VALUE, uint8.MIN_VALUE, uint8.MAX_VALUE,
                    int16.MIN_VALUE, int16.MAX_VALUE, uint16.MIN_VALUE, uint16.MAX_VALUE,
                    int32.MIN_VALUE, int32.MAX_VALUE, uint32.MIN_VALUE, uint32.MAX_VALUE,
                    int64.MIN_VALUE, int64.MAX_VALUE, uint64.MIN_VALUE, limit,
                    float64.MIN_VALUE, float64.MAX_VALUE, float64.MIN_POSITIVE_VALUE, float64.EPSILON,
                    float64.MIN_SAFE_INTEGER, float64.MAX_SAFE_INTEGER, Number.isNaN(float64.NaN),
                    Number.isInfinity(float64.POSITIVE_INFINITY), typeof int32.MAX_VALUE, typeof float64.MAX_SAFE_INTEGER];
            }
            export func defaults(Number a = 9007199254740993L, float64 b = 1L, int8 c = 127L) {
                return [typeof a, typeof b, typeof c, a, b, c];
            }
            export func wide() {
                return [9007199254740993, -9223372036854775808, 18446744073709551615,
                    Number("9007199254740993"), Number("18446744073709551615"),
                    Number.parseInt("9007199254740993"), Number.parseInt("18446744073709551615")];
            }
            export func shadow() { const int8 = { MAX_VALUE: 42 }; return int8.MAX_VALUE; }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { -128, 127, 0, 255, -32768, 32767, 0, 65535, int.MinValue, int.MaxValue,
            0, (double)uint.MaxValue, long.MinValue, long.MaxValue, 0UL, ulong.MaxValue, double.MinValue, double.MaxValue,
            double.Epsilon, Math.BitIncrement(1d) - 1d, -9_007_199_254_740_991d, 9_007_199_254_740_991d,
            true, true, "int32", "float64" },
            TestWorkspace.Execute(domain, "limits"));
        ScriptAssert.Equal(new object[] { 9007199254740993L, long.MinValue, ulong.MaxValue, 9007199254740993L, ulong.MaxValue, 9007199254740993L, ulong.MaxValue },
            TestWorkspace.Execute(domain, "wide"));
        ScriptAssert.Equal(42, TestWorkspace.Execute(domain, "shadow"));
        ScriptAssert.Equal(new object[] { "int64", "float64", "int32", 9007199254740993L, 1d, 127 },
            TestWorkspace.Execute(domain, "defaults"));
        var values = (AuroraScript.Runtime.Types.ScriptArray)TestWorkspace.Execute(domain, "wide").Object;
        for (var i = 0; i < values.Length; i++)
            Assert.Equal(i is 2 or 4 or 6 ? ValueKind.UInt64 : ValueKind.Int64, values.GetElement(i).Kind);
    }

    [Theory]
    [InlineData("int8.MAX_VALUE = 0;")]
    [InlineData("uint64.MIN_VALUE++;")]
    [InlineData("float64.EPSILON += 1;")]
    [InlineData("return 18446744073709551616;")]
    [InlineData("return -9223372036854775809;")]
    public async Task RejectsInvalidConstants(string statement)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); export func run() { " + statement + " }"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task NativeNumericArgumentsAreCheckedAfterEvaluation(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            var hits = 0;
            native func mix(float64 a, int32 b, int8 c) float64 { return a + b + c; }
            export func typed(Number a, Number b, Number c) { return mix(a, b, c); }
            export func dynamic(a, b, c) { return mix(a, b, c); }
            export func host(a, b, c) { return Vec2.mixNumeric(a, b, c); }
            export func effects(x) { hits = 0; return mix(x, ++hits, ++hits); }
            export func hostEffects(x) { hits = 0; return Vec2.mixNumeric(x, ++hits, ++hits); }
            export func observed() { return hits; }
            export func explicit(x) { return (float64)x; }
            """, mode, nativeTypes: true);
        using var scope = domain;
        ScriptDatum Run(string method, params ScriptDatum[] args) => TestWorkspace.Execute(domain, method, arguments: args);
        var wide = ScriptDatum.FromInt64(9007199254740993L);
        var one = ScriptDatum.FromInt32(1);
        foreach (var name in new[] { "typed", "dynamic", "host" })
        {
            ScriptAssert.Equal(5.25, Run(name, ScriptDatum.FromNumber(1.25), ScriptDatum.FromUInt64(5), ScriptDatum.FromInt64(-1)));
            ScriptAssert.Equal(9007199254740992d, Run(name, ScriptDatum.FromInt64(9007199254740992L), one, ScriptDatum.FromInt32(0)));
            Assert.Throws<AuroraRuntimeException>(() => Run(name, wide, one, one));
            Assert.Throws<AuroraRuntimeException>(() => Run(name, one, ScriptDatum.FromNumber(1.25), one));
            Assert.Throws<AuroraRuntimeException>(() => Run(name, one, one, ScriptDatum.FromInt64(128)));
        }
        foreach (var name in new[] { "effects", "hostEffects" })
        {
            Assert.Throws<AuroraRuntimeException>(() => Run(name, wide));
            ScriptAssert.Equal(2, Run("observed"));
        }
        Assert.Equal(ValueKind.Number, Run("explicit", wide).Kind);
        ScriptAssert.Equal(9007199254740992d, Run("explicit", wide));
    }
}
