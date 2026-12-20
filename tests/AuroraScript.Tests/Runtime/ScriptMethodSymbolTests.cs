using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests.Runtime;

public sealed class ScriptMethodSymbolTests
{
    private static readonly ScriptMethodSymbol Value = new("TEST", "value");

    [Fact]
    public async Task HostCallsKeepArgumentOrderAndPadOnlyMissingFixedParameters()
    {
        using var workspace = new TestWorkspace();
        var exports = Enumerable.Range(0, 9).Select(arity =>
        {
            var names = string.Join(", ", Enumerable.Range(0, arity).Select(i => $"p{i}"));
            return $"export func echo{arity}({names}) {{ return [{names}]; }}";
        });
        var (_, domain) = await workspace.CompileModuleAsync(
            "@module(TEST);\n" + string.Join("\n", exports), CompilationMode.OnlyRun);
        using var scope = domain;
        var context = new ScriptContext(domain);
        var values = Enumerable.Range(0, 11).Select(i => ScriptDatum.FromNumber(i)).ToArray();
        for (int arity = 0; arity <= 8; arity++)
        {
            var symbol = new ScriptMethodSymbol("TEST", $"echo{arity}");
            var bound = domain.BindMethod(symbol);
            for (int supplied = 0; supplied <= 9; supplied++)
            {
                var expected = new object?[arity];
                for (int i = 0; i < Math.Min(supplied, arity); i++) expected[i] = i + 1;
                ScriptAssert.Equal(expected, domain.Execute(symbol, values.AsSpan(1, supplied)));
                ScriptAssert.Equal(expected, bound.Invoke(context, values.AsSpan(1, supplied)));
            }
        }
    }

    [Fact]
    public void RejectsMissingNamesAndNullSymbol()
    {
        Assert.Throws<ArgumentNullException>(() => new ScriptMethodSymbol(null!, "f"));
        Assert.Throws<ArgumentException>(() => new ScriptMethodSymbol("TEST", ""));
        using var workspace = new TestWorkspace();
        using var domain = workspace.CreateEngine().CreateEmptyDomain(null);
        Assert.Throws<ArgumentNullException>(() => domain.Execute(null!));
        Assert.Throws<ArgumentNullException>(() => domain.BindMethod(null!));
        Assert.Throws<ArgumentException>(() => domain.BindMethod("TEST", ""));
        Assert.Throws<AuroraException>(() => domain.BindMethod(Value));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task OverloadsPreserveStateSlicesAndCheckedCalls(CompilationMode mode)
    {
        var read = new ScriptMethodSymbol("TEST", "read");
        using var workspace = new TestWorkspace();
        var (engine, original) = await workspace.CompileModuleAsync("""
            @module(TEST);
            context state;
            export func read(a = 7) { return state.tag + a; }
            type Unary(Number x) Number;
            func expose(Unary f) { return f; }
            export func make() { return expose(x => 1); }
            """, mode);
        using var scope = original;
        var state = new ScriptObject();
        state.Define("tag", ScriptDatum.FromNumber(100));
        var other = new ScriptObject();
        other.Define("tag", ScriptDatum.FromNumber(200));
        using var domain = engine.CreateDomain(userState: state);
        ScriptObject[] objects = [new NumberValue(1), new NumberValue(2), new NumberValue(3)];
        var datum = ScriptDatum.FromNumber(4);
        ScriptAssert.Equal(107, domain.Execute(read));
        ScriptAssert.Equal(207, domain.Execute(read, other));
        ScriptAssert.Equal(102, domain.Execute(read, objects.AsSpan(1, 1)));
        ScriptAssert.Equal(101, domain.Execute(read, objects));
        ScriptAssert.Equal(203, domain.Execute(read, other, objects[2]));
        ScriptAssert.Equal(104, domain.Execute(read, datum));
        ScriptAssert.Equal(204, domain.Execute(read, other, datum));
        var bound = domain.BindMethod(read);
        Assert.Same(domain, bound.Domain);
        Assert.Equal(read.ModuleName, bound.ModuleName);
        Assert.Equal(read.MethodName, bound.MethodName);
        ScriptAssert.Equal(107, bound.Invoke());
        ScriptAssert.Equal(104, bound.Invoke(datum));
        ScriptAssert.Equal(102, bound.Invoke(objects.AsSpan(1, 1)));
        ScriptAssert.Equal(101, bound.Invoke(objects));
        ScriptAssert.Equal(207, bound.InvokeWithState(other));
        ScriptAssert.Equal(203, bound.InvokeWithState(other, objects[2]));
        ScriptAssert.Equal(204, bound.InvokeWithState(other, datum));
        var context = new ScriptContext(domain, other);
        ScriptAssert.Equal(204, bound.Invoke(context, new[] { datum }));
        Assert.Same(other, context.UserState);
        Assert.Throws<AuroraException>(() => bound.Invoke(new ScriptContext(original), new[] { datum }));
        Assert.Throws<AuroraRuntimeException>(() => bound.InvokeWithState(new object()));
        ScriptAssert.Equal(107, bound.Invoke());
        var module = Assert.IsType<ScriptModule>(domain.GetModule("TEST"));
        module.DefineExport("callback", domain.Execute("TEST", "make"), true, false, true);
        var callback = new ScriptMethodSymbol("TEST", "callback");
        ScriptAssert.Equal(1, domain.Execute(callback, objects.AsSpan(0, 1)));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute(callback, objects));
        var checkedMethod = domain.BindMethod(callback);
        Assert.Throws<AuroraRuntimeException>(() => checkedMethod.Invoke(objects));
        ScriptAssert.Equal(1, checkedMethod.Invoke(objects.AsSpan(0, 1)));
    }

    [Fact]
    public async Task SymbolReadsCurrentExportAfterPatchesAndVisibilityChanges()
    {
        using var workspace = new TestWorkspace();
        var (engine, domain) = await workspace.CompileModuleAsync(
            "@module(TEST); export func value() { return 1; }", enableHotReload: true);
        using var scope = domain;
        using var other = engine.CreateDomain();
        var path = Path.Combine(workspace.Root, "main.as");
        var bound = domain.BindMethod(Value);
        var otherBound = other.BindMethod("TEST", "value");
        ScriptAssert.Equal(1, bound.Invoke());
        ScriptAssert.Equal(1, domain.Execute(Value));
        domain.IncrementalPatch(path, "@module(TEST); export func value() { return 2; }");
        ScriptAssert.Equal(2, domain.Execute(Value));
        ScriptAssert.Equal(2, bound.Invoke());
        domain.ReplacePatch(path, "@module(TEST); export func next() { return 4; } export func value() { return 3; }");
        ScriptAssert.Equal(3, domain.Execute(Value));
        ScriptAssert.Equal(1, other.Execute(Value));
        ScriptAssert.Equal(3, bound.Invoke());
        ScriptAssert.Equal(1, otherBound.Invoke());
        var module = Assert.IsType<ScriptModule>(domain.GetModule("TEST"));
        var next = ScriptDatum.FromObject(domain.GetMethod("TEST", "next"));
        module.DefineInternal("value", next, true, false, true);
        Assert.Equal(ValueKind.Null, domain.Execute(Value).Kind);
        Assert.Equal(ValueKind.Null, domain.Execute("TEST", "value").Kind);
        Assert.Equal(ValueKind.Null, bound.Invoke().Kind);
        Assert.Throws<AuroraException>(() => domain.BindMethod(Value));
        module.DefineExport("value", next, true, false, true);
        ScriptAssert.Equal(4, bound.Invoke());
        int reads = 0;
        module.DefineExport("value", ScriptDatum.FromBondingGetter((ScriptObject _, ref ScriptDatum result) =>
        {
            reads++;
            result = next;
        }), true, false, true);
        var lazy = domain.BindMethod(Value);
        Assert.Equal(0, reads);
        ScriptAssert.Equal(4, lazy.Invoke());
        ScriptAssert.Equal(4, bound.Invoke());
        ScriptAssert.Equal(4, domain.Execute(Value));
        ScriptAssert.Equal(4, domain.Execute("TEST", "value"));
        Assert.Equal(4, reads);
        module.DefineExport("value", ScriptDatum.FromNumber(1), true, false, true);
        AssertSameFailure(Value);
        Assert.Throws<AuroraException>(() => bound.Invoke());
        Assert.True(module.DeletePropertyValue("value"));
        AssertSameFailure(Value);
        Assert.Throws<AuroraException>(() => bound.Invoke());
        AssertSameFailure(new ScriptMethodSymbol("test", "value"));
        AssertSameFailure(new ScriptMethodSymbol("TEST", "Next"));
        module.DefineExport("value", next, true, false, true);
        ScriptAssert.Equal(4, bound.Invoke());

        void AssertSameFailure(ScriptMethodSymbol symbol)
        {
            var expected = Assert.Throws<AuroraException>(() => domain.Execute(symbol.ModuleName, symbol.MethodName));
            Assert.Equal(expected.Message, Assert.Throws<AuroraException>(() => domain.Execute(symbol)).Message);
            Assert.Equal(expected.Message, Assert.Throws<AuroraException>(() => domain.BindMethod(symbol)).Message);
        }
    }

    [Fact]
    public async Task BoundMethodRestoresContextAfterFailureAndStopsWithItsDomain()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func check(x) { if (x < 0) throw "negative"; return x; }
            """);
        ScriptMethod bound;
        using (domain)
        {
            bound = domain.BindMethod("TEST", "check");
            var context = new ScriptContext(domain);
            ScriptDatum[] args = [-1];
            Assert.Throws<AuroraRuntimeException>(() => bound.Invoke(context, args));
            Assert.Null(context.Target);
            Assert.Null(context.Module);
            args[0] = 42;
            ScriptAssert.Equal(42, bound.Invoke(context, args));
            ScriptAssert.Equal(42, bound.Invoke(42));
        }
        Assert.Throws<AuroraException>(() => bound.Invoke(42));
    }

    [Fact]
    public async Task SharedSymbolRevalidatesBothPositionsAcrossConcurrentEngines()
    {
        using var first = new TestWorkspace();
        using var second = new TestWorkspace();
        var (_, a) = await first.CompileModuleAsync("@module(TEST); export func value() { return 11; }");
        using var scope = a;
        var engine = second.CreateEngine();
        second.WriteSource("other.as", "@module(OTHER); export func value() { return 99; }");
        second.WriteSource("main.as", """
            @module(TEST);
            import other from './other';
            export func earlier() { return other.value(); }
            export func value() { return 22; }
            """);
        await engine.BuildAsync("main.as");
        using var b = engine.CreateDomain();
        var leftMethod = a.BindMethod(Value);
        var rightMethod = b.BindMethod(Value);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++)
            {
                bool left = ((i + worker) & 1) == 0;
                ScriptAssert.Equal(left ? 11 : 22, (left ? a : b).Execute(Value));
                if (i % 19 == 0)
                    ScriptAssert.Equal(left ? 11 : 22, (left ? a : b).BindMethod(Value).Invoke());
                ScriptAssert.Equal(left ? 11 : 22, (left ? leftMethod : rightMethod).Invoke());
            }
        })));
    }
}
