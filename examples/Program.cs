using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;
using AuroraScript.Source;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Examples.ScriptSymbols;


namespace Examples
{


    public class Program
    {
        private static readonly string scriptDirectory =
            AppContext.GetData("AuroraScript.Examples.ScriptDirectory") is string projectScripts && Directory.Exists(projectScripts)
                ? projectScripts
                : Path.Combine(AppContext.BaseDirectory, "tests");
        // load script from memory, override file system script
        private static readonly IScriptSourceResolver memorySource = ScriptSources.Memory(scriptDirectory).Add("seed.as", "console.log('load from memory overlay'); export func go(){ console.log('seed from memory...');  }");
        // load script from file system
        private static readonly IScriptSourceResolver fileSystemSource = ScriptSources.FileSystem(scriptDirectory, Encoding.UTF8);


        private static readonly EngineOptions engineOptions = EngineOptions.Default

        .WithPackages(packages => packages.Add(NativePackages.FileSystem).Add(NativePackages.HttpClient))
        .WithCompiler(compiler =>
        {
            compiler.SourceResolver = ScriptSources.Composite(memorySource, fileSystemSource);
            compiler.MaxDegreeOfParallelism = 0;
            compiler.ExtName = "as";
            compiler.Mode = CompilationMode.Persistence;
            compiler.AddNativeType<ColorSupport>();
            compiler.AddNativeType<Vec2>();
            compiler.AddNativeType<UserState>();
            compiler.AddNativeType<StatsSupport>();
            compiler.AddNativeType<DamageSink>();
            compiler.AddNativeType<DamageChain>();
            compiler.AddNativeType<Actor>().AddNativeType<Boss>();
        })
        .WithOutput(output =>
        {
            output.AssemblyFile = "123.dll";
            output.Confused = false;
        })
        .WithRuntime(runtime =>
        {
            runtime.ConsoleStdOut = Console.Out;
            runtime.ConsoleErrorOut = Console.Error;
            runtime.JsonSerializer = ScriptJsonSerializer.Default;
            runtime.DateTimeFormat = "yyyy-MM-dd HH:mm:ss";
            runtime.HotReload = true;
            runtime.RegisterCLRType<TestObject>();
            runtime.RegisterCLRType(typeof(Math), "Math2");
        })
        .WithOptimization(optimization =>
        {
            optimization.StackTrace = true;
            optimization.Level = OptimizeOptions.Release;
        });




        private static readonly AuroraEngine engine = new AuroraEngine(engineOptions);
        private static readonly UserState userState = new UserState();


        private static void GlobalConfiguration(ScriptGlobal g)
        {
            int a = 111;
            int b = 123;
            var c = a * b;



            g.Define("PI", ScriptDatum.FromNumber(Math.PI), writeable: false, enumerable: true);
            g.Define("ENABLE_HOT_RELOAD", ScriptDatum.FromBoolean(engineOptions.Runtime.EnableHotReload), writeable: false, enumerable: true);
            g.Define("GIVE", ScriptDatum.FromBonding(Functions.GIVE), false, true);
            g.Define("CREATE_TIMER", ScriptDatum.FromBonding(Functions.CREATE_TIMER));
            g.Define("INPUT_NUMBER", ScriptDatum.FromBonding(Functions.CLIENT_INPUT_NUMBER), false, true);
            g.Define("md5_native", ScriptDatum.FromBonding(Functions.MD5_NATIVE), false, true);

            g.Define("APP_VERSION", ScriptDatum.FromString("1.2.3"), false, true);
            g.Define("ONLINE_TOTAL", ScriptDatum.FromNumber(0));
            var fo = new TestObject();
            g.SetPropertyValue("fo", fo);
        }
        public static async Task Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--export-native-api")
            {
                if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--overwrite")
                    throw new ArgumentException("Usage: --export-native-api <output-directory> [--overwrite]");
                var directory = Directory.CreateDirectory(args[1]).FullName;
                var declarations = Path.Combine(directory, "native.global.as");
                var source = engineOptions.Compiler.GenerateNativeDeclarations();
                if (!File.Exists(declarations) || File.ReadAllText(declarations) != source)
                {
                    if (File.Exists(declarations) && args.Length != 3)
                        throw new IOException("Use --overwrite to replace the existing native.global.as.");
                    File.WriteAllText(declarations, source);
                }
                Console.WriteLine(declarations);
                return;
            }
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            if (Array.IndexOf(args, "--compile-benchmark") >= 0)
            {
                await MeasureCompilation();
                return;
            }
            try
            {
                var start = Stopwatch.GetTimestamp();
                await engine.BuildAsync();
                var elapsed = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Console.WriteLine($"BuildAsync {elapsed}ms");

                Console.WriteLine();

                if (engine.CompilationWarnings.Count > 0)
                {
                    foreach (var item in engine.CompilationWarnings)
                    {
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine(item);
                        Console.ResetColor();
                    }
                }
                Test();
            }
            catch (AuroraCompilationException ex)
            {
                Console.WriteLine($"BuildAsync failed: count {ex.Diagnostics.Count}");
                foreach (var error in ex.Diagnostics)
                {
                    Console.WriteLine($"    - {error}");
                }
                Console.WriteLine(ex.ToString());
            }
            catch (AuroraRuntimeException ex)
            {
                Console.WriteLine(ex.ToString());
            }

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            // CompactOnce执行一次后自动切回Default


            for (int i = 0; i < 10; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                Thread.Sleep(100);
            }
            Console.ReadLine();
        }

        private static async Task MeasureCompilation()
        {
            Console.WriteLine("Run,ElapsedMs,AllocatedBytes,Gen0,Gen1,Gen2");
            for (var run = 0; run < 16; run++)
            {
                var gen0 = GC.CollectionCount(0);
                var gen1 = GC.CollectionCount(1);
                var gen2 = GC.CollectionCount(2);
                var allocated = GC.GetTotalAllocatedBytes(true);
                var start = Stopwatch.GetTimestamp();
                await engine.BuildAsync();
                var elapsed = Stopwatch.GetElapsedTime(start);
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Console.WriteLine(FormattableString.Invariant(
                    $"{run},{elapsed.TotalMilliseconds:F3},{allocated},{GC.CollectionCount(0) - gen0},{GC.CollectionCount(1) - gen1},{GC.CollectionCount(2) - gen2}"));
            }
        }

        /// <summary>
        /// 动态补丁测试
        /// </summary>
        /// <param name="domain"></param>
        private static void TestHotPatch(ScriptDomain domain)
        {
            //  domain = engine.CreateEmptyDomain(null);
            if (!engineOptions.Runtime.EnableHotReload)
            {
                Console.WriteLine("Engine Options HotReload = false : Skip HotPatch Test Unit.");
                return;
            }
            // version 1
            domain.ReplacePatch(PatchPath("testPatch.as"), "@module(testPatch); export func good(){ console.log('version:1'); }");
            domain.Execute(ScriptSymbols.Patch.Good);
            // version 2
            domain.ReplacePatch(PatchPath("testPatch.as"), "@module(testPatch); export func good(){ console.log('version:2'); }");
            domain.Execute(ScriptSymbols.Patch.Good);
            // version 3
            domain.ReplacePatch(PatchPath("testPatch.as"), "@module(testPatch); export func good(){ console.log('version:3'); }");
            domain.Execute(ScriptSymbols.Patch.Good);


            // 1. Initial Load
            Console.WriteLine("[1] Initial Load");
            domain.IncrementalPatch(
                PatchPath("test.as"),
                "@module(test);import l123 from 'l123'; export func hello() { return 'v1'; } export var x = 10;",
                ignoreDepends: true);
            var r1 = domain.Execute(ScriptSymbols.Patch.Hello);
            var x1 = domain.GetModule("test").GetPropertyValue("x");
            Console.WriteLine($"hello() -> {r1}, x -> {x1}");

            // 2. Incremental Patch (Method Replacement)
            Console.WriteLine("[2] Incremental Patch (Method Replacement)");
            domain.IncrementalPatch(
                PatchPath("test.as"),
                "@module(test); export func hello() { return 'v2'; }");
            var r2 = domain.Execute(ScriptSymbols.Patch.Hello);
            var x2 = domain.GetModule("test").GetPropertyValue("x");
            Console.WriteLine($"hello() -> {r2}, x -> {x2} (x should still be 10)");

            // 3. Incremental Patch (Add Method & Property)
            Console.WriteLine("[3] Incremental Patch (Add Method & Property)");
            domain.IncrementalPatch(
                PatchPath("test.as"),
                "@module(test); export func world() { return 'world'; } export var y = 20;");
            var rw = domain.Execute(ScriptSymbols.Patch.World);
            var y3 = domain.GetModule("test").GetPropertyValue("y");
            Console.WriteLine($"world() -> {rw}, y -> {y3}");

            // 4. Replace Patch
            Console.WriteLine("\n[4] Replace Patch");
            domain.GetModule("test").SetPropertyValue("FValue", NumberValue.Of(128.456));
            domain.ReplacePatch(
                PatchPath("test.as"),
                "@module(test); import l123 from 'l123'; export func reset() { return 'reset'; }");
            var rr = domain.Execute(ScriptSymbols.Patch.Reset);
            Console.WriteLine($"reset() -> {rr}");

            Console.WriteLine("\n=== Verification Complete ===");




        }

        private static string PatchPath(string modulePath)
        {
            return Path.GetFullPath(Path.Combine(scriptDirectory, modulePath));
        }


        private static void Test()
        {
            var domain = engine.CreateDomain(GlobalConfiguration, userState);
            BattleExample.Run(engine, domain);
            DamageExample.Measure(domain);

            var td = new AuroraTypedDocument(engine);
            var doc = File.ReadAllText("map.tdoc");
            for (int i = 0; i < 10; i++)
            {
                td.Deserialize(doc);
            }

            Benchmark("AuroraTypedDocument.Deserialize", () =>
            {
                var p = td.Deserialize(doc);
            });






            TestHotPatch(domain);
            TestCompileBlock(domain);

            if (engineOptions.Runtime.EnableHotReload)
            {
                BenchmarkScript(domain, ScriptSymbols.TestHotPatch);
            }
            else
            {
                Console.WriteLine("Engine Options HotReload = false : Skip Script HotPatch Test Unit.");
            }

            var context = domain.Execute(ScriptSymbols.Md5, null, StringValue.Of("12345"));
            Console.WriteLine($"MD5('12345') = {ScriptDatum.ToString(context)}");




            Console.WriteLine("--- Exception Stack Trace Test ---");
            try
            {
                domain.Execute(ScriptSymbols.Unit.DeepInterruption);
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine(ex.ToString());
                Console.ResetColor();
            }
            Console.WriteLine("--- End Exception Stack Trace Test ---");




            // Test closure inheritance from l123.as
            // closure1 returns { a, b }
            var result = domain.Execute(ScriptSymbols.Main);
            Console.WriteLine($"closure1 result type: {result.Kind}");
            //RunAndReportUnitTests(domain);
            BenchmarkScript(domain, ScriptSymbols.Builtin.TestNative);


            BenchmarkScript(domain, ScriptSymbols.Unit.TestEmpty);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestMd5);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestClosure);
            BenchmarkScript(domain, ScriptSymbols.TestCallback);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestInput);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestDatetime);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestDeConstruct);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestRegex);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestJson);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestClrType, ScriptDatum.FromString("PI"), ScriptDatum.FromNumber(Math.PI));

            BenchmarkScript(domain, ScriptSymbols.Builtin.TestFileSystem);
            BenchmarkScript(domain, ScriptSymbols.Builtin.TestHttpGet);




            BenchmarkScript(domain, ScriptSymbols.Unit.TestIterator);
            BenchmarkScript(domain, ScriptSymbols.Unit.Test);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestClrFunc);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestClrFunc);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestDeconstruction);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestProxy);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestArray, ScriptDatum.FromInt32(1_000_000));
            BenchmarkScript(domain, ScriptSymbols.Unit.TestPeculiarity, ScriptDatum.FromInt32(1_000_000), ScriptDatum.True);
            BenchmarkScript(domain, ScriptSymbols.Unit.BenchmarkNumbers, ScriptDatum.FromInt32(1_000_000));
            BenchmarkScript(domain, ScriptSymbols.Unit.BenchmarkArrays, ScriptDatum.FromInt32(1_000_000));
            BenchmarkScript(domain, ScriptSymbols.Unit.BenchmarkClosure, ScriptDatum.FromInt32(1_000_000));
            BenchmarkScript(domain, ScriptSymbols.Unit.BenchmarkObjects, ScriptDatum.FromInt32(200_000));
            BenchmarkScript(domain, ScriptSymbols.Unit.BenchmarkStrings, ScriptDatum.FromInt32(1_000_000));

            BenchmarkScript(domain, ScriptSymbols.Unit.TestFor, ScriptDatum.FromInt32(10000_0000));
            BenchmarkScript(domain, ScriptSymbols.Unit.TestMd5Thousand);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestDraw);
            BenchmarkScript(domain, ScriptSymbols.Unit.TestFor, ScriptDatum.FromInt32(10000_0000));

            BenchmarkScript(domain, ScriptSymbols.RunAStarExample);
            BenchmarkScript(domain, ScriptSymbols.RunAStarExample);

            BenchmarkScript(domain, ScriptSymbols.Unit.ExternalDeclare);

            BenchmarkScript(domain, ScriptSymbols.RunPerfBench);


            BenchmarkScript(domain, Syntax.TestSyntax);




            Console.WriteLine("Verification complete!");


        }






        private static void TestCompileBlock(ScriptDomain domain)
        {
            var block = engine.CompileBlock("""
func clamp(v, min, max) {
    if (v < min) return min;
    if (v > max) return max;
    return v;
}

return clamp(x, 0, 100) + PI;
""", new CompileBlockOptions
            {
                Parameters = ["x"],
                SourceName = "examples/compile-block.as"
            });

            var value = block.Invoke(domain, ScriptDatum.FromNumber(125));
            Console.WriteLine($"CompileBlock clamp(125) + PI = {ScriptDatum.ToString(value)}");
            BenchmarkBlock(domain, block, "CompileBlockClamp", ScriptDatum.FromNumber(125));
        }

        private static void BenchmarkScript(ScriptDomain domain, ScriptMethodSymbol symbol, params ReadOnlySpan<ScriptDatum> args)
        {
            var sample = new BenchmarkSample();
            try { domain.Execute(symbol, args); }
            catch (Exception ex) { sample.Report(symbol.ModuleName, symbol.MethodName, ex); return; }
            sample.Report(symbol.ModuleName, symbol.MethodName);
        }

        private static void BenchmarkBlock(ScriptDomain domain, CompiledBlock block, string name, params ReadOnlySpan<ScriptDatum> args)
        {
            var sample = new BenchmarkSample();
            try { block.Invoke(domain, args); }
            catch (Exception ex) { sample.Report("BLOCK", name, ex); return; }
            sample.Report("BLOCK", name);
        }

        private static void Benchmark(string name, Action callback)
        {
            var sample = new BenchmarkSample();
            try { callback(); }
            catch (Exception ex) { sample.Report(null, name, ex); return; }
            sample.Report(null, name);
        }

        private readonly struct BenchmarkSample
        {
            private readonly long _allocated;
            private readonly long _start;

            public BenchmarkSample()
            {
                _allocated = GC.GetAllocatedBytesForCurrentThread();
                _start = Stopwatch.GetTimestamp();
            }

            public void Report(string module, string method, Exception error = null)
            {
                var elapsed = Stopwatch.GetElapsedTime(_start);
                var bytes = GC.GetAllocatedBytesForCurrentThread() - _allocated;

                if (error is AuroraRuntimeException) Console.WriteLine(error);
                var originalColor = Console.ForegroundColor;
                if (module != null) Console.Write($"{module,-12} | ");
                Console.Write($"{method,-24} | ");
                Console.ForegroundColor = error == null ? ConsoleColor.Green : ConsoleColor.Red;
                Console.Write($"{error == null,-12}");
                Console.ForegroundColor = originalColor;
                Console.WriteLine($" | {elapsed.TotalMilliseconds,10:F3} ms | {bytes / 1024.0,10:F2} KiB");
            }
        }
    }
}
