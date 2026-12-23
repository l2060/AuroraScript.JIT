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
    internal const int Count = 32768;

    public static async Task RunAsync(bool scriptTypes)
    {
        // Keep both processes on the same logical CPU on hybrid Windows machines.
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            var mask = process.ProcessorAffinity;
            process.ProcessorAffinity = mask & -mask;
        }
        if (Unsafe.SizeOf<ScriptDatum>() != 16) throw new InvalidOperationException("Unexpected Datum size");
        if (scriptTypes)
        {
            await CompareScriptTypes();
            return;
        }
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

    private static async Task CompareScriptTypes()
    {
        const string program = """
            @module(PROBE);
            type Point { Number x; Number y; }
            type Wide { Number z; Number y; Number x; }
            native func sum(Point p) Number { return p.x + p.y; }
            export func direct(int32 n) Number {
                var Point p = new Point {x:2,y:3};
                var total = 0;
                for (var i=0; i<n; i++) total+=sum(p);
                return total;
            }
            export func compatible(int32 n) Number {
                var Wide p = new Wide {x:2,y:3,z:7};
                var total = 0;
                for (var i=0; i<n; i++) total+=sum(p);
                return total;
            }
            export func typedWrite(int32 n) Number {
                var Point p = new Point { x:0,y:0 };
                for (var i=0; i<n; i++) p.x = i;
                return p.x;
            }
            export func typedUpdate(int32 n) Number {
                var Point p = new Point { x:-1,y:0 };
                for (var i=0; i<n; i++) p.x += 1;
                return p.x;
            }
            export func dynamicUpdate(int32 n) {
                var p = { x:-1,y:0 };
                for (var i=0; i<n; i++) p.x += 1;
                return p.x;
            }
            export func dynamicWrite(int32 n) {
                var p = { x:0,y:0 };
                for (var i=0; i<n; i++) p.x = i;
                return p.x;
            }
            export func dynamicRead(int32 n) {
                var p = { x:2,y:3 };
                var total = 0;
                for (var i=0; i<n; i++) total+=p.x+p.y;
                return total;
            }
            export func dynamicCreate(int32 n) {
                var p;
                for (var i=0; i<n; i++) p={x:i,y:3};
                return p.x;
            }
            func relay(Number x, Boolean b, String s, Int32Array items) {
                return [x,b,s,items];
            }
            export func dynamicRelay(int32 n) {
                const input = { x:5, ok:true, name:"ok", items:new Int32Array(1) };
                var sum = 0;
                for (var i=0; i<n; i++) {
                    const Number x = input.x;
                    const Boolean ok = input.ok;
                    const String name = input.name;
                    const Int32Array items = input.items;
                    const values = relay(x, ok, name, items);
                    sum += values[0] as Number;
                }
                return sum;
            }
            type Buffers { Int32Array items; Float64Array weights; }
            native func buffers(Int32Array items) Buffers {
                return new Buffers { items:items, weights:new Float64Array(5) };
            }
            export func packedCreate(int32 n) {
                const items = new Int32Array(1);
                var sum = 0;
                for (var i=0; i<n; i++) {
                    const result = buffers(items);
                    sum += result.weights.length;
                }
                return sum;
            }
            native func checkedSum(Number x, int32 y) Number { return x+y; }
            export func checkedCall(int32 n) {
                const input={x:2,y:3};
                var total=0;
                for (var i=0; i<n; i++) total += checkedSum(input.x,input.y);
                return total;
            }
            func selectValue(raw, Boolean b) Number {
                var Number value = raw.x;
                if (b) value = raw.y;
                return value;
            }
            export func branchRelay(int32 n) {
                const input={x:3,y:7};
                var total=0;
                for (var i=0; i<n; i++) total += selectValue(input,(i & 1) == 0);
                return total;
            }
            export func mapReceiver(int32 n) {
                const map = new HashMap();
                map.set(0, 0);
                for (var i=0; i<n; i++) {
                    map.set(0,i);
                    map.set(1,i);
                }
                return map.get(1);
            }
            export func temporaryRead(int32 n) {
                var total=0;
                for (var i=0; i<n; i++) {
                    var [x,y]=[i,i & 7];
                    total += ({a:i,b:i & 3}).b + ([x,y][1] as Number);
                }
                return total;
            }
            export func typedCreate(int32 n) {
                var Point p = null;
                for (var i=0; i<n; i++) p=new Point {x:i,y:3};
                return p.x;
            }
            """;
        var sources = ScriptSources.Memory("mem://types/");
        // Use the equivalent legacy construction syntax when probing an older engine.
        sources.Add("probe.as", typeof(ScriptDatum).Assembly.GetType("AuroraScript.Runtime.ScriptTypeDescriptor") == null
            ? program.Replace("new Point ", "").Replace("new Wide ", "").Replace("new Buffers ", "") : program);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.SourceResolver = sources;
            c.Mode = CompilationMode.OnlyRun;
        }));
        await engine.BuildAsync();
        using var domain = engine.CreateDomain();
        ScriptDatum[] inputs = [ScriptDatum.FromNumber(Count)];
        foreach (var name in new[] { "dynamicRead", "dynamicWrite", "dynamicCreate", "dynamicUpdate",
            "direct", "compatible", "typedWrite", "typedCreate", "typedUpdate", "dynamicRelay", "packedCreate",
            "checkedCall", "branchRelay", "temporaryRead", "mapReceiver" })
            Measure(name, () => domain.Execute("PROBE", name, ScriptObject.Null, inputs).Number,
                name is "dynamicCreate" or "dynamicWrite" or "dynamicUpdate" or "typedCreate" or "typedWrite" or "typedUpdate" or "mapReceiver"
                    ? Count - 1 : Count * 5);
    }

    internal static void Measure(string name, Func<double> work, double expected, int passes = 1)
    {
        if (work() != expected) throw new InvalidOperationException(name);
        var repeats = 0;
        var start = Stopwatch.GetTimestamp();
        do { work(); repeats++; } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 20);

        var times = new double[7];
        var bytes = new long[7];
        for (var i = 0; i < times.Length; i++)
        {
            start = Stopwatch.GetTimestamp();
            double result = 0;
            for (var j = 0; j < repeats; j++) result += work();
            times[i] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / repeats / Count / passes;
            if (result != expected * repeats) throw new InvalidOperationException(name);

            // Timing adapts to throughput. Compare allocations over equal batches
            // so periodic table growth isn't divided by different repeat counts.
            const int allocationRepeats = 16;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            result = 0;
            for (var j = 0; j < allocationRepeats; j++) result += work();
            bytes[i] = (GC.GetAllocatedBytesForCurrentThread() - allocated) / allocationRepeats;
            if (result != expected * allocationRepeats) throw new InvalidOperationException(name);
        }
        Array.Sort(times);
        Array.Sort(bytes);
        Console.WriteLine(JsonSerializer.Serialize(new { name, ns = times[3], bytes = bytes[3], expected }));
    }
}
