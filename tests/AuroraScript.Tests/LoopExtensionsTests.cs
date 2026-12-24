using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class LoopExtensionsTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task DoWhileTestsAfterBodyAndOnContinueButNotOnBreak(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var i = 0;
                var checks = 0;
                do i++; while (false);
                do {
                    i++;
                    if (i == 2) continue;
                    if (i == 4) break;
                } while (++checks < 10);
                do {
                    try { i++; } finally { if (i < 7) continue; }
                } while (++checks < 4);
                return [i, checks];
            }
            """, mode);
        ScriptAssert.Equal(new object?[] { 6, 4 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DoWhileBreakMayBypassConditionAssignment(bool skip)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(skip) {
                var result;
                do {
                    if (skip) break;
                } while ((result = 4) < 0);
                return result;
            }
            """);
        ScriptAssert.Equal(skip ? null : 4, TestWorkspace.Execute(domain, "run",
            arguments: ScriptDatum.FromBoolean(skip)));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ForAllowsOmittedConditionAndOrderedUpdates(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var n = 0;
                for (;;) { if (++n == 3) break; }
                var j = 0;
                var total = 0;
                for (var i = 0; ; i++, j += i, total += j) {
                    if (i == 3) break;
                    continue;
                }
                for (j = 0; j < 2; j++, n += j) { }
                return [n, j, total];
            }
            """, mode);
        ScriptAssert.Equal(new object?[] { 6, 2, 10 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ForInConstantsAreScopedToEachIteration(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var item = [2, 3, 5];
                var reads = [];
                for (const item in item) reads.push(() => item);
                var sum = 0;
                for (const Number item in [7, 11]) { sum += item; }
                for (const item in []) { sum++; }
                return [reads[0](), reads[1](), reads[2](), sum, item[0]];
            }
            """, mode);
        ScriptAssert.Equal(new object?[] { 2, 3, 5, 18, 2 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("for (const Number x in source) { reads.push(() => x); }")]
    [InlineData("for (const Number x in source) reads.push(() => x);")]
    public async Task TypedForInChecksEachValueBeforeCapturing(string loop)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            export func run() {
                var reads = [];
                var source = [10, 20, 'bad'];
                try { {{loop}} }
                catch { return [reads.length, reads[0](), reads[1]()]; }
                return 'missing error';
            }
            """);
        ScriptAssert.Equal(new object?[] { 2, 10, 20 }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("x = 2;")]
    [InlineData("x++;")]
    [InlineData("var update = () => { x += 1; };")]
    [InlineData("for (x in [1]) break;")]
    public async Task ForInConstantsRejectWrites(string statement)
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            $"@module(TEST); export func run() {{ for (const x in [1]) {{ {statement} }} }}"));
        Assert.Equal("AS2202", error.FirstDiagnostic.Code);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RethrowUsesTheOriginalExceptionAfterNestedCatchAndReassignment(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var log = '';
                try {
                    try { throw 'outer'; }
                    catch (e) {
                        e = 'replacement';
                        try {
                            try { throw 'inner'; } catch { throw; }
                        } catch (nested) { log += nested.message; }
                        if (true) { throw; }
                    } finally { log += '/'; }
                } catch (original) { log += original.message; }
                return log;
            }
            """, mode);
        ScriptAssert.Equal("inner/outer", TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("try { throw; } catch (e) { return e.message; }")]
    [InlineData("try { } finally { throw; }")]
    public async Task RethrowInsideANestedProtectedRegionUsesEnclosingCatch(string statement)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            export func run() {
                try {
                    try { throw 'origin'; } catch { {{statement}} }
                } catch (outer) { return outer.message; }
                return 'missing';
            }
            """);
        ScriptAssert.Equal("origin", TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("try { throw 'nested'; } catch {}", "original", true)]
    [InlineData("throw 'replacement';", "replacement", false)]
    public async Task FinallyKeepsOnlyThePropagatingExceptionStack(string cleanup, string message, bool keepsOriginal)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            func fail() { throw 'original'; }
            export func run() {
                try { fail(); }
                catch { throw; }
                finally { {{cleanup}} }
            }
            """);
        var error = Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "run"));
        Assert.Equal(message, error.Message);
        if (keepsOriginal)
            Assert.Contains(error.StackTrace, frame => frame.Method == "fail" && frame.Line == 2);
        else
        {
            Assert.DoesNotContain(error.StackTrace, frame => frame.Method == "fail");
            Assert.Contains(error.StackTrace, frame => frame.Method == "run" && frame.Line == 6);
        }
    }

    [Theory]
    [InlineData("catch")]
    [InlineData("catch (error)")]
    public async Task RethrowRetainsOriginalScriptLocation(string handler)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync($$"""
            @module(TEST);
            func fail() { throw 'original'; }
            export func run() {
                try { fail(); }
                {{handler}} {
                    try { throw 'nested'; } catch { }
                    throw;
                }
            }
            """);
        var error = Assert.Throws<AuroraRuntimeException>(() => TestWorkspace.Execute(domain, "run"));
        Assert.Equal("original", error.Message);
        Assert.Contains(error.StackTrace, frame => frame.Method == "fail" && frame.Line == 2);
    }

    [Theory]
    [InlineData("throw;")]
    [InlineData("try { throw 1; } catch { } finally { throw; }")]
    [InlineData("try { throw 1; } catch { var f = () => { throw; }; }")]
    [InlineData("try { throw 1; } catch { func nested() { throw; } }")]
    [InlineData("for (;; i++,) break;")]
    [InlineData("for (;; i++,,j++) break;")]
    [InlineData("do { break; } while ();")]
    [InlineData("do { break; } while (false)", "AS1000")]
    public async Task RejectsInvalidLoopsAndBareThrowsOutsideTheCurrentCatch(string statement, string diagnostic = "AS1100")
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() => workspace.CompileModuleAsync(
            $"@module(TEST); export func run() {{ {statement} }}"));
        Assert.Equal(diagnostic, error.FirstDiagnostic.Code);
    }
}
