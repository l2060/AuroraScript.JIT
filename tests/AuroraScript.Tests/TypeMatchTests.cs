using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class TypeMatchTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task BindingsFollowShortCircuitBranchesAndExits(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func positive(x) {
                if (!(x is Number n) || n <= 0) return 0;
                return n;
            }
            func describe(x) {
                if (!(x is String s)) return 'other';
                else return s + '!';
            }
            func sum(x, y) {
                if (x is Number a && y is Number b && a < b) return a + b;
                if (x is Number a) return a;
                return -1;
            }
            func capture(x) {
                if (x is Number n) {
                    var f = () => n + 1;
                    return f();
                }
                return 0;
            }
            func closures() {
                var items = [2, 3, null];
                var i = 0;
                var readers = [];
                while (items[i++] is Number n) readers.push(() => n);
                return readers[0]() * 10 + readers[1]();
            }
            func count() {
                var items = [1, null, 2, 'end'];
                var i = 0;
                var total = 0;
                while (i < 4) {
                    var item = items[i++];
                    if (item is String) break;
                    if (!(item is Number n)) continue;
                    total += n;
                }
                return total;
            }
            export func run() {
                var is = {is: 4};
                var items = [2, 3, 'end'];
                var i = 0;
                var total = 0;
                while (items[i++] is Number n) total += n;
                return [positive(4), positive(-1), positive('1'), describe('hi'), describe(null),
                    sum(2, 3), sum(5, null), sum(null, 4), capture(42), total, i, is.is, closures(), count()];
            }
            """, mode);
        ScriptAssert.Equal(new object[] { 4, 0, 0, "hi!", "other", 5, 5, -1, 43, 5, 3, 4, 23, 3 },
            TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task IsNotNegatesOnlyTheMatchAndPreservesShortCircuiting(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func positive(raw) {
                if (raw is not Number n || n <= 0) return 0;
                return n;
            }
            func length(raw) {
                if (raw is not String s) return -1;
                else return s.length;
            }
            func doubleNegative(raw) {
                if (!(raw is not Number n)) return n;
                return -1;
            }
            export func run() {
                var not = { not: 5 };
                var values = [null, '0', -2, 4];
                var i = 0;
                var total = 0;
                while (i < values.length) {
                    if (values[i++] is not Number n || n < 0) continue;
                    total += n;
                }
                return [positive(3), positive(-1), positive('1'), positive(null),
                    length('abc'), length(null), doubleNegative(7), doubleNegative(null),
                    not.not, total, i, null is not Null, null is not String, '1' is not Number,
                    1 + 2 is not Number == false, 3 is not int32, 3.5 is not int32];
            }
            """, mode);
        ScriptAssert.Equal(new object[] { 3, 0, 0, 0, 3, -1, 7, -1, 5, 4, 4,
            false, true, true, true, false, true }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public void GuardClauseWorksInStandaloneBlock()
    {
        using var workspace = new TestWorkspace();
        using var block = workspace.CreateEngine().CompileBlock("""
            var source = [3];
            if (!(source[0] is Number n)) return -1;
            return n + 2;
            """);
        ScriptAssert.Equal(5, block.Invoke(System.Array.Empty<ScriptDatum>()));
    }

    [Fact]
    public async Task GuardsSupportImportedContractsAndEscapingClosures()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("data.as", "@module(DATA); export type Point { Number x; }");
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            import data from './data';
            func get(value) {
                if (value is not data.Point p) throw 'bad point';
                p.x += 1;
                return (flag) => {
                    if (flag) return p.x + 1;
                    return p.x;
                };
            }
            export func run() {
                var f = get(new data.Point { x: 2 });
                return [f(false), f(true)];
            }
            """);
        ScriptAssert.Equal(new object[] { 3, 4 }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task TypeTestsAreNonThrowingAndUseExactContracts()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            type Point { Number x; }
            type Pair { Number x; Number y; }
            func read(v) {
                if (v is Point p) return p.x;
                if (v is Int32Array a) return a[0];
                if (v is Array a) return a[0];
                return 0;
            }
            func kinds(v) {
                return [v is Null, v is Object, v is Array, v is Number, v is String, v is Boolean];
            }
            func integer(v) {
                if (v is int64 n) return n;
                return null;
            }
            export func run() {
                var buf = new Int32Array(1);
                buf[0] = 7;
                return [kinds(null), kinds(false), kinds('1'), kinds(3), kinds({}), kinds([]),
                    read(new Pair { x: 4, y: 2 }), read({ x: 5 }), read(buf), read([3]), read(null),
                    -1 is uint32, 2.5 is int32, 127 is int8, 128 is int8, 255 is uint8, 256 is uint8,
                    65535 is uint16, 65536 is uint16, '3' is int64, 1 + 2 is Number == true,
                    integer(1) is Number, integer(1) is int64, integer(1.5) is Null];
            }
            """);
        ScriptAssert.Equal(new object[] {
            new object[] { true, false, false, false, false, false },
            new object[] { false, false, false, false, false, true },
            new object[] { false, false, false, false, true, false },
            new object[] { false, false, false, true, false, false },
            new object[] { false, true, false, false, false, false },
            new object[] { false, false, true, false, false, false },
            4, 0, 7, 3, 0, false, false, true, false, true, false, true, false, false, true, false, true, true
        }, TestWorkspace.Execute(domain, "run"));
    }

    [Fact]
    public async Task IntegerBindingsNormalizeExactValuesAndRejectOutOfRangeValues()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func kind(raw) {
                if (raw is uint64 u) return typeof u;
                if (raw is int64 i) return typeof i;
                return 'other';
            }
            func small(raw) {
                if (raw is uint8 b) return b + 1;
                return -1;
            }
            export func run() {
                return [kind(3), kind(-1), kind('3'), kind(1.5), small(255), small(256),
                    1L is Number, 1UL is Number, 18446744073709551615UL is int64,
                    18446744073709551615UL is uint64, 4294967295 is uint32];
            }
            """);
        ScriptAssert.Equal(new object[] { "uint64", "int64", "other", "other", 256, -1,
            false, false, false, true, true }, TestWorkspace.Execute(domain, "run"));
    }

    [Theory]
    [InlineData("if (x is not Number n && n > 0) return x;", "not definitely assigned")]
    [InlineData("if (x is not Number n) return n;", "not definitely assigned")]
    [InlineData("if (x is not Number n) {} return n;", "not definitely assigned")]
    [InlineData("if (x is not Number n) return 0; n++;", "constant")]
    [InlineData("return x is not Number n;", "condition")]
    [InlineData("return x is not Missing;", "Unknown or inaccessible type")]
    [InlineData("if (x is Number n || n > 0) return x;", "not definitely assigned")]
    [InlineData("if (x is Number n || true) return n;", "not definitely assigned")]
    [InlineData("if (!(x is Number n)) return n;", "not definitely assigned")]
    [InlineData("if (x is Number n) {} return n;", "not definitely assigned")]
    [InlineData("if (x is Number n) {} else return () => n;", "not definitely assigned")]
    [InlineData("if (x is Number n) { var n = 3; }", "Duplicate declaration")]
    [InlineData("if (x is Number n) n++;", "constant")]
    [InlineData("if (x is Number n) { var f = () => { n = 2; }; }", "constant")]
    [InlineData("if (x is Number n && x is Number n) return n;", "Duplicate declaration")]
    [InlineData("return x is Number n;", "condition")]
    [InlineData("return x is Callback;", "Function signatures")]
    [InlineData("return x is Missing;", "Unknown or inaccessible type")]
    public async Task InvalidPatternsAreRejected(string statement, string diagnostic)
    {
        using var workspace = new TestWorkspace();
        var error = await Assert.ThrowsAsync<AuroraCompilationException>(() =>
            workspace.CompileModuleAsync("@module(TEST); type Callback(x); export func run(x) { " + statement + " }"));
        Assert.Contains(diagnostic, error.Message);
    }
}
