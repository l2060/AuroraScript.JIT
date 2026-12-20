using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AuroraBenchmark;

internal static class ContextPoolProbe
{
    public static async Task RunAsync()
    {
        var source = ScriptSources.Memory("mem://context/");
        source.Add("global.as", "@global(); declare func HOST_ECHO(x);");
        source.Add("test.as", """
            @module(TEST);
            export func echo(x) { return x; }
            export func reenter(x) { return HOST_ECHO(x); }
            """);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = CompilationMode.OnlyRun;
            c.SourceResolver = source;
        }));
        await engine.BuildAsync();

        var symbol = new ScriptMethodSymbol("TEST", "echo");
        ScriptMethod bound = null;
        void Install(ScriptGlobal global) => global.Define("HOST_ECHO", ScriptDatum.FromBonding(
            (ScriptContext _, ScriptObject self, Span<ScriptDatum> args, ref ScriptDatum result) =>
                result = bound.Invoke(args)));
        using var domain = engine.CreateDomain(Install);
        using var second = engine.CreateDomain(Install);
        bound = domain.BindMethod(symbol);
        var reenter = domain.BindMethod("TEST", "reenter");
        var detached = domain.GetMethod("TEST", "echo");

        // Warm the runtime and the calling loop before the shorter parallel batches.
        using var process = Process.GetCurrentProcess();
        var mask = OperatingSystem.IsWindows() ? process.ProcessorAffinity : 0;
        if (OperatingSystem.IsWindows()) process.ProcessorAffinity = mask & -mask;
        Measure(1);
        if (OperatingSystem.IsWindows()) process.ProcessorAffinity = (mask & 0x55) == 0x55 ? 0x55 : mask;
        Measure(4);

        void Measure(int workers)
        {
            const int rounds = 9;
            int iterations = workers == 1 ? 120_000 : 40_000;
            string[] names = ["Execute", "Bound", "Exclusive", "Detached", "Alternating", "Reentrant"];
            int cases = workers == 1 ? names.Length : 3;
            using var start = new Barrier(workers);
            var times = new double[cases, workers * rounds];
            var bytes = new long[cases, workers * rounds];

            void Run(int id)
            {
                var context = new ScriptContext(domain);
                ScriptDatum[] args = [ScriptDatum.FromNumber(id + 1)];
                for (int round = -10; round < rounds; round++)
                for (int offset = 0; offset < cases; offset++)
                {
                    int mode = (round + 10 + offset) % cases;
                    double sum = 0;
                    start.SignalAndWait();
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    long t = Stopwatch.GetTimestamp();
                    switch (mode)
                    {
                        case 0:
                            for (int i = 0; i < iterations; i++) sum += domain.Execute(symbol, args.AsSpan()).Number;
                            break;
                        case 1:
                            for (int i = 0; i < iterations; i++) sum += bound.Invoke(args.AsSpan()).Number;
                            break;
                        case 2:
                            for (int i = 0; i < iterations; i++) sum += bound.Invoke(context, args).Number;
                            break;
                        case 3:
                            for (int i = 0; i < iterations; i++) sum += detached.InvokeClrDetached(args.AsSpan()).Number;
                            break;
                        case 4:
                            for (int i = 0; i < iterations; i++) sum += ((i & 1) == 0 ? domain : second).Execute(symbol, args.AsSpan()).Number;
                            break;
                        case 5:
                            for (int i = 0; i < iterations; i++) sum += reenter.Invoke(args.AsSpan()).Number;
                            break;
                    }
                    double ns = Stopwatch.GetElapsedTime(t).TotalNanoseconds / iterations;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (sum != iterations * (id + 1)) throw new InvalidOperationException(names[mode]);
                    if (round < 0) continue;
                    times[mode, round * workers + id] = ns;
                    bytes[mode, round * workers + id] = allocated;
                }
            }

            var threads = Enumerable.Range(0, workers).Select(id => new Thread(() => Run(id))).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
            var indexes = Enumerable.Range(0, workers * rounds);
            for (int mode = 0; mode < cases; mode++)
            {
                var samples = indexes.Select(i => times[mode, i]).Order().ToArray();
                int mid = samples.Length / 2;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    name = $"{names[mode]}-{workers}T",
                    ns = (samples[mid] + samples[^(mid + 1)]) / 2,
                    bytes = indexes.Max(i => bytes[mode, i]) / (double)iterations
                }));
            }
        }
    }
}
