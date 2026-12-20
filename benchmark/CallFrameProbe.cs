using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;

namespace AuroraBenchmark;

internal static class CallFrameProbe
{
    private const int Calls = 128;

    public static async Task RunAsync()
    {
        foreach (bool trace in new[] { true, false })
        {
            var source = ScriptSources.Memory("mem://frames/");
            source.Add("other.as", "@module(OTHER); export func step(x) { return x + 1; }");
            source.Add("test.as", """
                @module(TEST);
                import other from './other';
                export func step(x) { return x + 1; }
                func make(delta) { return x => x + delta; }
                var captured = make(1);
                export func local(n) {
                    var x = 0;
                    for (var i = 0; i < n; i++) x = step(x);
                    return x;
                }
                export func closure(n) {
                    var x = 0;
                    for (var i = 0; i < n; i++) x = captured(x);
                    return x;
                }
                export func imported(n) {
                    var x = 0;
                    for (var i = 0; i < n; i++) x = other.step(x);
                    return x;
                }
                export func recurse(n) {
                    if (n <= 0) return 0;
                    return 1 + recurse(n - 1);
                }
                """);
            var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
            {
                c.Mode = CompilationMode.OnlyRun;
                c.SourceResolver = source;
            }).WithOptimization(o =>
            {
                o.Level = OptimizeOptions.Release;
                o.StackTrace = trace;
            }));
            await engine.BuildAsync();
            using var domain = engine.CreateDomain();
            if (OperatingSystem.IsWindows())
            {
                using var process = Process.GetCurrentProcess();
                process.ProcessorAffinity &= -process.ProcessorAffinity;
            }

            string suffix = trace ? "-trace" : "-plain";
            var step = domain.GetMethod("TEST", "step");
            var context = new ScriptContext(domain);
            var arg = ScriptDatum.FromNumber(Calls);
            var initial = new ScriptObject();
            var changed = new ScriptObject();
            var mutable = new ScriptContext(domain, initial);
            var native = new ClosureFunction(domain, step.Module, static _ => ScriptDatum.Null, []);
            int total = 0;
            Action<ScriptContext, int, int> add = (_, a, b) => total += a + b;
            native.SetCachedNativeCallableEntry(add, [], true);

            var cases = new (string Name, Func<double> Run)[9];
            cases[0] = ("frames" + suffix, () => Frames(context, step, trace));
            int index = 1;
            foreach (var name in new[] { "local", "closure", "imported", "recurse" })
            {
                var method = domain.BindMethod("TEST", name);
                cases[index++] = (name + suffix, () => method.Invoke(arg).Number);
            }
            cases[index++] = ("cold" + suffix, () => Frames(new ScriptContext(domain), step, trace));
            cases[index++] = ("change" + suffix, () => State(mutable, step, initial, changed));
            cases[index++] = ("after" + suffix, () => Frames(mutable, step, trace));
            cases[index] = ("native" + suffix, () =>
            {
                total = 0;
                for (int i = 0; i < Calls; i++) native.TryInvokeNativeDetached(null, 0, 1);
                return total;
            });
            Measure(cases);
        }
    }

    public static void RunDispatch()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            process.ProcessorAffinity &= -process.ProcessorAffinity;
        }
        var ctx = new ScriptContext(domain);
        var one = ScriptDatum.FromNumber(1);
        var zero = new ClosureFunction(domain, null, static _ => ScriptDatum.FromNumber(1), []);
        var first = new ClosureFunction(domain, null, static (ScriptContext _, ScriptDatum a) => a, []);
        var pair = new ClosureFunction(domain, null, static (_, a, _) => a, []);
        var four = new ClosureFunction(domain, null, static (_, a, _, _, _) => a, []);
        var seven = new ClosureFunction(domain, null, static (_, a, _, _, _, _, _, _) => a, []);
        var span = new ClosureFunction(domain, null, static (_, args) => args[0], []);
        ScriptDatum[] args = [one, one, one, one, one, one, one];

        Measure([
            ("fixed0", Repeat(() => zero.Invoke0(ctx))),
            ("fixed1", Repeat(() => first.Invoke1(ctx, one))),
            ("fixed2", Repeat(() => pair.Invoke2(ctx, one, one))),
            ("fixed4", Repeat(() => four.Invoke4(ctx, one, one, one, one))),
            ("fixed7", Repeat(() => seven.Invoke7(ctx, one, one, one, one, one, one, one))),
            ("missing", Repeat(() => pair.Invoke1(ctx, one))),
            ("extra", Repeat(() => first.Invoke2(ctx, one, one))),
            ("span1", Repeat(() => span.Invoke1(ctx, one))),
            ("span4", Repeat(() => span.Invoke4(ctx, one, one, one, one))),
            ("clr0", Repeat(() => zero.InvokeClr(ctx))),
            ("clr1", Repeat(() => first.InvokeClr(ctx, args.AsSpan(0, 1)))),
            ("clr2", Repeat(() => pair.InvokeClr(ctx, args.AsSpan(0, 2)))),
            ("clr4", Repeat(() => four.InvokeClr(ctx, args.AsSpan(0, 4)))),
            ("clr7", Repeat(() => seven.InvokeClr(ctx, args.AsSpan()))),
            ("clr-missing", Repeat(() => pair.InvokeClr(ctx, args.AsSpan(0, 1)))),
            ("clr-extra", Repeat(() => first.InvokeClr(ctx, args.AsSpan(0, 2))))
        ]);

        static Func<double> Repeat(Func<ScriptDatum> invoke) => () =>
        {
            double sum = 0;
            for (int i = 0; i < Calls; i++) sum += invoke().Number;
            return sum;
        };
    }

    private static double Frames(ScriptContext context, ClosureFunction step, bool trace)
    {
        for (int i = 0; i < Calls; i++)
        {
            if (trace) context.Location = i + 1;
            CallFrameOps.EnterClosure(context, step);
        }
        CallFrameOps.Leave(context, 0);
        if (context.Target != null || context.Location != (trace ? 1 : 0))
            throw new InvalidOperationException("Caller was not restored.");
        return Calls;
    }

    private static double State(ScriptContext ctx, ClosureFunction step, object initial, object changed)
    {
        int count = 0;
        for (int i = 0; i < Calls; i++)
        {
            int depth = CallFrameOps.EnterClosure(ctx, step);
            ctx.UserState = changed;
            CallFrameOps.Leave(ctx, depth);
            if (ReferenceEquals(ctx.UserState, initial)) count++;
        }
        return count;
    }

    private static void Measure((string Name, Func<double> Run)[] cases)
    {
        const int repeats = 512;
        const int rounds = 9;
        var samples = new double[cases.Length][];
        var bytes = new long[cases.Length];
        for (int i = 0; i < cases.Length; i++) samples[i] = new double[rounds];

        long start = Stopwatch.GetTimestamp();
        do
        {
            foreach (var item in cases)
                for (int j = 0; j < 128; j++)
                    if (item.Run() != Calls) throw new InvalidOperationException(item.Name);
        } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 500);

        for (int round = 0; round < rounds; round++)
        for (int offset = 0; offset < cases.Length; offset++)
        {
            int i = (offset + round) % cases.Length;
            var (name, work) = cases[i];
            double sum = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            start = Stopwatch.GetTimestamp();
            for (int j = 0; j < repeats; j++) sum += work();
            samples[i][round] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / repeats / Calls;
            bytes[i] = Math.Max(bytes[i], GC.GetAllocatedBytesForCurrentThread() - before);
            if (sum != Calls * repeats) throw new InvalidOperationException(name);
        }
        for (int i = 0; i < cases.Length; i++)
        {
            Array.Sort(samples[i]);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                name = cases[i].Name, ns = samples[i][rounds / 2], bytes = bytes[i] / (double)repeats
            }));
        }
    }
}
