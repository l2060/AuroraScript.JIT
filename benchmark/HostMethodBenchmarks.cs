using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using BenchmarkDotNet.Attributes;
using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace AuroraBenchmark;

[MemoryDiagnoser]
public class HostMethodBenchmarks
{
    private const int Calls = 4096;
    private readonly ScriptDatum _argument = ScriptDatum.FromNumber(42);
    private readonly ScriptMethodSymbol[] _calls = new ScriptMethodSymbol[Calls];
    private readonly ScriptMethod[] _bound = new ScriptMethod[Calls];
    private readonly ScriptMethod[] _created = new ScriptMethod[Calls];
    private ScriptDomain _domain;
    private ScriptContext _context;

    [Params(1, 64, 256)]
    public int Methods { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        var symbols = Enumerable.Range(0, Methods)
            .Select(i => new ScriptMethodSymbol("CALLS", $"f{i:D3}")).ToArray();
        var source = ScriptSources.Memory("mem://method-symbols/");
        source.Add("calls.as", "@module(CALLS);\n" + string.Join("\n",
            symbols.Select((s, i) => $"export func {s.MethodName}(x) {{ return {i}; }}")));
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = CompilationMode.OnlyRun;
            c.SourceResolver = source;
        }));
        await engine.BuildAsync();
        _domain = engine.CreateDomain();
        _context = new ScriptContext(_domain);
        var methods = symbols.Select(s => _domain.BindMethod(s)).ToArray();
        var random = new Random(20261220);
        for (int i = 0; i < Calls; i++)
        {
            int index = random.Next(Methods);
            var symbol = _calls[i] = symbols[index];
            var bound = _bound[i] = methods[index];
            var expected = Resolve(_domain, symbol.ModuleName, symbol.MethodName, out _);
            if (bound.Invoke(_argument).Number != index ||
                bound.Invoke(_context, [_argument]).Number != index ||
                _domain.Execute(symbol, _argument).Number != index ||
                _domain.Execute(symbol.ModuleName, symbol.MethodName, _argument).Number != index ||
                !ReferenceEquals(Resolve(_domain, symbol, out _), expected) ||
                !ReferenceEquals(Resolve(bound, out _), expected))
                throw new InvalidOperationException("Incorrect script method resolution.");
        }
    }

    // Exercise Execute's actual resolvers without renting a context or running script code.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ResolveMethod")]
    private static extern ClosureFunction Resolve(ScriptDomain domain, string moduleName, string methodName, out ScriptModule module);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ResolveMethod")]
    private static extern ClosureFunction Resolve(ScriptDomain domain, ScriptMethodSymbol symbol, out ScriptModule module);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Resolve")]
    private static extern ClosureFunction Resolve(ScriptMethod method, out ScriptModule module);

    [Benchmark(OperationsPerInvoke = Calls)]
    public ScriptMethod[] BindNames()
    {
        for (int i = 0; i < Calls; i++)
            _created[i] = _domain.BindMethod(_calls[i].ModuleName, _calls[i].MethodName);
        return _created;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public ScriptMethod[] BindSymbol()
    {
        for (int i = 0; i < Calls; i++)
            _created[i] = _domain.BindMethod(_calls[i]);
        return _created;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public int ResolveBound()
    {
        int count = 0;
        foreach (var method in _bound)
            if (Resolve(method, out _) != null) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public int ResolveNames()
    {
        int count = 0;
        foreach (var s in _calls)
            if (Resolve(_domain, s.ModuleName, s.MethodName, out _) != null) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public int ResolveSymbol()
    {
        int count = 0;
        foreach (var s in _calls)
            if (Resolve(_domain, s, out _) != null) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public double ExecuteNames()
    {
        double sum = 0;
        foreach (var s in _calls) sum += _domain.Execute(s.ModuleName, s.MethodName, _argument).Number;
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public double ExecuteSymbol()
    {
        double sum = 0;
        foreach (var s in _calls) sum += _domain.Execute(s, _argument).Number;
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public double InvokeBound()
    {
        double sum = 0;
        foreach (var method in _bound) sum += method.Invoke(_argument).Number;
        return sum;
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public double InvokeBoundWithContext()
    {
        double sum = 0;
        foreach (var method in _bound) sum += method.Invoke(_context, [_argument]).Number;
        return sum;
    }

    [GlobalCleanup]
    public void Cleanup() => _domain?.Dispose();
}
