using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace AuroraScript.LanguageServices.Tests;

public sealed class TextMateGrammarTests
{
    [Fact]
    public void ControlFlowAndCompoundOperatorsAreWholeTokens()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GetGrammarPath()));
        var repository = document.RootElement.GetProperty("repository");
        foreach (var sample in new[] { "switch (x) {", "case 1, 2:", "default:", "sync (gate, 0) {", "failed {" })
            AssertPattern(repository, "branches", "keyword.control.conditional.aurora", sample);
        AssertPattern(repository, "keywords", "keyword.control.loop.aurora", "do {");
        var pattern = repository.GetProperty("operators").GetProperty("patterns")[0].GetProperty("match").GetString()!;
        foreach (var op in new[] { "?", "??", "??=", "===", "!==", "&=", "|=", "^=", "<<=", ">>=", ">>>=" })
            Assert.Equal(op, Regex.Match(op, pattern).Value);
    }

    [Fact]
    public void AuroraGrammarContainsCoreScopes()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GetGrammarPath()));
        var repository = document.RootElement.GetProperty("repository");

        Assert.Equal("source.aurora", document.RootElement.GetProperty("scopeName").GetString());
        Assert.Contains("tdoc", document.RootElement.GetProperty("fileTypes").EnumerateArray().Select(item => item.GetString()));
        AssertPattern(repository, "builtins", "support.type.aurora", "Path");
        AssertPattern(repository, "types", "support.type.aurora", "void");
        AssertPattern(repository, "builtins", "support.type.builtin.object.aurora", "JSON console Math HotPatch");
        AssertPattern(repository, "builtins", "variable.language.aurora", "$arg global");
        AssertPattern(repository, "function-calls", "entity.name.function.member.aurora", ".log(");
        AssertPattern(repository, "function-calls", "variable.other.property.aurora", ".PI");
        AssertPattern(repository, "function-calls", "entity.name.function.aurora", " abc(");
        AssertPattern(
            repository,
            "declarations",
            "keyword.declaration.type.aurora",
            "export type Point {");
        AssertPattern(
            repository,
            "declarations",
            "keyword.declaration.type.aurora",
            "declare type Stats {");
        AssertPattern(
            repository,
            "declarations",
            "entity.name.type.aurora",
            "export type Predicate(Number value) Boolean;");
        AssertPattern(
            repository,
            "declarations",
            "entity.name.type.aurora",
            "declare type Callback(Number value) Boolean;");
        AssertPattern(
            repository,
            "declarations",
            "entity.name.function.aurora",
            "export native func add(Number value) Number {");
        AssertPattern(
            repository,
            "declarations",
            "entity.name.function.aurora",
            "declare func log(value);");
        AssertPattern(repository, "comments", "comment.line.double-slash.aurora", "// comment");
        AssertBeginPattern(repository, "comments", "comment.block.aurora", "/* comment */");
        AssertPattern(repository, "keywords", "keyword.operator.word.aurora", "typeof value in obj");
        AssertPattern(repository, "keywords", "keyword.control.return.aurora", "return value");
        AssertPattern(repository, "keywords", "keyword.control.throw.aurora", "throw error");
        AssertPattern(repository, "keywords", "keyword.operator.type-check.aurora", "value as Number");
        AssertPattern(repository, "keywords", "keyword.operator.type-check.aurora", "value is Number n");
        AssertPattern(repository, "keywords", "keyword.operator.type-check.aurora", "value is not Actor actor");
        AssertPatternDoesNotMatch(repository, "keywords", "keyword.operator.type-check.aurora", "obj.is(value)");
        AssertPatternDoesNotMatch(repository, "keywords", "keyword.operator.type-check.aurora", "var not = obj.not;");
        AssertPattern(repository, "keywords", "keyword.operator.type-check.aurora", "value as uint32");
        AssertPatternDoesNotMatch(repository, "keywords", "keyword.operator.type-check.aurora", "as(value)");
        AssertPattern(repository, "map-keys", "variable.other.member.map-key.aurora", "name: value");
        AssertPattern(repository, "map-keys", "meta.object-literal.key.string.aurora", "\"path\": value");
        AssertPattern(repository, "map-keys", "meta.object-literal.key.literal.aurora", "3: value");
        AssertPattern(repository, "map-keys", "meta.object-literal.key.literal.aurora", "0xFDE5380C: value");
        AssertPattern(repository, "numbers", "constant.numeric.hex.aurora", "0xFDE5380C");
        AssertPattern(repository, "numbers", "constant.numeric.hex.aurora", "0xD76AA478u");
        AssertPattern(repository, "numbers", "constant.numeric.decimal.aurora", "123");
        AssertPattern(repository, "numbers", "constant.numeric.decimal.aurora", "4294967295U");
        AssertPattern(repository, "numbers", "constant.numeric.decimal.aurora", "12.34");
        AssertPattern(repository, "punctuation", "punctuation.section.brace.aurora", "{");
        AssertPattern(repository, "punctuation", "punctuation.section.bracket.aurora", "[");
        AssertPattern(repository, "punctuation", "punctuation.section.bracket.aurora", "]");
        AssertPattern(repository, "punctuation", "punctuation.section.parenthesis.aurora", "(");
        AssertBlockStringPattern(repository, "  |> text", "  |>错误");
        AssertBlockStringPattern(repository, "\t|>\t\treturn \"origin\";", "|>return");
        AssertBlockStringPattern(repository, "\t|> \treturn \"origin\";", "|>");
        AssertBeginPattern(repository, "strings", "meta.string.template.aurora", "`hello ${abc()}`");
        AssertNestedBeginPattern(repository, "strings", "meta.embedded.expression.aurora", "${abc()}");

        AssertPattern(repository, "tdoc", "keyword.control.tdoc.aurora", "tdoc");
        AssertPattern(repository, "tdoc", "keyword.modifier.readonly.tdoc.aurora", "readonly");
        AssertPattern(repository, "tdoc", "meta.tdoc.member.aurora", "id \"UX01\"");
        AssertPattern(repository, "tdoc", "meta.tdoc.member.aurora", "count -1");
        AssertPattern(repository, "tdoc", "meta.tdoc.typed-member.aurora", "Number count n");
    }

    [Fact]
    public void AuroraGrammarRegularExpressionsCompile()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GetGrammarPath()));

        foreach (var (propertyName, pattern) in EnumerateRegexPatterns(document.RootElement))
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant);
            Assert.True(pattern.Length > 0, propertyName);
        }
    }

    [Theory]
    [InlineData("var Number rate = 1.5;", "Number", "rate")]
    [InlineData("export const int32 limit = 1;", "int32", "limit")]
    [InlineData("var geo.Point origin = null;", "Point", "origin")]
    [InlineData("const Array cases;", "Array", "cases")]
    [InlineData("for (var Number item in values)", "Number", "item")]
    public void TypedVariablesColorTypeAndBindingSeparately(string source, string type, string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GetGrammarPath()));
        var repository = document.RootElement.GetProperty("repository");
        var rule = FindPattern(repository.GetProperty("declarations"), "meta.declaration.typed-variable.aurora")!.Value;
        var match = Regex.Match(source, rule.GetProperty("match").GetString()!);
        Assert.True(match.Success);
        Assert.Equal(type, match.Groups[5].Value);
        Assert.Equal(name, match.Groups[6].Value);
        Assert.Equal("support.type.aurora", rule.GetProperty("captures").GetProperty("5").GetProperty("name").GetString());
        Assert.Equal("variable.other.aurora", rule.GetProperty("captures").GetProperty("6").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("var Number = 1;")]
    [InlineData("const { a, b } = pair;")]
    [InlineData("for (var item in values)")]
    public void UntypedBindingsDoNotConsumeTypeTokens(string source)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GetGrammarPath()));
        AssertPatternDoesNotMatch(document.RootElement.GetProperty("repository"),
            "declarations", "meta.declaration.typed-variable.aurora", source);
    }

    [Theory]
    [InlineData("first arr[0]", "first", "arr")]
    [InlineData("first arr [0]", "first", "arr")]
    [InlineData("result value-1", "result", "value")]
    [InlineData("result value - 1", "result", "value")]
    [InlineData("Number first arr[0]", "Number", "first")]
    [InlineData("Number first arr [0]", "Number", "first")]
    [InlineData("score times(value)", "score", "times")]
    [InlineData("Vec2 vec { x 1000 }", "Vec2", "vec")]
    [InlineData("Int64 i64 9007199254740993", "Int64", "i64")]
    [InlineData("UInt64 ui64 9807199254740993", "UInt64", "ui64")]
    public void TDocTypedMembersColorTypeAndKeySeparately(string source, string typeName, string memberName)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GetGrammarPath()));
        var repository = document.RootElement.GetProperty("repository");
        var rule = FindPattern(repository.GetProperty("tdoc"), "meta.tdoc.typed-member.aurora")!.Value;
        var match = Regex.Match(source, rule.GetProperty("match").GetString()!);
        Assert.True(match.Success);
        Assert.Equal(typeName, match.Groups[1].Value);
        Assert.Equal(memberName, match.Groups[2].Value);
        Assert.Equal("support.type.aurora", rule.GetProperty("captures").GetProperty("1").GetProperty("name").GetString());
        Assert.Equal("variable.other.member.tdoc.aurora", rule.GetProperty("captures").GetProperty("2").GetProperty("name").GetString());
    }

    [Fact]
    public void TDocNumericTypesAndNestedMembersHaveFallbackColors()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GetGrammarPath()));
        var repository = document.RootElement.GetProperty("repository");
        foreach (var type in new[] { "Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32",
            "Int64", "UInt64", "Float32", "Float64", "int64", "uint64", "float32" })
        {
            AssertPattern(repository, "builtins", "support.type.aurora", type);
            AssertPatternDoesNotMatch(repository, "tdoc", "meta.tdoc.member.aurora", type + " 42");
        }
        AssertPattern(repository, "tdoc", "meta.tdoc.member.aurora", "numbers { Int64 i64 1 }");
        AssertPatternDoesNotMatch(repository, "tdoc", "meta.tdoc.typed-member.aurora", "score getScore()");
        AssertPatternDoesNotMatch(repository, "tdoc", "meta.tdoc.typed-member.aurora", "score sum(1, 2)");
        AssertPatternDoesNotMatch(repository, "tdoc", "meta.tdoc.typed-member.aurora", "return values[0]");
        AssertPatternDoesNotMatch(repository, "tdoc", "meta.tdoc.typed-member.aurora", "return values [0]");
        AssertPatternDoesNotMatch(repository, "tdoc", "meta.tdoc.typed-member.aurora", "var values = [0]");
    }

    [Fact]
    public void VisualStudioRegistersStandaloneTDocExtension()
    {
        var packageDefinitionPath = GetVisualStudioPath("AuroraScript.TextMate.pkgdef");

        Assert.True(File.Exists(packageDefinitionPath), packageDefinitionPath);
        var packageDefinition = File.ReadAllText(packageDefinitionPath);
        Assert.Contains("\".tdoc\"=\"source.aurora\"", packageDefinition, StringComparison.Ordinal);

        var contentTypePath = GetVisualStudioPath(Path.Combine("Language", "AuroraContentTypeDefinition.cs"));
        Assert.True(File.Exists(contentTypePath), contentTypePath);
        var contentType = File.ReadAllText(contentTypePath);
        Assert.Contains("TypedDocumentFileExtension = \".tdoc\"", contentType, StringComparison.Ordinal);
    }

    private static void AssertPattern(JsonElement repository, string sectionName, string scopeName, string sample)
    {
        var patterns = FindPatterns(repository.GetProperty(sectionName), scopeName).ToList();
        Assert.NotEmpty(patterns);
        Assert.True(
            patterns.Any(pattern =>
                pattern.TryGetProperty("match", out var matchPattern) &&
                Regex.Match(sample, matchPattern.GetString()!, RegexOptions.CultureInvariant).Success),
            $"{scopeName} did not match '{sample}'.");
    }

    private static void AssertPatternDoesNotMatch(
        JsonElement repository,
        string sectionName,
        string scopeName,
        string sample)
    {
        var pattern = FindPattern(repository.GetProperty(sectionName), scopeName);
        Assert.NotNull(pattern);
        var match = Regex.Match(
            sample,
            pattern!.Value.GetProperty("match").GetString()!,
            RegexOptions.CultureInvariant);
        Assert.False(match.Success, $"{scopeName} unexpectedly matched '{sample}'.");
    }

    private static void AssertBeginPattern(JsonElement repository, string sectionName, string scopeName, string sample)
    {
        var pattern = FindPattern(repository.GetProperty(sectionName), scopeName);
        Assert.NotNull(pattern);
        var match = Regex.Match(sample, pattern!.Value.GetProperty("begin").GetString()!, RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"{scopeName} did not begin-match '{sample}'.");
    }

    private static void AssertNestedBeginPattern(JsonElement repository, string sectionName, string scopeName, string sample)
    {
        var pattern = FindPatternRecursive(repository.GetProperty(sectionName), scopeName);
        Assert.NotNull(pattern);
        var match = Regex.Match(sample, pattern!.Value.GetProperty("begin").GetString()!, RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"{scopeName} did not begin-match '{sample}'.");
    }

    private static void AssertBlockStringPattern(JsonElement repository, string validSample, string invalidSample)
    {
        var strings = repository.GetProperty("strings");
        var blockPattern = strings.GetProperty("patterns").EnumerateArray().First(pattern =>
            pattern.TryGetProperty("begin", out var begin) &&
            begin.GetString()!.Contains("\\|>"));
        var beginPattern = blockPattern.GetProperty("begin").GetString()!;
        Assert.True(Regex.Match(validSample, beginPattern, RegexOptions.CultureInvariant).Success);
        Assert.False(Regex.Match(invalidSample, beginPattern, RegexOptions.CultureInvariant).Success);

        var endPattern = blockPattern.GetProperty("end").GetString()!;
        Assert.DoesNotMatch(endPattern, validSample);
        Assert.Matches(endPattern, invalidSample);
        var captures = blockPattern.GetProperty("beginCaptures");
        Assert.Equal("keyword.operator.block-string.aurora", captures.GetProperty("2").GetProperty("name").GetString());

        var prefixPattern = blockPattern.GetProperty("patterns").EnumerateArray().First(pattern =>
            pattern.TryGetProperty("captures", out var patternCaptures) &&
            patternCaptures.TryGetProperty("1", out var capture) &&
            capture.GetProperty("name").GetString() == "keyword.operator.block-string.aurora");
        var prefixCaptures = prefixPattern.GetProperty("captures");
        Assert.Equal("keyword.operator.block-string.aurora", prefixCaptures.GetProperty("1").GetProperty("name").GetString());
        Assert.Equal("|>", Regex.Match(validSample, prefixPattern.GetProperty("match").GetString()!, RegexOptions.CultureInvariant).Groups[1].Value);

        var contentPattern = blockPattern.GetProperty("patterns").EnumerateArray().First(pattern =>
            pattern.TryGetProperty("name", out var name) &&
            name.GetString() == "string.quoted.block.aurora");
        Assert.True(Regex.Match(validSample, contentPattern.GetProperty("match").GetString()!, RegexOptions.CultureInvariant).Success);
    }

    private static JsonElement? FindPattern(JsonElement section, string scopeName)
    {
        foreach (var pattern in FindPatterns(section, scopeName))
        {
            return pattern;
        }

        return null;
    }

    private static IEnumerable<JsonElement> FindPatterns(JsonElement section, string scopeName)
    {
        if (!section.TryGetProperty("patterns", out var patterns))
        {
            yield break;
        }

        foreach (var pattern in patterns.EnumerateArray())
        {
            if (pattern.TryGetProperty("name", out var name) &&
                string.Equals(name.GetString(), scopeName, StringComparison.Ordinal))
            {
                yield return pattern;
                continue;
            }

            foreach (var capturePropertyName in new[] { "captures", "beginCaptures", "endCaptures" })
            {
                if (!pattern.TryGetProperty(capturePropertyName, out var captures))
                {
                    continue;
                }

                var matched = false;
                foreach (var capture in captures.EnumerateObject())
                {
                    if (capture.Value.TryGetProperty("name", out var captureName) &&
                        string.Equals(captureName.GetString(), scopeName, StringComparison.Ordinal))
                    {
                        yield return pattern;
                        matched = true;
                        break;
                    }
                }

                if (matched)
                {
                    break;
                }
            }
        }
    }

    private static JsonElement? FindPatternRecursive(JsonElement section, string scopeName)
    {
        var direct = FindPattern(section, scopeName);
        if (direct.HasValue)
        {
            return direct;
        }

        if (!section.TryGetProperty("patterns", out var patterns))
        {
            return null;
        }

        foreach (var pattern in patterns.EnumerateArray())
        {
            var nested = FindPatternRecursive(pattern, scopeName);
            if (nested.HasValue)
            {
                return nested;
            }
        }

        return null;
    }

    private static IEnumerable<(string PropertyName, string Pattern)> EnumerateRegexPatterns(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if ((property.NameEquals("match") ||
                    property.NameEquals("begin") ||
                    property.NameEquals("end")) &&
                    property.Value.ValueKind == JsonValueKind.String)
                {
                    yield return (property.Name, property.Value.GetString()!);
                }

                foreach (var nested in EnumerateRegexPatterns(property.Value))
                {
                    yield return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var nested in EnumerateRegexPatterns(item))
                {
                    yield return nested;
                }
            }
        }
    }

    private static string GetGrammarPath()
    {
        var directory = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            var candidate = Path.GetFullPath(Path.Combine(
                directory,
                "visualstudio-extension",
                "AuroraScript.VisualStudio",
                "Grammars",
                "AuroraScript.tmLanguage.json"));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var parent = Directory.GetParent(directory);
            if (parent == null)
            {
                break;
            }

            directory = parent.FullName;
        }

        throw new FileNotFoundException("AuroraScript.tmLanguage.json was not found from test output path.", directory);
    }

    private static string GetVisualStudioPath(string relativePath)
    {
        var directory = AppContext.BaseDirectory;
        for (var i = 0; i < 12; i++)
        {
            var candidate = Path.GetFullPath(Path.Combine(
                directory,
                "language-tools",
                "AuroraScript.VisualStudio",
                relativePath));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var parent = Directory.GetParent(directory);
            if (parent == null)
            {
                break;
            }

            directory = parent.FullName;
        }

        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "language-tools",
            "AuroraScript.VisualStudio",
            relativePath));
    }
}
