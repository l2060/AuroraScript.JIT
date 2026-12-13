using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Source;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace AuroraBenchmark;

// Run the same workload in separate processes so each can load a different runtime DLL.
internal static class DatumProbe
{
    private const int Count = 32768;

    public static async Task RunAsync()
    {
        // Keep both processes on the same logical CPU on hybrid Windows machines.
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            var mask = process.ProcessorAffinity;
            process.ProcessorAffinity = mask & -mask;
        }
        if (Unsafe.SizeOf<ScriptDatum>() != 16) throw new InvalidOperationException("Unexpected Datum size");
        var sources = ScriptSources.Memory("mem://datum/");
        sources.Add("probe.as", """
            @module(PROBE);
            export func fill(Array a, int32 n) Number {
                for (var i=0; i<n; i++) a[i]=i*1.5;
                return a[n-1] as Number;
            }
            export func sum(Array a, int32 n) Number {
                var total=0;
                for (var i=0; i<n; i++) total+=a[i] as Number;
                return total;
            }
            export func write(a, int32 n) {
                for (var i=0; i<n; i++) a[i]=i;
                return a[n-1];
            }
            export func read(a, int32 n) {
                var sum=0;
                for (var i=0; i<n; i++) sum+=a[i];
                return sum;
            }
            """);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.SourceResolver = sources;
            c.Mode = CompilationMode.OnlyRun;
        }));
        await engine.BuildAsync();
        using var domain = engine.CreateDomain();
        var array = new ScriptArray(Count);
        ScriptDatum[] inputs = [ScriptDatum.FromArray(array), ScriptDatum.FromNumber(Count)];
        double Run(string name) => domain.Execute("PROBE", name, ScriptObject.Null, inputs).Number;

        Measure("ArrayFill", () => Run("fill"), (Count - 1) * 1.5);
        Measure("DynamicWrite", () => Run("write"), Count - 1);
        Measure("ArrayRead", () => Run("sum"), Count * (Count - 1) / 2);
        Measure("DynamicRead", () => Run("read"), Count * (Count - 1) / 2);
        inputs[0] = ScriptDatum.FromObject(new ScriptFloat64Array(Count));
        Measure("PackedWrite", () => Run("write"), Count - 1);
        Measure("PackedRead", () => Run("read"), Count * (Count - 1) / 2);

        var slots = new ScriptDatum[Count];
        var random = new Random(42);
        for (var i = 0; i < Count; i++)
            slots[i] = random.Next(2) == 0 ? ScriptDatum.FromNumber(i) : ScriptDatum.FromString("text");
        inputs[0] = ScriptDatum.FromArray(array);
        Measure("MixedThenFill", () =>
        {
            for (var i = 0; i < Count; i++) array[i] = slots[i];
            return Run("fill");
        }, (Count - 1) * 1.5, 2);
        Measure("CreateNumber", () =>
        {
            for (var i = 0; i < Count; i++) slots[i] = ScriptDatum.FromNumber(i);
            return slots[^1].Number;
        }, Count - 1);
        Measure("ReuseNumber", () =>
        {
            for (var i = 0; i < Count; i++) ScriptDatum.WriteAsNumber(ref slots[i], i * 1.5);
            return slots[^1].Number;
        }, (Count - 1) * 1.5);
    }

    private static void Measure(string name, Func<double> work, double expected, int passes = 1)
    {
        if (work() != expected) throw new InvalidOperationException(name);
        var repeats = 0;
        var start = Stopwatch.GetTimestamp();
        do { work(); repeats++; } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 20);

        var times = new double[7];
        var bytes = new long[7];
        for (var i = 0; i < times.Length; i++)
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            start = Stopwatch.GetTimestamp();
            double result = 0;
            for (var j = 0; j < repeats; j++) result += work();
            times[i] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / repeats / Count / passes;
            bytes[i] = (GC.GetAllocatedBytesForCurrentThread() - allocated) / repeats;
            if (result != expected * repeats) throw new InvalidOperationException(name);
        }
        Array.Sort(times);
        Array.Sort(bytes);
        Console.WriteLine(JsonSerializer.Serialize(new { name, ns = times[3], bytes = bytes[3] }));
    }
}
