using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using BenchmarkDotNet.Attributes;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace AuroraBenchmark;

[MemoryDiagnoser, ShortRunJob]
public class HostArgumentBenchmarks
{
    [Params(1, 8, 9, 32, 33, 64)]
    public int Count { get; set; }

    private ScriptDomain _domain;
    private ScriptContext _context;
    private CompiledBlock _block;
    private ScriptObject[] _objects;
    private ScriptDatum[] _datums;

    [GlobalSetup]
    public async Task Setup()
    {
        var names = Enumerable.Range(0, Count).Select(i => "a" + i).ToArray();
        var source = ScriptSources.Memory("mem://host-calls/");
        source.Add("calls.as", $$"""
            @module(CALLS);
            export func last({{string.Join(",", names)}}) { return {{names[^1]}}; }
            export func first(a) { return a; }
            """);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(options =>
        {
            options.Mode = CompilationMode.OnlyRun;
            options.SourceResolver = source;
        }));
        await engine.BuildAsync();
        _domain = engine.CreateDomain();
        _context = new ScriptContext(_domain);
        _block = engine.CompileBlock($"return {names[^1]};", new CompileBlockOptions { Parameters = names });
        _objects = Enumerable.Range(1, Count).Select(i => (ScriptObject)new NumberValue(i)).ToArray();
        _datums = Enumerable.Range(1, Count).Select(i => ScriptDatum.FromNumber(i)).ToArray();

        if (ExecuteObjects().Number != Count || ExecuteDatums().Number != Count ||
            BlockObjects().Number != Count || BlockContext().Number != Count || ExecuteFirst().Number != 1)
            throw new InvalidOperationException("Incorrect host argument binding.");
    }

    [Benchmark] public ScriptDatum ExecuteObjects() => _domain.Execute("CALLS", "last", _objects);
    [Benchmark] public ScriptDatum ExecuteDatums() => _domain.Execute("CALLS", "last", _datums);
    [Benchmark] public ScriptDatum ExecuteFirst() => _domain.Execute("CALLS", "first", _objects);
    [Benchmark] public ScriptDatum BlockObjects() => _block.Invoke(_domain, _objects);
    [Benchmark] public ScriptDatum BlockContext() => _block.Invoke(_context, _datums.AsSpan());

    [GlobalCleanup]
    public void Cleanup()
    {
        _block.Dispose();
        _domain.Dispose();
    }
}
