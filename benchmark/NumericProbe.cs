using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Source;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using static AuroraBenchmark.DatumProbe;

namespace AuroraBenchmark;

[NativeType("NumericHost")]
public sealed partial class NumericHost : ScriptObject
{
    [Export("mix")]
    public static double Mix(double a, [AuroraParam(MatchLevel.Exact)] int b, sbyte c) => a + b + c;
}

internal static class NumericProbe
{
    private static void PinProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            var mask = process.ProcessorAffinity;
            process.ProcessorAffinity = mask & -mask;
        }
    }

    public static async Task RunBinaryAsync(bool expressionBody)
    {
        PinProcess();
        var sources = ScriptSources.Memory("mem://binary/");
        var body = expressionBody ? "=> a + b;" : "{ return a + b; }";
        var script = new System.Text.StringBuilder("@module(PROBE);\n");
        var cases = new[] { ("untyped", ""), ("numeric", "Number "), ("typed", "int32 ") };
        foreach (var (name, type) in cases)
        {
            script.AppendLine($"func {name}({type}a, {type}b) {body}");
            script.AppendLine($$"""
                export func {{name}}Direct(int32 n, Array items) {
                    var s = 0D;
                    for (var i=0; i<n; i++) s += {{name}}(i, 1);
                    return s;
                }
                export func {{name}}Array(int32 n, Array items) {
                    var s = 0D;
                    for (var i=0; i<n; i++) s += {{name}}(items[i], 1);
                    return s;
                }
                """);
        }
        sources.Add("probe.as", script.ToString());
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.SourceResolver = sources;
            c.Mode = CompilationMode.OnlyRun;
        }));
        await engine.BuildAsync();
        using var domain = engine.CreateDomain();
        var data = new ScriptArray(Count);
        for (var i = 0; i < Count; i++) data[i] = ScriptDatum.FromInt32(i);
        ScriptDatum[] args = [ScriptDatum.FromInt32(Count), ScriptDatum.FromArray(data)];
        foreach (var (name, _) in cases)
        foreach (var method in new[] { name + "Direct", name + "Array" })
        {
            Measure(method, () =>
            {
                var value = domain.Execute("PROBE", method, ScriptObject.Null, args);
                if (!ScriptDatum.TryToNumber(value, out var result)) throw new InvalidOperationException(method);
                return result;
            }, (double)Count * (Count + 1) / 2);
        }
    }

    public static async Task RunAsync()
    {
        PinProcess();
        // The old runtime has no Number.isNumeric and only admits doubles at Number boundaries.
        var unified = typeof(ScriptDatum).GetProperty("IsNumeric") != null;
        var predicate = unified ? "Number.isNumeric(x)" : "x is Number || typeof x == 'int64' || typeof x == 'uint64'";
        var sources = ScriptSources.Memory("mem://numeric/");
        sources.Add("probe.as", $$"""
            @module(PROBE);
            type Box { Number value; }
            func step(Number x) Number { return x + 1; }
            func wide({{(unified ? "Number" : "int64")}} x) { return x + {{(unified ? "1" : "1L")}}; }
            native func widen(uint8 x) uint16 { return x + x; }
            export func classify(int32 n, Array items) {
                var count = 0;
                for (var i=0; i<n; i++) {
                    var x = items[i];
                    if ({{predicate}}) count++;
                }
                return count;
            }
            export func integerTest(int32 n, Array items) {
                var count=0;
                for (var i=0; i<n; i++) if (Number.isInteger(items[i])) count++;
                return count;
            }
            export func checked(int32 n, Array items) {
                var s = 0D;
                for (var i=0; i<n; i++) s += step(items[i]);
                return s;
            }
            export func direct(int32 n) {
                var s = 0D;
                for (var i=0; i<n; i++) s += step(i + 0.5);
                return s;
            }
            export func exact(int32 n) {
                var x = 9007199254740993L;
                for (var i=0; i<n; i++) x = wide(x);
                return x - 9007199254740993L;
            }
            export func narrow(int32 n) {
                var s = 0;
                for (var i=0; i<n; i++) s += widen(i & 255);
                return s;
            }
            export func host(int32 n) {
                var s = 0D;
                for (var i=0; i<n; i++) s += NumericHost.mix(0.5,i,i & 127);
                return s;
            }
            export func hostDynamic(int32 n, Array items) {
                var s = 0D;
                for (var i=0; i<n; i++) s += NumericHost.mix(0.5,i,items[i]);
                return s;
            }
            export func fields(int32 n) {
                var Box b = new Box {value:0.5};
                for (var i=0; i<n; i++) b.value += 1;
                return b.value;
            }
            export func packed(int32 n, Int32Array items) {
                var s = 0;
                for (var i=0; i<n; i++) { items[i] = i; s += items[i]; }
                return s;
            }
            export func integer(int32 n) {
                var s = 0;
                for (var i=0; i<n; i++) s += i;
                return s;
            }
            export func mixed(int32 n, Array items) {
                var s = 0D;
                for (var i=0; i<n; i++) s += items[i] + 0.5;
                return s;
            }
            """);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.SourceResolver = sources;
            c.Mode = CompilationMode.OnlyRun;
            c.WithNativeTypes(typeof(NumericHost));
        }));
        await engine.BuildAsync();
        using var domain = engine.CreateDomain();
        var data = new ScriptArray(Count);
        ScriptDatum[] args = [ScriptDatum.FromNumber(Count), ScriptDatum.FromArray(data)];
        void Case(string name, double expected, string method = null)
        {
            Measure(name, () =>
            {
                var d = domain.Execute("PROBE", method ?? name, ScriptObject.Null, args);
                if (name == "exact" && d.Kind != ValueKind.Int64) throw new InvalidOperationException(name);
                if (!ScriptDatum.TryToNumber(d, out var result)) throw new InvalidOperationException(name);
                return result;
            }, expected);
        }
        const double sum = (double)Count * (Count-1) / 2;
        for (var i=0; i<Count; i++) data[i] = ScriptDatum.FromNumber((double)(i & 127));
        Case("isDouble", Count, "classify");
        Case("integerTest", Count);
        Case("checked", 64.5 * Count);
        Case("hostDynamic", sum + 64 * Count);
        var random = new Random(42);
        for (var i=0; i<Count; i++)
            data[i] = random.Next(3) switch
            {
                0 => ScriptDatum.FromNumber((double)i),
                1 => ScriptDatum.FromInt64(i),
                _ => ScriptDatum.FromUInt64((ulong)i)
            };
        Case("isNumeric", Count, "classify");
        Case("mixed", sum + 0.5 * Count);
        for (var i=0; i<Count; i+=4) { data[i] = ScriptDatum.Null; data[i+1] = ScriptDatum.True; }
        Case("heterogeneous", Count / 2, "classify");
        args[1] = ScriptDatum.FromObject(new ScriptInt32Array(Count));
        Case("packed", sum);
        args = [args[0]];
        Case("integer", sum);
        Case("direct", sum + 1.5 * Count);
        Case("exact", Count);
        Case("narrow", 255D * Count);
        Case("host", sum + 64 * Count);
        Case("fields", Count + 0.5);
    }
}
