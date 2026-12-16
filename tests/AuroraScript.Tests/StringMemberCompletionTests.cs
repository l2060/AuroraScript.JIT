using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Pool;
using AuroraScript.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class StringMemberCompletionTests
{
    [Fact]
    public void RegexCacheHitsKeepFlagsDistinctAndDoNotAllocateKeys()
    {
        const string pattern = "cache[a-z]+";
        var regex = RegexManager.Resolve(pattern, "gi");
        Assert.NotSame(regex, RegexManager.Resolve(pattern, "g"));
        Assert.Same(regex, RegexManager.Resolve(new string(pattern.ToCharArray()), "gi"));
        WeakReference<ScriptRegex> slot = null!;
        Assert.Same(regex, RegexManager.ResolveLiteral(pattern, "gi", ref slot));
        slot = new WeakReference<ScriptRegex>(null!);
        Assert.Same(regex, RegexManager.ResolveLiteral(pattern, "gi", ref slot));
        for (var i = 0; i < 100; i++) RegexManager.Resolve(pattern, "gi");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) RegexManager.Resolve(pattern, "gi");
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(regex);
        Assert.Equal(0, bytes);
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RegexLiteralsAndClosuresKeepNativeStorageAndReadMutableFunctionsAtTheCall(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            func replacer(match, p1, p2, p3, offset, input) { return [p1, p2, p3].join(" - "); }
            export func named() {
                const newString = "abc12345#$*%".replace(/([^\d]*)(\d*)([^\w]*)/, replacer);
                console.log(newString);
                return newString;
            }
            export func direct() { return "aba".replace(/a/g, (s) => "X"); }
            export func alias() {
                const pattern = /a/g;
                const fn = (s) => "X";
                return "aba".replace(pattern, fn);
            }
            export func localFunction() {
                func substitute(s) { return "X"; }
                return "aba".replace(/a/g, substitute);
            }
            export func mutableFunction() {
                func substitute(s) { return "X"; }
                substitute = "Y";
                return "aba".replace(/a/g, substitute);
            }
            export func arrayMap() { return [1,2].map((n) => n + 1); }
            export func matches() { return "abc".match(/b/)[0]; }
            export func allMatches() { return "aba".matchAll(/a/g).length; }
            export func checkRegex() { return /abc/.test("abc"); }
            export func nullableSubject(String text) { return /null/.test(text); }
            export func nullablePattern(Regex pattern, replacement) { return "null!".replace(pattern, replacement); }
            export func flags() { return ["aa".replace(/a/, "X"), "aa".replace(/a/g, "X")]; }
            export func mixed(replacement) { return "aba".replace(/a/g, replacement); }
            export func fallback(text, pattern, replacement) { return text.replace(pattern, replacement); }
            export func joined(flag) {
                var pattern = /a/g;
                var fn = (s) => "X";
                if (flag) { pattern = "a"; fn = "Y"; }
                return "aba".replace(pattern, fn);
            }
            """, mode: mode);

        using var scope = domain;
        ScriptAssert.Equal("abc - 12345 - #$*%", TestWorkspace.Execute(domain, "named"));
        domain.GetModule("TEST").Define("replacer", ScriptDatum.FromString("host"));
        ScriptAssert.Equal("host", TestWorkspace.Execute(domain, "named"));
        domain.GetModule("TEST").Define("replacer", ScriptDatum.FromObject(new ScriptObject()));
        ScriptAssert.Equal("abc12345#$*%", TestWorkspace.Execute(domain, "named"));
        ScriptAssert.Equal("XbX", TestWorkspace.Execute(domain, "direct"));
        ScriptAssert.Equal("XbX", TestWorkspace.Execute(domain, "alias"));
        ScriptAssert.Equal("XbX", TestWorkspace.Execute(domain, "localFunction"));
        ScriptAssert.Equal("YbY", TestWorkspace.Execute(domain, "mutableFunction"));
        ScriptAssert.Equal(new object[] { 2, 3 }, TestWorkspace.Execute(domain, "arrayMap"));
        ScriptAssert.Equal("b", TestWorkspace.Execute(domain, "matches"));
        ScriptAssert.Equal(2, TestWorkspace.Execute(domain, "allMatches"));
        ScriptAssert.Equal(true, TestWorkspace.Execute(domain, "checkRegex"));
        ScriptAssert.Equal(false, TestWorkspace.Execute(domain, "nullableSubject", arguments: [ScriptDatum.Null]));
        ScriptAssert.Equal("X!", TestWorkspace.Execute(domain, "nullablePattern",
            arguments: [ScriptDatum.Null, ScriptDatum.FromString("X")]));
        ScriptAssert.Equal(new object[] { "Xa", "XX" }, TestWorkspace.Execute(domain, "flags"));
        ScriptAssert.Equal("XbX", TestWorkspace.Execute(domain, "joined", arguments: [ScriptDatum.FromBoolean(false)]));
        ScriptAssert.Equal("YbY", TestWorkspace.Execute(domain, "joined", arguments: [ScriptDatum.FromBoolean(true)]));
        var text = ScriptDatum.FromString("aba");
        var pattern = ScriptDatum.FromRegex(RegexManager.Resolve("a", "g"));
        foreach (var value in new[] { default(ScriptDatum), ScriptDatum.FromString("X"), ScriptDatum.FromNumber(42.5),
                     ScriptDatum.FromBoolean(true), ScriptDatum.FromObject(new ScriptObject()) })
        {
            var expected = TestWorkspace.Execute(domain, "fallback", arguments: [text, pattern, value]);
            ScriptAssert.Equal(ScriptDatum.ToString(expected), TestWorkspace.Execute(domain, "mixed", arguments: [value]));
        }
#if NET9_0_OR_GREATER
        if (mode != CompilationMode.Persistence) return;
        var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
            .GetTypes().SelectMany(type => type.GetMethods()).ToArray();
        MethodBase[] Calls(string name) => methods
            .Where(m => m.Name == name || m.Name.StartsWith(name + "$", StringComparison.Ordinal))
            .SelectMany(StringOptimizationTests.GetCalls).ToArray();
        foreach (var (name, core, parameter) in new[] {
            ("named", "ReplaceCore", typeof(ScriptDatum)), ("direct", "ReplaceCore", typeof(ClosureFunction)),
            ("alias", "ReplaceCore", typeof(ClosureFunction)), ("localFunction", "ReplaceCore", typeof(ClosureFunction)),
            ("arrayMap", "MapCore", typeof(ClosureFunction)),
            ("matches", "MatchCore", typeof(ScriptRegex)), ("allMatches", "MatchAllCore", typeof(ScriptRegex)),
            ("checkRegex", "Test", typeof(string)) })
        {
            var calls = Calls(name);
            Assert.Contains(calls, c => c.Name == core && c.GetParameters()[^1].ParameterType == parameter);
            Assert.DoesNotContain(calls, c => c.Name.Contains("InvokeProperty"));
            if (name is "direct" or "alias" or "localFunction") Assert.DoesNotContain(calls, c => c.Name == "FromObject");
        }
        var named = Calls("named");
        Assert.Contains(named, c => c.Name == nameof(RegexManager.ResolveLiteral));
        Assert.Contains(named, c => c.Name == "LogCore" && c.GetParameters()[^1].ParameterType == typeof(string));
        Assert.DoesNotContain(named, c => c.Name is "FromObject" or "RequireStringReceiver");
        Assert.Contains(Calls("fallback"), c => c.Name.Contains("InvokeProperty"));
#endif
    }

    [Fact]
    public void UnchangedLiteralReplaceAndPaddingDoNotAllocate()
    {
        const string value = "Aurora";
        for (var i = 0; i < 100; i++)
        {
            StringValue.ReplaceCore(value, "missing", "other");
            StringValue.PadLeftCore(value, 2, "0");
            StringValue.PadRightCore(value, 2, "0");
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        string replaced = "", left = "", right = "";
        for (var i = 0; i < 1000; i++)
        {
            replaced = StringValue.ReplaceCore(value, "missing", "other");
            left = StringValue.PadLeftCore(value, 2, "0");
            right = StringValue.PadRightCore(value, 2, "0");
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Same(value, replaced);
        Assert.Same(value, left);
        Assert.Same(value, right);
    }

    [Fact]
    public void AllOwnPrototypeMembersHaveGeneratedNativeMetadata()
    {
        string[] expected = ["length", "substring", "slice", "charCodeAt", "contains", "indexOf",
            "lastIndexOf", "startsWith", "endsWith", "trim", "trimLeft", "trimRight", "toString",
            "toLowerCase", "toUpperCase", "split", "match", "matchAll", "replace", "padLeft", "padRight"];
        var members = typeof(StringValue).Assembly.GetCustomAttributes<AuroraGeneratedNativeMethodAttribute>()
            .Where(member => member.DeclaringType == typeof(StringValue)).ToArray();
        Assert.Equal(expected.OrderBy(name => name), members.Select(member => member.MemberName).Distinct().OrderBy(name => name));
        Assert.All(members, member => Assert.Equal(typeof(string), member.ReceiverType));
        Assert.All(members.Where(member => member.MemberName is "match" or "matchAll"),
            member => Assert.Equal(AuroraExportValueKind.Datum, member.ReturnKind));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RemainingMembersPreserveValuesExceptionsAndDatumFallback(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func split(String text, String separator) { return text.split(separator); }
            export func weakSplit(String text, separator) { return text.split(separator); }
            export func dynamicSplit(text, separator) { return text.split(separator); }
            export native func left(String text, int32 width, String pad) String { return text.padLeft(width, pad); }
            export native func right(String text, int32 width, String pad) String { return text.padRight(width, pad); }
            export func weakLeft(String text, width, pad) { return text.padLeft(width, pad); }
            export func weakRight(String text, width, pad) { return text.padRight(width, pad); }
            export func dynamicLeft(text, width, pad) { return text.padLeft(width, pad); }
            export func dynamicRight(text, width, pad) { return text.padRight(width, pad); }
            export native func replace(String text, String search, String replacement) String { return text.replace(search, replacement); }
            export func weakReplace(String text, search, replacement) { return text.replace(search, replacement); }
            export func dynamicReplace(text, search, replacement) { return text.replace(search, replacement); }
            export func match(String text, String pattern) { return text.match(pattern); }
            export func weakMatch(String text, pattern) { return text.match(pattern); }
            export func dynamicMatch(text, pattern) { return text.match(pattern); }
            export func all(String text, String pattern) { return text.matchAll(pattern); }
            export func weakAll(String text, pattern) { return text.matchAll(pattern); }
            export func dynamicAll(text, pattern) { return text.matchAll(pattern); }
            export func shapes(String text) {
                return [text.split(), text.split(...['a']), text.split('a', 1), text.padLeft(),
                    text.padRight(), text.replace(), text.replace('a'), text.match(), text.matchAll(),
                    text.match(...['a']), text.matchAll('a', 1)];
            }
            export func dynamicShapes(text) {
                return [text.split(), text.split(...['a']), text.split('a', 1), text.padLeft(),
                    text.padRight(), text.replace(), text.replace('a'), text.match(), text.matchAll(),
                    text.match(...['a']), text.matchAll('a', 1)];
            }
            export func splitChain(String text) { return text.split(',').join('|'); }
            export func borrowed(String text) { var split = text.split; var replace = text.replace; return [split(','), replace('a', 'x')]; }
            export func unknownReceiver(text) { return [text.split(','), text.replace('a', 'b')]; }
            """, mode);
        using var scope = domain;
        ScriptDatum[] weak = [ScriptDatum.Null, ScriptDatum.FromBoolean(true), ScriptDatum.FromNumber(3.75),
            ScriptDatum.FromInt64(9007199254740993), ScriptDatum.FromUInt64(ulong.MaxValue),
            ScriptDatum.FromObject(new ScriptObject())];
        foreach (var input in new[] { "", "aba,a", "undefined true 3.75 9007199254740993", "中文😀" })
        {
            var text = ScriptDatum.FromString(input);
            SameCall(domain, "shapes", "dynamicShapes", text);
            foreach (var part in new[] { "", "a", ",", "😀" })
            {
                var search = ScriptDatum.FromString(part);
                SameCall(domain, "split", "dynamicSplit", text, search);
                SameCall(domain, "replace", "dynamicReplace", text, search, ScriptDatum.FromString("xy"));
                SameCall(domain, "match", "dynamicMatch", text, search);
                SameCall(domain, "all", "dynamicAll", text, search);
            }
            foreach (var argument in weak)
            {
                SameCall(domain, "weakSplit", "dynamicSplit", text, argument);
                SameCall(domain, "weakMatch", "dynamicMatch", text, argument);
                SameCall(domain, "weakAll", "dynamicAll", text, argument);
                SameCall(domain, "weakReplace", "dynamicReplace", text, argument, argument);
            }
            foreach (var pattern in new[] { "(?<letter>a)(b)?", "z", "" })
                foreach (var flags in new[] { "", "g" })
                {
                    var regex = ScriptDatum.FromObject(new ScriptRegex(new Regex(pattern), flags));
                    SameCall(domain, "weakMatch", "dynamicMatch", text, regex);
                    SameCall(domain, "weakAll", "dynamicAll", text, regex);
                    SameCall(domain, "weakReplace", "dynamicReplace", text, regex, ScriptDatum.FromString("[$1]"));
                }
            foreach (var width in new[] { int.MinValue, -1, 0, 3, 12 })
                foreach (var pad in new[] { "", "0", "xy", "😀" })
                    foreach (var side in new[] { "Left", "Right" })
                        SameCall(domain, side.ToLowerInvariant(), "dynamic" + side, text,
                            ScriptDatum.FromNumber(width), ScriptDatum.FromString(pad));
            foreach (var width in weak.Concat([ScriptDatum.FromNumber(double.NaN), ScriptDatum.FromNumber(3.9),
                ScriptDatum.FromUInt64(0x100000003), ScriptDatum.FromNumber(double.PositiveInfinity)]))
                foreach (var side in new[] { "Left", "Right" })
                    SameCall(domain, "weak" + side, "dynamic" + side, text, width, ScriptDatum.FromString("0"));
        }
        ScriptAssert.Equal(new object[] { "a", "b" }, TestWorkspace.Execute(domain, "split", arguments: [ScriptDatum.FromString("a,b"), ScriptDatum.FromString(",")]));
        ScriptAssert.Equal("a|b", TestWorkspace.Execute(domain, "splitChain", arguments: [ScriptDatum.FromString("a,b")]));
        ScriptAssert.Equal(new object[] { new object[] { "a", "b" }, "x,b" },
            TestWorkspace.Execute(domain, "borrowed", arguments: [ScriptDatum.FromString("a,b")]));
        var noMatch = TestWorkspace.Execute(domain, "match", arguments: [ScriptDatum.FromString("abc"), ScriptDatum.FromString("z")]);
        Assert.Equal(ValueKind.Object, noMatch.Kind);
        Assert.Same(ScriptObject.Null, noMatch.Object);
        ScriptAssert.Equal(null, TestWorkspace.Execute(domain, "all", arguments: [ScriptDatum.FromString("abc"), ScriptDatum.FromString("z")]));
        var custom = new ScriptObject();
        custom.Define("split", ScriptDatum.FromBonding((ScriptContext ctx, ScriptObject self, Span<ScriptDatum> args, ref ScriptDatum result) => result = ScriptDatum.FromString("custom split")));
        custom.Define("replace", ScriptDatum.FromBonding((ScriptContext ctx, ScriptObject self, Span<ScriptDatum> args, ref ScriptDatum result) => result = ScriptDatum.FromString("custom replace")));
        ScriptAssert.Equal(new object[] { "custom split", "custom replace" },
            TestWorkspace.Execute(domain, "unknownReceiver", arguments: [ScriptDatum.FromObject(custom)]));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(type => type.GetMethods()).ToArray();
            foreach (var name in new[] { "left", "right", "replace" })
            {
                var calls = StringOptimizationTests.GetCalls(methods.Single(method => method.Name == name + "$native"));
                Assert.Contains(calls, call => call.DeclaringType == typeof(StringValue));
                Assert.DoesNotContain(calls, call => call.DeclaringType == typeof(CallOps) || call.DeclaringType == typeof(ScriptDatum));
            }
            foreach (var (name, core, argumentType) in new[] {
                ("split", "SplitCore", typeof(string)), ("match", "MatchCore", typeof(string)),
                ("all", "MatchAllCore", typeof(string)) })
            {
                var calls = methods.Where(method => method.Name == name || method.Name.StartsWith(name + "$", StringComparison.Ordinal))
                    .SelectMany(StringOptimizationTests.GetCalls).ToArray();
                Assert.Contains(calls, call => call.DeclaringType == typeof(StringValue) && call.Name == core && call.GetParameters()[^1].ParameterType == argumentType);
                Assert.DoesNotContain(calls, call => call.DeclaringType == typeof(CallOps));
            }
            foreach (var name in new[] { "weakMatch", "weakAll", "weakReplace" })
            {
                var calls = methods.Where(method => method.Name == name || method.Name.StartsWith(name + "$", StringComparison.Ordinal))
                    .SelectMany(StringOptimizationTests.GetCalls).ToArray();
                Assert.Contains(calls, call => call.DeclaringType == typeof(CallOps) && call.Name.Contains("InvokeProperty"));
                Assert.DoesNotContain(calls, call => call.DeclaringType == typeof(StringValue));
            }

        }
#endif
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task RegexCallbacksPreserveCapturesOrderingReentrancyAndPoolCleanup(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func run(String text) {
                var captures = [];
                var replaced = text.replace(/(a)(b)?/g, (whole, a, b, index, input) => {
                    captures.push([whole, a, b, index, input]);
                    return 'a'.replace(/a/g, () => 'X');
                });
                return [replaced, captures, text.replace('a', () => 'X')];
            }
            export func large(String text) {
                var captures = [];
                var replaced = text.replace(/(a)(b)?(c)?(d)?(e)?(f)?(g)?/g, (whole, a, b, c, d, e, f, g, index, input) => {
                    captures.push([whole, a, b, c, d, e, f, g, index, input]); return 'X';
                });
                return [replaced, captures];
            }
            export func throws(String text) {
                return text.replace(/(a)(b)?(c)?(d)?(e)?(f)?(g)?/g, () => { throw 'callback failed'; });
            }
            export func metadata(String text) {
                var match = text.match(/(?<letter>a)(b)?/);
                var all = text.matchAll(/(?<letter>a)(b)?/g);
                return [match[0], match.index, match.input, match.groups.letter,
                    all.length, all[1][0], all[1].index, all[1].input, all[1].groups.letter];
            }
            export func ordered() {
                var order = '';
                func receiver() { order += 'r'; return 'abc'; }
                func search() { order += 's'; return /a/; }
                func replacement() { order += 'v'; return 'x'; }
                var result = receiver().replace(search(), replacement()); return [result, order];
            }
            export func nestedThrow() {
                return "aa".replace(/a/g, (outer) => {
                    try { "b".replace(/b/, () => { throw "inner"; }); } catch (e) { }
                    return outer + "X";
                });
            }
            export func replacementShapes(String text) {
                return [text.replace(/a/, 'X'), text.replace(/a/g, 'X'), text.replace(/(a)/g, '[$1]'),
                    text.replace(/z/g, 'X'), text.replace(/a/g, 42), text.replace(/a/g, null)];
            }
            """, mode);
        using var scope = domain;
        ScriptAssert.Equal(new object?[] { "X X", new object?[] {
            new object?[] { "ab", "a", "b", 0, "ab a" }, new object?[] { "a", "a", null, 3, "ab a" } }, "ab a" },
            TestWorkspace.Execute(domain, "run", arguments: [ScriptDatum.FromString("ab a")]));
        for (var i = 0; i < 3; i++)
        {
            Assert.NotNull(Record.Exception(() => TestWorkspace.Execute(domain, "throws", arguments: [ScriptDatum.FromString("abcdefg")])));
            ScriptAssert.Equal(new object?[] { "X X", new object?[] {
                new object?[] { "abcdefg", "a", "b", "c", "d", "e", "f", "g", 0, "abcdefg a" },
                new object?[] { "a", "a", null, null, null, null, null, null, 8, "abcdefg a" } } },
                TestWorkspace.Execute(domain, "large", arguments: [ScriptDatum.FromString("abcdefg a")]));
        }
        ScriptAssert.Equal(new object[] { "ab", 0, "ab a", "a", 2, "a", 3, "ab a", "a" },
            TestWorkspace.Execute(domain, "metadata", arguments: [ScriptDatum.FromString("ab a")]));
        ScriptAssert.Equal(new object[] { "xbc", "rsv" }, TestWorkspace.Execute(domain, "ordered"));
        ScriptAssert.Equal("aXaX", TestWorkspace.Execute(domain, "nestedThrow"));
        ScriptAssert.Equal(new object[] { "Xba", "XbX", "[a]b[a]", "aba", "42b42", "nullbnull" },
            TestWorkspace.Execute(domain, "replacementShapes", arguments: [ScriptDatum.FromString("aba")]));
    }

    private static void SameCall(ScriptDomain domain, string native, string dynamic, params ScriptDatum[] args)
    {
        ScriptDatum expected = default, actual = default;
        var expectedError = Record.Exception(() => expected = TestWorkspace.Execute(domain, dynamic, arguments: args));
        var actualError = Record.Exception(() => actual = TestWorkspace.Execute(domain, native, arguments: args));
        Assert.Equal(expectedError?.GetType(), actualError?.GetType());
        if (expectedError == null) SameDatum(expected, actual);
    }

    private static void SameDatum(ScriptDatum expected, ScriptDatum actual)
    {
        Assert.Equal(expected.Kind, actual.Kind);
        if (expected.Object is ScriptArray left)
        {
            var right = Assert.IsType<ScriptArray>(actual.Object);
            Assert.Equal(left.Length, right.Length);
            for (var i = 0; i < left.Length; i++) SameDatum(left.GetElement(i), right.GetElement(i));
        }
        else Assert.Equal(ScriptDatum.ToString(expected), ScriptDatum.ToString(actual));
    }
}
