using AuroraScript.Compiler;
using AuroraScript.Compiler.Syntax;
using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ExpressionOperatorExtensionsTests
{
    [Fact]
    public void ScansLongestOperatorAtEachOffset()
    {
        const string source = "? ?? ??= === !== &= |= ^= <<= >>= >>>= >> >>> == !=";
        var actual = AuroraSyntaxScanner.ScanAll(source)
            .Where(element => element.IsToken && element.Token.Kind != SyntaxTokenKind.EndOfFile)
            .Select(element => Symbols.FromId(element.Token.SymbolId).Name);
        Assert.Equal(source.Split(' '), actual);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ExpressionsKeepEvaluationOrderAndValueCategories(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Container { String text; }
            var calls = 0;
            var items = [null];
            var box = { n: null };
            func receiver(value) { calls += 100; return value; }
            func index() { calls += 10; return 0; }
            func fallback() { calls++; return 7; }
            export func branches(flag) {
                var choice;
                var selected = flag ? choice = 1 : false ? 2 : 3;
                var pending;
                var check = flag ?? (pending = 5);
                var skipped;
                flag ??= skipped = 4;
                return [selected, choice, pending, skipped, false || true ? 7 : 9,
                        0 ?? fallback(), false ?? fallback(), '' ?? fallback(),
                        null ?? null ?? 3, null ?? true ? 4 : 2, calls];
            }
            export func writes() {
                calls = 0;
                var first = receiver(items)[index()] ??= fallback();
                var second = receiver(items)[index()] ??= fallback();
                var third = receiver(box).n ??= fallback();
                Object.freeze(box);
                var fourth = receiver(box).n ??= fallback();
                var a = null;
                var b = null;
                a ??= b ??= 8;
                return [first, second, third, fourth, items[0], box.n, a, b, calls];
            }
            export func typed(key) {
                var String text = null;
                text ??= 'local';
                var target = new Container { text: null };
                target.text ??= 'field';
                target[key] ??= 'ignored';
                return [text, target.text, target['text'] ??= 'ignored'];
            }
            export func bits() {
                calls = 0;
                var int32 mask = 12;
                mask &= 10;
                mask |= 3;
                mask ^= 2;
                mask <<= 2;
                mask >>= 1;
                var unsigned = -1;
                unsigned >>>= 1;
                var values = [5];
                var result = receiver(values)[index()] <<= 2;
                var packed = new Int32Array(1);
                packed[0] |= 5;
                var exact = 9007199254740993L;
                exact ^= 2L;
                return [mask, unsigned, result, values[0], calls, packed[0], exact];
            }
            export func compare(x) {
                var obj = {};
                return [x == 1, x === 1, x !== 1, true === 1, '1' === 1,
                        null === null, obj === obj, obj !== {}, 1 === 1.0,
                        1L === 1UL, 9007199254740993L !== 9007199254740992.0,
                        true ? false ? 1 : 2 : 3];
            }
            export func identities() {
                var a = new StringBuffer('text');
                var b = new StringBuffer('text');
                var p = Path.of('a');
                var q = Path.of('a');
                return [a == b, a !== b, a === a, p == q, p !== q, p === p];
            }
            export func isolate(left, incoming) {
                var target = left;
                var assigned;
                var value = target ??= assigned = incoming;
                var next = target ?? (assigned = 5);
                return [value, target, assigned, next, target === incoming];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object?[] { 3, null, null, null, 7, 0, false, "", 3, 4, 0 },
            TestWorkspace.Execute(domain, "branches", arguments: [ScriptDatum.FromBoolean(false)]));
        ScriptAssert.Equal(new object?[] { 1, 1, null, null, 7, 0, false, "", 3, 4, 0 },
            TestWorkspace.Execute(domain, "branches", arguments: [ScriptDatum.FromBoolean(true)]));
        ScriptAssert.Equal(new object[] { 7, 7, 7, 7, 7, 7, 8, 8, 422 }, TestWorkspace.Execute(domain, "writes"));
        ScriptAssert.Equal(new object[] { "local", "field", "field" },
            TestWorkspace.Execute(domain, "typed", arguments: [ScriptDatum.FromString("text")]));
        ScriptAssert.Equal(new object[] { 18, 2147483647, 20, 20, 110, 5, 9007199254740995L },
            TestWorkspace.Execute(domain, "bits"));
        ScriptAssert.Equal(new object[] { true, false, true, false, false, true, true, true, true, true, true, 2 },
            TestWorkspace.Execute(domain, "compare", arguments: [ScriptDatum.FromString("1")]));
        ScriptAssert.Equal(new object[] { true, true, true, true, true, true }, TestWorkspace.Execute(domain, "identities"));
        ScriptAssert.Equal(new object?[] { 0, 0, null, 0, false }, TestWorkspace.Execute(domain, "isolate",
            arguments: [ScriptDatum.FromNumber(0), ScriptDatum.FromBoolean(false)]));
        ScriptAssert.Equal(new object[] { false, false, false, false, true }, TestWorkspace.Execute(domain, "isolate",
            arguments: [default, ScriptDatum.FromBoolean(false)]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BranchesPreserveContractsAndCapturedValues(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Point { int32 n; }
            export func run(flag) {
                var Point a = new Point { n: 3 };
                var Point b = new Point { n: 6 };
                var Point selected = flag ? a : b;
                var Point other = null;
                var Point value = other ?? selected;
                var Point assigned = other ??= b;
                var captured = null;
                func init() { return captured ??= 9; }
                var index = 0;
                var array = new Int32Array(1);
                var current = array[index++] ??= 12;
                var side = 0;
                var x = flag ? (side += 1) : (side += 2);
                return [value.n, assigned.n, init(), captured, index, current, array[0], x, side];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { 3, 6, 9, 9, 1, 0, 0, 1, 1 },
            TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromBoolean(true)]));
        ScriptAssert.Equal(new object[] { 6, 6, 9, 9, 1, 0, 0, 2, 2 },
            TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromBoolean(false)]));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BitwisePackedWritesUseTheBinaryOperatorRules(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run() {
                var a = new Float64Array(1);
                a[0] = 4;
                var plain = a[0] | true;
                var update = a[0] |= true;
                var b = new BooleanArray(1);
                b[0] = true;
                var boolPlain = b[0] | 4;
                var boolUpdate = b[0] |= 4;
                return [plain, update, a[0], boolPlain, boolUpdate, b[0]];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object[] { double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, false },
            TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("const n = 1; n ??= 2;")]
    [InlineData("const n = 1; n |= 2;")]
    [InlineData("var String text = null; text ??= 1;")]
    [InlineData("var int32 n = 0; n ??= 'bad';")]
    [InlineData("return true ? 1;")]
    [InlineData("return true ? 1 : ;")]
    [InlineData("return null ?? ;")]
    [InlineData("1 ??= 2;")]
    public async Task RejectsInvalidExpressions(string body)
    {
        using var workspace = new TestWorkspace();
        await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); export func run() { " + body + " }", CompilationMode.Dynamic));
    }
}
