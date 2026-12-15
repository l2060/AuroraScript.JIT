using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Builtin;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class XmlSupportTests
{
    private static async Task<ScriptDomain> Build(string source = "", XmlDocumentLimits? limits = null)
    {
        var memory = ScriptSources.Memory("mem://xml/");
        memory.Add("main.as", "@module(TEST);\n" + source);
        var options = EngineOptions.Default.WithCompiler(c => c.SourceResolver = memory);
        if (limits != null) options = options.WithRuntime(r => r.XmlLimits = limits);
        var engine = new AuroraEngine(options);
        await engine.BuildAsync("main.as");
        return engine.CreateDomain();
    }

    [Fact]
    public async Task TypedAndDynamicNavigationShareTheSameNodesAndValues()
    {
        var domain = await Build("""
            func dynamicRead(doc) {
                return doc.root.child("item").next("item").getAttribute("qty");
            }
            export func run() {
                const doc = XML.parse('<items><item qty="2"/><!--note--><other/><item qty="3"/></items>');
                var item = doc.root.child("item");
                var Number sum = 0;
                while (item != null) {
                    sum += Number(item.getAttribute("qty"));
                    item = item.next("item");
                }
                const XmlDocument typed = doc;
                const XmlElement first = typed.root.child();
                return [sum, dynamicRead(doc), first == doc.root.child("item"), first.next().localName,
                        first.next("missing") == null, first.hasAttribute("qty"), first.text];
            }
            """);
        ScriptAssert.Equal(new object[] { 5, "3", true, "other", true, true, "" }, domain.Execute("TEST", "run"));
    }

    [Fact]
    public async Task EditsAndNamespacedAttributesRoundTripThroughBothWriters()
    {
        var domain = await Build("""
            export func run() {
                const doc = XML.create("items", "urn:shop");
                const root = doc.root;
                const item = root.appendElement("item", "urn:shop");
                item.setAttribute("id", "0012");
                item.setAttribute("id", "signed", "urn:auth");
                item.setAttribute("empty", "");
                item.setAttribute("obsolete", "1");
                item.removeAttribute("obsolete");
                item.appendText("one");
                item.setText("A & B");
                item.appendText("<two>");
                const copy = XML.parse(XML.stringify(doc, true)).root.child("item", "urn:shop");
                return [copy.namespaceUri, copy.getAttribute("id"), copy.getAttribute("id", "urn:auth"),
                        copy.hasAttribute("empty"), copy.getAttribute("empty"), copy.hasAttribute("obsolete"),
                        copy.text, XML.parse(XML.stringify(doc)).root.child().text];
            }
            """);
        ScriptAssert.Equal(new object[] { "urn:shop", "0012", "signed", true, "", false, "A & B<two>", "A & B<two>" },
            domain.Execute("TEST", "run"));
    }

    [Fact]
    public async Task PrefixesAreIndependentOfNameMatchingAndNamesSurviveRoundTrip()
    {
        var ctx = new ScriptContext(await Build());
        var doc = XmlSupport.ParseCore(ctx, "<r xmlns='urn:a' xmlns:b='urn:b'><b:item b:id='7'/><item>中文</item></r>");
        var item = doc.GetRoot().Child("item", "urn:b");
        item.SetAttribute("id", "8", "urn:b");
        item.SetAttribute("id", "9");
        item.AppendText("A & <B>");
        var copy = XmlSupport.ParseCore(ctx, XmlSupport.StringifyCore(ctx, doc));
        var root = copy.GetRoot();
        Assert.Null(root.Child("item"));
        Assert.Equal("中文", root.Child("item", "urn:a").GetText());
        Assert.Equal("8", root.Child().GetAttribute("id", "urn:b"));
        Assert.Equal("9", root.Child().GetAttribute("id"));
        Assert.Equal("A & <B>", root.Child().GetText());
        Assert.Same(root.Child().Next(), root.Child("item", "urn:a"));
    }

    [Fact]
    public async Task PreservesMixedContentWhitespaceAndProcessingInstructions()
    {
        var ctx = new ScriptContext(await Build());
        var doc = XmlSupport.ParseCore(ctx, "<?xml version=\"1.0\"?><?go now?><r><p><b>A</b> B<![CDATA[&]]><!--note--></p><x xml:space=\"preserve\"><y/></x></r>");
        Assert.Equal("A B&", doc.GetRoot().GetText());
        foreach (var indent in new[] { false, true })
        {
            var text = XmlSupport.StringifyCore(ctx, doc, indent);
            Assert.StartsWith("<?go now?><r>", text);
            Assert.Contains("<p><b>A</b> B<![CDATA[&]]><!--note--></p>", text);
            Assert.Contains("<x xml:space=\"preserve\"><y /></x>", text);
            Assert.Equal("A B&", XmlSupport.ParseCore(ctx, text).GetRoot().Child("p").GetText());
        }
    }

    [Fact]
    public async Task RejectsInvalidInputWithoutLosingExistingData()
    {
        var ctx = new ScriptContext(await Build());
        foreach (var input in new[] { "", "<r>", "<r/><b/>", "<!DOCTYPE r><r/>", "<!DOCTYPE r SYSTEM 'file:///unused'><r/>", "<r>\u0001</r>" })
            Assert.Contains("XML.parse", Assert.Throws<AuroraRuntimeException>(() => XmlSupport.ParseCore(ctx, input)).Message);
        var error = Assert.Throws<AuroraRuntimeException>(() => XmlSupport.ParseCore(ctx, "<a>\n</b>"));
        Assert.Contains("line 2, column", error.Message);
        var doc = XmlSupport.ParseCore(ctx, "<r><a>text</a></r>");
        var root = doc.GetRoot();
        Assert.Throws<AuroraRuntimeException>(() => root.SetText("lost"));
        Assert.Throws<AuroraRuntimeException>(() => root.SetAttribute("xmlns", "urn:q"));
        Assert.Throws<AuroraRuntimeException>(() => root.AppendElement("bad:name"));
        Assert.Throws<AuroraRuntimeException>(() => root.AppendText("\u0001"));
        Assert.Throws<AuroraRuntimeException>(() => root.Child("", "urn:x"));
        Assert.Throws<AuroraRuntimeException>(() => root.Remove());
        Assert.Equal("<r><a>text</a></r>", XmlSupport.StringifyCore(ctx, doc));
    }

    [Fact]
    public async Task DynamicEntryRetainsHostLimitsAndReportsScriptErrors()
    {
        var domain = await Build("""
            func load(api, source) { return api.parse(source); }
            export func run() {
                try {
                    load(XML, "<r><a/></r>");
                } catch (error) {
                    return error.message;
                }
                return "";
            }
            """, new XmlDocumentLimits { MaxDepth = 1 });
        Assert.Contains("MaxDepth", domain.Execute("TEST", "run").StringText);
    }

    [Fact]
    public async Task EnforcesLimitsWhileReadingEditingAndWriting()
    {
        var limits = new XmlDocumentLimits { MaxInputCharacters = 60, MaxOutputCharacters = 26, MaxDepth = 2,
            MaxNodes = 4, MaxAttributesPerElement = 1 };
        var ctx = new ScriptContext(await Build(limits: limits));
        foreach (var (xml, limit) in new[] {
            ("<r>" + new string('x', 60) + "</r>", "MaxInputCharacters"),
            ("<a><b><c/></b></a>", "MaxDepth"), ("<r a='1' b='2'/>", "MaxAttributesPerElement"),
            ("<r><a/><b/><c/><d/></r>", "MaxNodes") })
            Assert.Contains(limit, Assert.Throws<AuroraRuntimeException>(() => XmlSupport.ParseCore(ctx, xml)).Message);
        var doc = XmlSupport.ParseCore(ctx, "<r><a id='1'>x</a></r>");
        var root = doc.GetRoot();
        var item = root.Child();
        Assert.Throws<AuroraRuntimeException>(() => item.AppendElement("b"));
        Assert.Throws<AuroraRuntimeException>(() => item.SetAttribute("extra", "1"));
        Assert.Throws<AuroraRuntimeException>(() => root.AppendText("over"));
        item.SetAttribute("id", "2");
        item.SetText("123");
        Assert.Equal("<r><a id=\"2\">123</a></r>", XmlSupport.StringifyCore(ctx, doc));
        item.Remove();
        Assert.Equal("123", item.GetText());
        Assert.Throws<AuroraRuntimeException>(() => item.AppendText("detached"));
        root.AppendElement("b").AppendText("&&&&&&");
        Assert.Contains("MaxOutputCharacters", Assert.Throws<AuroraRuntimeException>(() => XmlSupport.StringifyCore(ctx, doc)).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EngineOptions.Default.WithRuntime(r => r.XmlLimits = limits with { MaxDepth = 0 }));
    }
}
