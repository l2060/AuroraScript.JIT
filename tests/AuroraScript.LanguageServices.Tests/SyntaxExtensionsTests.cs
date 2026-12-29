using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Features.Completion;
using AuroraScript.LanguageServices.Features.Formatting;
using AuroraScript.LanguageServices.Features.SemanticTokens;
using AuroraScript.LanguageServices.Text;

namespace AuroraScript.LanguageServices.Tests;

public sealed class SyntaxExtensionsTests : IDisposable
{
    private readonly AuroraLanguageService _service = new(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
    private readonly string _path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".as");

    public void Dispose() => _service.Dispose();

    [Fact]
    public void SwitchHeadersAndOperatorsHaveDistinctTokensAndHelp()
    {
        const string source = "func run(x) { do { x ??= 0; x >>>= 1; } while (x !== 0); switch (x) { case 0: return x === 0 ? x : 1; default: throw x; } }";
        _service.OpenOrUpdateDocument(_path, source);
        Assert.Empty(_service.GetDiagnostics(_path));
        var tokens = _service.GetSemanticTokens(_path).Tokens;
        foreach (var word in new[] { "switch", "case", "default", "do", "throw", "??=", ">>>=", "!==", "===", "? x" })
        {
            var start = source.IndexOf(word, StringComparison.Ordinal);
            var symbol = word.Split(' ')[0];
            var token = Assert.Single(tokens, t => t.Character == start);
            Assert.Equal(symbol.Length, token.Length);
            Assert.Equal(word == "throw" ? AuroraSemanticTokenTypes.Throw :
                char.IsLetter(word[0]) ? AuroraSemanticTokenTypes.ControlFlow : AuroraSemanticTokenTypes.Operator, token.Type);
            var hover = _service.GetHover(_path, new TextPosition(0, start));
            Assert.NotNull(hover);
            Assert.Contains(symbol, hover.Contents);
        }
    }

    [Fact]
    public void SyncBranchesHaveSeparateScopesAndContextualTokens()
    {
        const string source = "func run(gate, wait) { sync (gate, wait) { var x = 1; return x; } failed { var x = 2; return x; } }";
        _service.OpenOrUpdateDocument(_path, source);
        Assert.Empty(_service.GetDiagnostics(_path));
        var tokens = _service.GetSemanticTokens(_path).Tokens;
        TextPosition At(string word) => new(0, source.IndexOf(word, StringComparison.Ordinal));
        foreach (var word in new[] { "sync", "failed" })
        {
            Assert.Contains(tokens, t => t.Character == At(word).Character && t.Length == word.Length &&
                t.Type == AuroraSemanticTokenTypes.ControlFlow);
            Assert.Contains(word, _service.GetHover(_path, At(word))!.Contents);
        }
        Assert.Equal(At("gate,"), _service.GetDefinition(_path, new TextPosition(0, source.LastIndexOf("gate", StringComparison.Ordinal)))!.Range.Start);
        Assert.Equal(At("wait)"), _service.GetDefinition(_path, new TextPosition(0, source.LastIndexOf("wait", StringComparison.Ordinal)))!.Range.Start);
        Assert.Equal(At("x = 1"), _service.GetDefinition(_path, At("x;"))!.Range.Start);
        Assert.Equal(At("x = 2"), _service.GetDefinition(_path, new TextPosition(0, source.LastIndexOf("x;", StringComparison.Ordinal)))!.Range.Start);
    }

    [Fact]
    public void SyncAndFailedRemainOrdinaryFunctionAndMemberNames()
    {
        const string source = "func sync(x) { return x; } func failed() { var o = {failed: 1}; return sync(o.failed); }";
        _service.OpenOrUpdateDocument(_path, source);
        Assert.Empty(_service.GetDiagnostics(_path));
        Assert.DoesNotContain(_service.GetSemanticTokens(_path).Tokens, t => t.Type == AuroraSemanticTokenTypes.ControlFlow);
        const string text = "func run(gate){sync(gate,0){}failed{} sync(gate);}";
        var formatted = Assert.Single(_service.FormatDocument(_path, text, new FormattingOptions()).Edits).NewText;
        Assert.Contains("sync (gate, 0) {} failed {}", formatted);
        Assert.Contains("sync(gate);", formatted);
        Assert.Empty(_service.FormatDocument(_path, formatted, new FormattingOptions()).Edits);
    }

    [Theory]
    [InlineData("func run(g) { sync (g) {} fa")]
    [InlineData("func run() { sync (pick(a, b)) {} fa")]
    [InlineData("func sync(a, b) {} fa")]
    [InlineData("func run(g) { sync (g, 1) {} failed {} fa")]
    public void FailedCompletionRequiresATimedHeader(string text)
    {
        var items = _service.GetCompletions(_path, text, new TextPosition(0, text.Length)).Items;
        Assert.DoesNotContain(items, i => i.Kind == CompletionItemKind.Keyword && i.Label == "failed");
    }

    [Fact]
    public void ContextualWordsAreNotReservedNames()
    {
        const string source = "func switch(x) { var case = x; var obj = {default: case}; return obj.default; }";
        _service.OpenOrUpdateDocument(_path, source);
        Assert.Empty(_service.GetDiagnostics(_path));
        Assert.DoesNotContain(_service.GetSemanticTokens(_path).Tokens, t => t.Type == AuroraSemanticTokenTypes.ControlFlow);
        var items = _service.GetCompletions(_path, new TextPosition(0, source.IndexOf(".default", StringComparison.Ordinal) + 1)).Items;
        Assert.DoesNotContain(items, t => t.Kind == CompletionItemKind.Keyword);
    }

    [Theory]
    [InlineData("func run() { sy", "sync")]
    [InlineData("func run(g) { sync (g, 0) {} fa", "failed")]
    [InlineData("func run(g) { sync (pick(g, g), 1) { if (true) {} } fa", "failed")]
    [InlineData("func run(g) { sync (g, 0) { log('}'); /* { */ } fa", "failed")]
    [InlineData("func run() { sw", "switch")]
    [InlineData("func run() { do", "do")]
    [InlineData("func run(x) { switch(x) { ca", "case")]
    [InlineData("func run(x) { switch(x) { case 1: return 0; def", "default")]
    public void UnfinishedStatementsOfferKeywords(string text, string word)
    {
        var items = _service.GetCompletions(_path, text, new TextPosition(0, text.Length)).Items;
        Assert.Contains(items, item => item.Label == word && item.Kind == CompletionItemKind.Keyword && item.Documentation.Length > 0);
    }

    [Fact]
    public void ScopesAndNavigationIncludeSwitchArmsAndDestructuring()
    {
        const string source = "func run(x) { var {v: a, ...rest} = x; var b = 2, c = 3; [a, b] = [b, a]; for (const it in [a]) { c += it; } switch (c) { case 1: var local = 2; return a ? local : rest; default: return b; } }";
        _service.OpenOrUpdateDocument(_path, source);
        Assert.Empty(_service.GetDiagnostics(_path));
        TextPosition At(string token) => new(0, source.IndexOf(token, StringComparison.Ordinal));
        Assert.Equal(At("a, ..."), _service.GetDefinition(_path, At("a, b]"))!.Range.Start);
        Assert.Equal(At("rest}"), _service.GetDefinition(_path, At("rest;"))!.Range.Start);
        Assert.Equal(At("local ="), _service.GetDefinition(_path, At("local :"))!.Range.Start);
        Assert.Equal(At("it in"), _service.GetDefinition(_path, At("it;"))!.Range.Start);
        var items = _service.GetCompletions(_path, At("return b")).Items;
        Assert.Contains(items, i => i.Label == "c");
        Assert.DoesNotContain(items, i => i.Label is "local" or "it");
    }

    [Fact]
    public void FormattingSeparatesOperatorsAndPreservesMapColons()
    {
        const string source = "func run(x) { x??=1; x>>>=1; return x===0?{key:1}:null; }";
        var formatted = Assert.Single(_service.FormatDocument(_path, source, new FormattingOptions()).Edits).NewText;
        Assert.Contains("x ??= 1", formatted);
        Assert.Contains("x >>>= 1", formatted);
        Assert.Contains("x === 0 ? {key: 1} : null", formatted);
        Assert.Empty(_service.FormatDocument(_path, formatted, new FormattingOptions()).Edits);
    }
}
