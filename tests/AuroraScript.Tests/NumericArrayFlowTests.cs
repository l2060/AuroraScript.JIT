using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class NumericArrayFlowTests
{
    private const string Source = """
        @module(TEST);
        export func series(n = 5) {
            var a = Array.withCapacity(n);
            for (var i = 0; i < n; i++) a.push(i);
            var total = 0;
            for (var j = 0; j < a.length; j++) total = total + a[j];
            return total;
        }
        export func counted(int32 n) {
            var a = [];
            var last = 0;
            for (var i = 0; i < n; i++) last = a.push(i);
            var total = 0;
            for (var j = 0; j < a.length; j++) {
                if (j == 0) a.push(10);
                total += a[j];
            }
            return [total, last, a.length];
        }
        export func literal() {
            var Array a = [1, 2.5, 3];
            var len = a.length;
            a.push(10);
            var total = 0;
            for (var i = 0; i < len; i++) total += a[i];
            return total;
        }
        export func conditional(flag) {
            var a = Array.withCapacity(1);
            a.push(1);
            if (flag) a.push(2.5);
            var s = 0;
            for (var k = 0; k < a.length; k++) s += a[k];
            return s;
        }
        export func escaped() {
            var a = [];
            a.push(2);
            var alias = a;
            alias.push('x');
            var s = 0;
            for (var k = 0; k < a.length; k++) s += a[k];
            return s;
        }
        export func captured() {
            var a = [];
            a.push(2);
            func change() { a.push('x'); }
            change();
            var s = 0;
            for (var k = 0; k < a.length; k++) s += a[k];
            return s;
        }
        export func mixed(v) {
            var a = [];
            a.push(2);
            a.push(v);
            var s = 0;
            for (var k = 0; k < a.length; k++) s += a[k];
            return s;
        }
        export func sparse() {
            var a = [];
            a.push(2);
            a[3] = 4;
            var b = [];
            for (var k = 0; k < a.length; k++) b.push(a[k]);
            return b;
        }
        export func changed() {
            var a = [];
            a.push(2);
            for (var k = 0; k < a.length; k++) {
                k++;
                return a[k];
            }
            return 42;
        }
        export func shrink() {
            var a = [];
            a.push(2);
            for (var k = 0; k < a.length; k++) {
                a.length = 0;
                return a[k];
            }
            return 42;
        }
        export func negative() {
            var a = [];
            a.push(2);
            var s = 0;
            for (var k = -1; k < a.length; k++) s += a[k];
            return s;
        }
        export func update() {
            var a = [];
            a.push(2);
            var s = 0;
            for (var k = 0; k < a.length; k++) { a[k]++; s += a[k]; }
            return s;
        }
        export func publish(n) {
            var a = Array.withCapacity(n);
            a.push(1);
            return a;
        }
        export func mutable(n) {
            var hits = 0;
            for (var i = 0; i < n; i++) { hits++; n = 1; }
            return hits;
        }
        export func closure(n) {
            func stop() { n = 1; }
            var hits = 0;
            for (var i = 0; i < n; i++) { hits++; stop(); }
            return hits;
        }
        export func signed(v) {
            var cached = v < 0;
            var a = new Int64Array(1);
            a[0] = v;
            return a[0];
        }
        export func unsigned(v) {
            var cached = v > 0;
            var a = new UInt64Array(1);
            a[0] = v;
            return a[0];
        }
        export func nested() {
            var a = [];
            var b = [];
            a.push(1);
            b.push(2);
            var total = 0;
            for (var i = 0; i < a.length; i++) {
                for (var j = 0; j < b.length; j++) {
                    if (i == 0) a.push(3);
                    total += a[i] * b[j];
                }
            }
            return total;
        }
        export func negativeZero(Number v) {
            var a = [];
            a.push(v);
            for (var j = 0; j < a.length; j++) return a[j];
            return 1;
        }
        export func bounds(n, Number x) {
            var result = 0;
            while (x < n) { result += 1; break; }
            while (x <= n) { result += 2; break; }
            while (n < x) { result += 4; break; }
            while (n <= x) { result += 8; break; }
            while (x > n) { result += 16; break; }
            while (x >= n) { result += 32; break; }
            while (n > x) { result += 64; break; }
            while (n >= x) { result += 128; break; }
            return result;
        }
        """;

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task StorageAndLoopBoundsRespectDynamicSemantics(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(Source, mode);
        using var scope = domain;
        ScriptDatum Run(string name, params ScriptDatum[] args) => TestWorkspace.Execute(domain, name, arguments: args);
        ScriptAssert.Equal(10, Run("series"));
        ScriptAssert.Equal(8, Run("nested"));
        ScriptAssert.Equal(6.5, Run("literal"));
        Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(Run("negativeZero", ScriptDatum.FromNumber(-0.0)).Number));
        Assert.Equal(long.MaxValue, Run("signed", ScriptDatum.FromInt64(long.MaxValue)).Int64);
        Assert.Equal(ulong.MaxValue, Run("unsigned", ScriptDatum.FromUInt64(ulong.MaxValue)).UInt64);
        Assert.Throws<AuroraRuntimeException>(() => Run("signed", ScriptDatum.FromString("3")));
        Assert.Throws<AuroraRuntimeException>(() => Run("unsigned", ScriptDatum.True));
        ScriptAssert.Equal(new object[] { 20, 5, 6 }, Run("counted", 5));
        ScriptAssert.Equal(new object[] { 0, 0, 0 }, Run("counted", 0));
        ScriptAssert.Equal(3.5, Run("conditional", ScriptDatum.True));
        ScriptAssert.Equal(1, Run("conditional", ScriptDatum.False));
        ScriptAssert.Equal("2x", Run("escaped"));
        ScriptAssert.Equal("2x", Run("captured"));
        ScriptAssert.Equal("2x", Run("mixed", ScriptDatum.FromString("x")));
        ScriptAssert.Equal(new object?[] { 2, null, null, 4 }, Run("sparse"));
        ScriptAssert.Equal(null, Run("changed"));
        ScriptAssert.Equal(null, Run("shrink"));
        ScriptAssert.Equal(4, Run("negative"));
        ScriptAssert.Equal(3, Run("update"));
        ScriptAssert.Equal(1, Run("mutable", 9));
        ScriptAssert.Equal(1, Run("closure", 9));
        Assert.Throws<AuroraRuntimeException>(() => Run("series", ScriptDatum.FromNumber(double.PositiveInfinity)));
        foreach (var n in new ScriptDatum[] { default, ScriptDatum.False, ScriptDatum.True, -1, 0, 1, 2.75,
                     ScriptDatum.FromNumber(double.NaN), ScriptDatum.FromString("6"), ScriptDatum.FromString("bad"),
                     ScriptDatum.FromString("3.75"), ScriptDatum.FromInt64(7), ScriptDatum.FromUInt64(8), 10000 })
        {
            double expected = 0;
            for (double i = 0; ValueOps.CompareDatumNumber(n, i) > 0; i++) expected += i;
            ScriptAssert.Equal(expected, Run("series", n));
        }
        foreach (var n in new ScriptDatum[] { default, ScriptDatum.True, ScriptDatum.FromString("bad"),
                     ScriptDatum.FromString("1.5"), ScriptDatum.FromNumber(double.NaN),
                     ScriptDatum.FromNumber(double.PositiveInfinity), ScriptDatum.FromNumber(double.NegativeInfinity),
                     ScriptDatum.FromInt64(long.MinValue), ScriptDatum.FromInt64(long.MaxValue),
                     ScriptDatum.FromInt64(-9007199254740993), ScriptDatum.FromInt64(9007199254740993),
                     ScriptDatum.FromUInt64(9007199254740995), ScriptDatum.FromUInt64(ulong.MaxValue) })
        {
            ScriptDatum.TryToNumber(n, out var rounded);
            foreach (var x in new[] { rounded, Math.BitIncrement(rounded), Math.BitDecrement(rounded), 0d, double.NaN })
            {
                var cmp = ValueOps.CompareDatumNumber(n, x);
                var mask = (cmp > 0 ? 65 : 0) | (cmp >= 0 ? 130 : 0) |
                           (cmp < 0 ? 20 : 0) | (cmp <= 0 ? 40 : 0);
                ScriptAssert.Equal(mask, Run("bounds", n, ScriptDatum.FromNumber(x)));
            }
        }
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            List<MethodBase> Calls(string name) => IlReader.GetCalls(methods.Single(m => m.Name == name + "$typed"));
            var calls = Calls("series");
            Assert.Single(calls.Where(m => m.Name == nameof(ValueOps.GetComparisonBound)));
            Assert.Contains(calls, m => m.DeclaringType == typeof(List<double>) && m.Name == "Add");
            Assert.Contains(Calls("counted"), m => m.DeclaringType == typeof(List<int>) && m.Name == "Add");
            Assert.DoesNotContain(calls, m => m.Name is "AddSlow" or "TryToNumber" or "ToArithmeticNumber"
                or "CheckNativeReceiver" or "CheckArrayValue" or "InvokeProperty1" or "CompareDatumNumber"
                || m.DeclaringType == typeof(ValueOps) && m.Name == "Add");
            Assert.Contains(calls, m => m.DeclaringType == typeof(Span<double>) && m.Name == "get_Item");
            Assert.DoesNotContain(Calls("counted"), m => m.DeclaringType == typeof(Span<int>));
            Assert.Contains(Calls("literal"), m => m.DeclaringType == typeof(List<double>));
            var publish = Calls("publish");
            Assert.Contains(publish, m => m.Name == nameof(ScriptArray.CreateEmptyWithCapacity) &&
                m.GetParameters()[0].ParameterType == typeof(ScriptDatum));
            Assert.DoesNotContain(publish, m => m.Name is "CheckNativeReceiver" or "InvokeProperty1");
            foreach (var name in new[] { "escaped", "captured", "mixed", "changed", "shrink", "negative", "sparse", "update" })
                Assert.DoesNotContain(Calls(name), m => m.DeclaringType == typeof(List<int>) || m.DeclaringType == typeof(List<double>));
            foreach (var name in new[] { "mutable", "closure" })
                Assert.DoesNotContain(Calls(name), m => m.Name == nameof(ValueOps.GetComparisonBound));
        }
#endif
    }
}
