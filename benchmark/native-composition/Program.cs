using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace NativeComposition;

public sealed class Control
{
    public double X;
    public double Y = 2;
}

[NativeType("Legacy")]
public sealed partial class Legacy : ScriptObject
{
    public Legacy() : base(NativePrototype) { }
    [Export("x")] public double X;
    [Export("y")] public double Y = 2;
    [Export("shift")] public Legacy Shift(double n) { X += n; return this; }
}

[NativeType("Plain")]
public sealed partial class Plain
{
    [Export("x")] public double X;
    [Export("y")] public double Y = 2;
    [Export("shift")] public Plain Shift(double n) { X += n; return this; }
}

[NativeType("Extensible")]
public sealed partial class Extensible : IDynamicExtensible
{
    [Export("x")] public double X;
    [Export("y")] public double Y = 2;
    [Export("shift")] public Extensible Shift(double n) { X += n; return this; }
}

internal static class Program
{
    private const int Count = 32768;

    public static async Task Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            var mask = process.ProcessorAffinity;
            process.ProcessorAffinity = mask & -mask;
        }
        if (Unsafe.SizeOf<ScriptDatum>() != 16) throw new InvalidOperationException("Unexpected datum size");

        var sources = ScriptSources.Memory("mem://composition/");
        var names = new[] { "Legacy", "Plain", "Extensible" };
        foreach (var name in names)
        {
            var source = """
                @module(POINT);
                export native func echo(POINT p) POINT { return p; }
                export native func field(POINT p, int32 n) Number {
                    p.x = 0;
                    for (var i = 0; i < n; i++) p.x += p.y;
                    return p.x;
                }
                export native func method(POINT p, int32 n) Number {
                    p.x = 0;
                    for (var i = 0; i < n; i++) p.shift(2);
                    return p.x;
                }
                export native func chain(POINT p, int32 n) Number {
                    p.x = 0;
                    for (var i = 0; i < n; i++) p.shift(1).shift(2);
                    return p.x;
                }
                """;
            if (name != "Plain") source += """

                export func first(Array items, int32 n, int32 step) {
                    for (var i = 0; i < n; i += step) {
                        var POINT p = items[i];
                        p.combo = i;
                    }
                    return items[n - step].combo;
                }
                export func read(POINT p, int32 n) {
                    p.combo = 5;
                    var total = 0;
                    for (var i = 0; i < n; i++) total += p.combo as Number;
                    return total;
                }
                export func update(POINT p, int32 n) {
                    p.combo = 0;
                    for (var i = 0; i < n; i++) p.combo += 1;
                    return p.combo;
                }
                export func miss(POINT p, int32 n) {
                    p.combo = 1;
                    var hits = 0;
                    for (var i = 0; i < n; i++) if (p.absent == null) hits++;
                    return hits;
                }
                """;
            sources.Add(name + ".as", source.Replace("POINT", name));
        }

        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = CompilationMode.OnlyRun;
            c.SourceResolver = sources;
            c.AddNativeType<Legacy>().AddNativeType<Plain>().AddNativeType<Extensible>();
        }));
        await engine.BuildAsync();
        using var domain = engine.CreateDomain();
        Console.WriteLine("type,operation,nsPerItem,bytesPerItem");
        // Pass the three module names in the desired order to balance process warm-up.
        var order = args.Length == 0 ? names : args;
        if (order.Length != names.Length || !names.All(order.Contains))
            throw new ArgumentException("Specify Legacy, Plain and Extensible once each.");
        Create("Control", static () => new Control());
        foreach (var name in order)
        {
            if (name == "Legacy") Run(name, static () => new Legacy());
            if (name == "Plain") Run(name, static () => new Plain());
            if (name == "Extensible") Run(name, static () => new Extensible());
        }

        void Run(string name, Func<object> factory)
        {
            Create(name, factory);
            var point = factory();
            var target = engine.ToNativeDatum(point);
            var n = ScriptDatum.FromNumber(Count);
            Measure(name, "datum", () =>
            {
                var hits = 0;
                for (var i = 0; i < Count; i++)
                {
                    var value = engine.ToNativeDatum(point);
                    var back = value.TryGetNative<object>(out var host) ? host : value.Object;
                    if (ReferenceEquals(back, point)) hits++;
                }
                return hits;
            }, Count);
            Measure(name, "entry", () =>
            {
                var hits = 0;
                for (var i = 0; i < Count; i++)
                    if (domain.Execute(name, "echo", target).Equals(target)) hits++;
                return hits;
            }, Count);
            foreach (var operation in new[] { "field", "method", "chain" })
                Measure(name, operation, () => domain.Execute(name, operation, target, n).Number,
                    Count * (operation == "chain" ? 3 : 2));
            if (name == "Plain") return;

            var items = new ScriptArray(Count);
            var array = ScriptDatum.FromArray(items);
            foreach (var stride in new[] { 8, 1 })
            {
                var step = ScriptDatum.FromNumber(stride);
                Measure(name, stride == 8 ? "first12.5%" : "first100%",
                    () => domain.Execute(name, "first", array, n, step).Number, Count - stride, () =>
                    {
                        for (var i = 0; i < Count; i++)
                            items.SetElement(i, engine.ToNativeDatum(factory()));
                    });
            }
            foreach (var operation in new[] { "read", "update", "miss" })
                Measure(name, operation, () => domain.Execute(name, operation, target, n).Number,
                    operation == "read" ? 5 * Count : Count);
        }
    }

    private static void Create(string name, Func<object> factory)
    {
        GC.Collect();
        var items = new object[Count];
        Measure(name, "create", () =>
        {
            for (var i = 0; i < items.Length; i++) items[i] = factory();
            return items[^1] != null && items[0] != items[^1] ? 1 : 0;
        }, 1);
        GC.KeepAlive(items);
    }

    private static void Measure(string name, string operation, Func<double> run, double expected, Action prepare = null)
    {
        var times = new double[7];
        var bytes = new long[7];
        // Creating fresh instances touches new GC segments in the first batches.
        var warmups = operation == "create" ? 32 : 6;
        for (var i = -warmups; i < times.Length; i++)
        {
            prepare?.Invoke();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var result = run();
            var elapsed = Stopwatch.GetElapsedTime(start);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (result != expected) throw new InvalidOperationException($"{name}.{operation} returned {result}, expected {expected}.");
            if (i < 0) continue;
            times[i] = elapsed.TotalNanoseconds / Count;
            bytes[i] = allocated;
        }
        Array.Sort(times);
        Array.Sort(bytes);
        Console.WriteLine(FormattableString.Invariant($"{name},{operation},{times[3]:F3},{(double)bytes[3] / Count:F3}"));
    }
}
