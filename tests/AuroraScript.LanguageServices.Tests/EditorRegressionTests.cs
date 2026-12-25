using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Features.Formatting;
using AuroraScript.LanguageServices.Text;

namespace AuroraScript.LanguageServices.Tests;

public sealed class EditorRegressionTests : IDisposable
{
    private readonly AuroraLanguageService _service = new(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
    private readonly string _path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "main.as");
    public void Dispose() => _service.Dispose();

    private static TextPosition FromOffset(string text, int offset)
    {
        var lines = text[..offset].Split('\n');
        return new TextPosition(lines.Length - 1, lines[^1].Length);
    }

    private static int ToOffset(string text, TextPosition position) =>
        text.Split('\n').Take(position.Line).Sum(line => line.Length + 1) + position.Character;

    private TextPosition Open(string text, string at)
    {
        _service.OpenOrUpdateDocument(_path, text);
        int offset = text.LastIndexOf(at, StringComparison.Ordinal);
        Assert.True(offset >= 0);
        return FromOffset(text, offset);
    }

    [Theory]
    [InlineData("type F(Number n, Nulber b) Number;", "AS3000")]
    [InlineData("native func f(Nulber n) Number { return 1; }", "AS3000")]
    [InlineData("type F(Number n) Number; native func f(Number n, Number b) Number {return n;} const F callback=f;", "AS4000")]
    [InlineData("type F(String n) Number; native func f(Number n) Number {return n;} const F callback=f;", "AS4000")]
    [InlineData("type F(Number n) Number; func run(F f){ return f(1,2); }", "AS4000")]
    [InlineData("type P {Number x;} func f() P { return {x:1}; }", "AS2101")]
    [InlineData("type P {Number x;} func f() P { return new P {}; }", "AS2102")]
    [InlineData("func f(){var Number x;}", "AS2106")]
    [InlineData("func f() Number {return 'oops';}", "AS2108")]
    [InlineData("func f(){var x=1; var x=2;}", "AS2201")]
    [InlineData("func f(){const x=1; [x]=[2];}", "AS2202")]
    [InlineData("func f(){for(const x in [1]) x++;}", "AS2202")]
    [InlineData("func f(){switch(1){case 2: return 1; case 2L: return 0;}}", "AS2000")]
    [InlineData("func f(){var x=1;switch(1){case x: return 1;}}", "AS2000")]
    [InlineData("func f(){switch(1){case 1: Math.PI=1;}}", "AURORA-BUILTIN-READONLY")]
    [InlineData("func f(){var x=true?(Math.PI=9):0;}", "AURORA-BUILTIN-READONLY")]
    public void DiagnosticsFollowCompilerContracts(string source, string code)
    {
        _service.OpenOrUpdateDocument(_path, source);
        Assert.Contains(_service.GetDiagnostics(_path), d => d.Code == code);
    }

    [Theory]
    [InlineData("func f(Math){Math.PI=2;}")]
    [InlineData("func f(o){var {obj:Math}=o; Math.PI=2;}")]
    [InlineData("func f(list){for(const Math in list){Math.PI=2;}}")]
    [InlineData("func f(){try{throw 1;} catch(Math){Math.PI=2;}}")]
    [InlineData("func f(){var multiply=(Math)=>{Math.PI=2;};}")]
    public void LexicalBindingsHideBuiltinReceivers(string source)
    {
        Assert.Empty(_service.GetDiagnostics(_path, source));
    }

    [Theory]
    [InlineData("var {item}={item:1}; func f(){return item;}")]
    [InlineData("var [x,,item]=[1,2,3]; func f(){return item;}")]
    [InlineData("func f(o){var {value:item}=o; return item;}")]
    [InlineData("func f(o){var {key,...item}=o; return item;}")]
    [InlineData("func f(o){var [x,,item]=o; return item;}")]
    [InlineData("func f(){try{throw 1;}catch(item){return item;}}")]
    public void BindingNavigationAndHoverShareTheDeclaration(string text)
    {
        var use = Open(text, "item");
        Assert.Equal(text.IndexOf("item", StringComparison.Ordinal), _service.GetDefinition(_path, use)!.Range.Start.Character);
        Assert.Equal(2, _service.GetReferences(_path, use, true).Count);
        Assert.Contains("item", _service.GetHover(_path, use)!.Contents);
    }

    [Theory]
    [InlineData("func f(){var o={value:1};var {value:v}=o;return v;}")]
    [InlineData("func f(){var o={value:1};var v;{value:v}=o;return v;}")]
    [InlineData("func f(){var {value:v}={value:1};return v;}")]
    [InlineData("func f(){var o={value:1};var {value:v}=o;return v;} func other(){var o={value:2};}")]
    public void DestructuredKeyUsesItsOwnObjectInitializer(string source)
    {
        var pos = Open(source, "value:v");
        Assert.Equal(source.IndexOf("value:1", StringComparison.Ordinal), _service.GetDefinition(_path, pos)!.Range.Start.Character);
    }

    [Fact]
    public void InvalidInputDoesNotBreakCursorRequests()
    {
        var pos = Open("func f(){。 print(1, );}", " )");
        _service.GetSignatureHelp(_path, pos);
        _service.GetCompletions(_path, pos);
        _service.GetHover(_path, pos);
        Assert.NotEmpty(_service.GetDiagnostics(_path));
    }

    [Fact]
    public void ImportNavigationFollowsNewAndClosedBuffers()
    {
        var lib = Path.Combine(Path.GetDirectoryName(_path)!, "lib.as");
        var pos = Open("import lib from './lib';func f(){return lib.square(2);}", "square");
        Assert.Null(_service.GetDefinition(_path, pos));
        _service.OpenOrUpdateDocument(lib, "export func square(n){return n*n;}");
        Assert.Equal(lib.Replace('\\', '/'), _service.GetDefinition(_path, pos)?.Path);
        _service.CloseDocument(lib);
        Assert.Null(_service.GetDefinition(_path, pos));
    }

    [Theory]
    [InlineData("func f(){var err=new Error('oops'); return err.message;}")]
    [InlineData("func f(){try{throw 'oops';}catch(err){return err.message;}}")]
    public void ErrorInstanceMemberIsNavigableAndReadonly(string source)
    {
        var pos = Open(source, "message");
        var definition = Assert.IsType<Features.Definition.DefinitionLocation>(_service.GetDefinition(_path, pos));
        var document = _service.GetBuiltinDocument(definition.Path)!;
        Assert.Contains("const String message;", document.Text);
        Assert.DoesNotContain("static const String message", document.Text);
        Assert.Equal("message", document.Text[ToOffset(document.Text, definition.Range.Start)..ToOffset(document.Text, definition.Range.End)]);
        Assert.Contains("const String message", _service.GetHover(_path, pos)!.Contents);
        Assert.Contains(_service.GetCompletions(_path, pos).Items, item => item.Label == "message");
        Assert.Contains(_service.GetDiagnostics(_path, source.Replace("return err.message;", "err.message='x';")),
            d => d.Code == "AURORA-BUILTIN-READONLY");
    }

    [Theory]
    [InlineData("func f(){var item=new Error('a');return item;}", "Error")]
    [InlineData("func f(){try{throw 'a';}catch(item){return item;}}", "Error")]
    [InlineData("func f(){try{throw 'a';}catch(e){var item=e.message;return item;}}", "String")]
    [InlineData("func f(){const item='text';return item;}", "String")]
    [InlineData("var item=true;func f(){return item;}", "Boolean")]
    [InlineData("func f(){var item=42;return item;}", "int32")]
    [InlineData("func f(){var item='name'+3;return item;}", "String")]
    [InlineData("func f(){var item=1===1;return item;}", "Boolean")]
    [InlineData("func f(){var item=null??'default';return item;}", "String")]
    [InlineData("func f(){var values=[2,'x'];var [,item]=values;return item;}", "String")]
    [InlineData("func f(){var e=new Error('a');var item=e.message;return item;}", "String")]
    [InlineData("func f(){var e=new Error('a');var {message:item}=e;return item;}", "String")]
    [InlineData("func f(){var item=[1,2];return item;}", "Array")]
    [InlineData("func f(){var item={a:1};return item;}", "Object")]
    [InlineData("func f(){var item=(n)=>n;return item;}", "Function")]
    [InlineData("func f(){var item;return item;}", "dynamic")]
    [InlineData("func f(){var [,item]=[1,'x'];return item;}", "String")]
    [InlineData("func f(){var {v:item}={v:true};return item;}", "Boolean")]
    [InlineData("type P{Number v;} func f(P p){var {v:item}=p;return item;}", "Number")]
    [InlineData("func g() String{return 's';}func f(){const item=g();return item;}", "String")]
    [InlineData("func f(){var item=true?'x':'y';return item;}", "String")]
    [InlineData("func f(){var item=true?'x':1;return item;}", "dynamic")]
    public void HoverShowsInferredTypeAtDeclarationAndUse(string source, string type)
    {
        _service.OpenOrUpdateDocument(_path, source);
        foreach (var offset in new[] { source.IndexOf("item", StringComparison.Ordinal), source.LastIndexOf("item", StringComparison.Ordinal) })
        {
            var pos = FromOffset(source, offset);
            var hover = _service.GetHover(_path, pos)!;
            Assert.Contains("item", hover.Contents);
            Assert.Contains("`" + type + "`", hover.Contents);
            Assert.Equal(pos, hover.Range.Start);
            Assert.Equal(hover.Contents, _service.GetHover(_path, source, pos)!.Contents);
        }
    }

    [Theory]
    [InlineData("func f(){var err={message:'a'};err.message='b';}")]
    [InlineData("func f(){var err=new Error('a');err={message:'a'};err.message='b';}")]
    [InlineData("func f(){try{throw 'a';}catch(err){err={message:'a'};err.message='b';}}")]
    public void WritableMessageIsNotConfusedWithError(string source)
    {
        Assert.Empty(_service.GetDiagnostics(_path, source));
    }

    [Fact]
    public void MutableInitialTypePreservesCommentsAndDoesNotClaimCurrentValue()
    {
        const string source = "func f(){\n// Original description\nvar item='old';item=2;return item;}";
        var pos = Open(source, "item;");
        _service.SetDocumentationLocale("zh-CN");
        var hover = _service.GetHover(_path, pos)!.Contents;
        Assert.Contains("初始类型", hover);
        Assert.Contains("Original description", hover);
        Assert.Contains("`String`", hover);
        _service.SetDocumentationLocale("en");
        Assert.Contains("Initial type", _service.GetHover(_path, pos)!.Contents);
    }

    [Fact]
    public void ObjectMembersAreScopedToTheInitializer()
    {
        const string text = "func f(){var o={x:1};var {x:v}=o;return o.x;} func g(){var o={x:2};return o.x;}";
        var pos = Open(text, "x:1");
        Assert.Equal(3, _service.GetReferences(_path, pos, true).Count);
        Assert.Equal(2, _service.GetReferences(_path, pos, false).Count);
        Assert.False(_service.Rename(_path, pos, "y").Success);
        var use = FromOffset(text, text.IndexOf(".x", StringComparison.Ordinal) + 1);
        Assert.Equal(pos, _service.GetDefinition(_path, use)!.Range.Start);
    }

    [Fact]
    public void FieldsIncludeReadsWritesPatternsAndInitializers()
    {
        const string source = "type P {Number x;} func f(){var p=new P{x:1}; p.x=3; var {x:v}=p; return p.x;}";
        var pos = Open(source, "x:v");
        Assert.Equal(source.IndexOf("x;", StringComparison.Ordinal), _service.GetDefinition(_path, pos)!.Range.Start.Character);
        Assert.Equal(5, _service.GetReferences(_path, pos, true).Count);
        Assert.Equal(5, Assert.Single(_service.Rename(_path, pos, "y").Changes).Edits.Count);
    }

    [Theory]
    [InlineData("func f(o){var {item}=o;return item;}", "func f(o){var {item: next}=o;return next;}")]
    [InlineData("func f(){var item=1;return {item};}", "func f(){var next=1;return {item: next};}")]
    [InlineData("func f(o){var item=1;{item}=o;return item;}", "func f(o){var next=1;{item: next}=o;return next;}")]
    [InlineData("func f(){try{throw 1;}catch(item){return item;}}","func f(){try{throw 1;}catch(next){return next;}}")]
    [InlineData("func f(item){return `a ${ item } ${item+1}`;}","func f(next){return `a ${ next } ${next+1}`;}")]
    [InlineData("func f(item){return `a\r\n${item+1} ${item}`;}","func f(next){return `a\r\n${next+1} ${next}`;}")]
    [InlineData("type item {Number x;} func f(item p) item {return new item{x:p.x};}","type next {Number x;} func f(next p) next {return new next{x:p.x};}")]
    public void RenamePreservesNonTargetText(string source, string expected)
    {
        var pos = Open(source, "item");
        var result = _service.Rename(_path, pos, "next");
        Assert.True(result.Success, result.ErrorMessage);
        var text = source;
        foreach (var change in Assert.Single(result.Changes).Edits.OrderByDescending(e => ToOffset(source, e.Range.Start)))
        {
            text = text[..ToOffset(source, change.Range.Start)] + change.NewText +
                text[ToOffset(source, change.Range.End)..];
        }
        Assert.Equal(expected, text);
        Assert.Empty(_service.GetDiagnostics(_path, text));
    }

    [Theory]
    [InlineData("var next=2;return item;")]
    [InlineData("{var next=2;return item;}")]
    [InlineData("var f=(next)=>item;return f(2);")]
    public void RenameRefusesCapture(string body)
    {
        var pos = Open("func f(){var item=1;" + body + "}", "item");
        var change = _service.Rename(_path, pos, "next");
        Assert.False(change.Success);
        Assert.Empty(change.Changes);
    }

    [Fact]
    public void ImportedMemberRenameSkipsShadowedParameterAndTracksTypeReferences()
    {
        string lib = Path.Combine(Path.GetDirectoryName(_path)!, "lib.as");
        const string library = "export type F(Number n) Number; export func square(Number n) Number{return n*n;}";
        _service.OpenOrUpdateDocument(lib, library);
        const string source = "import lib from './lib';const lib.F f=lib.square; func call(lib){return lib.square(3);}";
        var pos = Open(source, "square");
        Assert.Null(_service.GetDefinition(_path, pos));
        Assert.DoesNotContain(_service.GetCompletions(_path, pos).Items, c => c.Label == "square");
        Assert.Equal(2, _service.GetReferences(lib, new TextPosition(0, library.IndexOf("square", StringComparison.Ordinal)), true).Count);
        Assert.Equal(2, _service.Rename(lib, new TextPosition(0, library.IndexOf("F(", StringComparison.Ordinal)), "Fn").Changes.Count);
    }

    [Fact]
    public void NumericMemberKeepsTokenSeparator()
    {
        const string text = "func f(){return 1 .toString();}";
        var formatted = Assert.Single(_service.FormatDocument(_path, text, new FormattingOptions()).Edits).NewText;
        Assert.Contains("1 .toString()", formatted);
        Assert.Empty(_service.GetDiagnostics(_path, formatted));
        Assert.Empty(_service.FormatDocument(_path, formatted, new FormattingOptions()).Edits);
    }

    [Theory]
    [InlineData(" 2);}")]
    [InlineData(" /*x*/ 2);}")]
    [InlineData(");}")]
    [InlineData("")]
    public void CommaStartsTheNextParameter(string tail)
    {
        var pos = Open("func sum(a,b){return a+b;} func f(){return sum(1," + tail, ",");
        Assert.Equal(1, _service.GetSignatureHelp(_path, new TextPosition(pos.Line,pos.Character+1))!.ActiveParameter);
    }

    [Theory]
    [InlineData("func f(){// sw|\n}", "switch", false)]
    [InlineData("func f(){return \"x; sw|\";}", "switch", false)]
    [InlineData("func switch(x){ca|", "case", false)]
    [InlineData("func f(){switch(1){/* { */ca|", "case", true)]
    [InlineData("func f(){var x={p: |1};}", "switch", false)]
    [InlineData("func f(){var item=2;var n=|}", "item", true)]
    public void CompletionUsesCursorContext(string source, string label, bool expected)
    {
        var pos = FromOffset(source, source.IndexOf('|'));
        _service.OpenOrUpdateDocument(_path, source.Replace("|", ""));
        Assert.Equal(expected, _service.GetCompletions(_path, pos).Items.Any(item => item.Label == label));
    }

    [Theory]
    [InlineData("var a=true;return a===!false;", "===", "===")]
    [InlineData("var a=null;return a??!false;", "??", "??")]
    [InlineData("var case=1;switch(1){case 1:return case+1;}", "case+", "var case")]
    public void HoverUsesTokenBoundaries(string body,string at,string expected)
    {
        var pos = Open("func f(){" + body + "}", at);
        Assert.Contains(expected, _service.GetHover(_path, pos)!.Contents);
    }
}
