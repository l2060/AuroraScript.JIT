using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;
using System.Threading;
using System.Xml;

namespace AuroraScript.Runtime.Builtin;

/// <summary>A single XML document with stable script references to its elements.</summary>
[NativeType("XmlDocument")]
[ScriptDoc("A document created by XML.parse or XML.create.")]
public sealed partial class ScriptXmlDocument : ScriptObject
{
    internal readonly XmlDocument Dom = new() { PreserveWhitespace = true, XmlResolver = null };
    internal readonly XmlDocumentLimits Limits;
    private int _nodes;

    internal ScriptXmlDocument(XmlDocumentLimits limits) => Limits = limits;

    // Each DOM element has one slot for a lazy script view. The view lives exactly
    // as long as the element and never needs a separate per-document lookup table.
    internal sealed class Element(string prefix, string localName, string uri, XmlDocument dom)
        : XmlElement(prefix, localName, uri, dom)
    {
        private ScriptXmlElement _view;

        internal ScriptXmlElement Wrap(ScriptXmlDocument document)
        {
            var view = Volatile.Read(ref _view);
            if (view != null) return view;
            var created = new ScriptXmlElement(document, this);
            return Interlocked.CompareExchange(ref _view, created, null) ?? created;
        }
    }

    /// <summary>Gets the root element.</summary>
    [Export("root", IsGetter = true)]
    [ScriptDoc("The document's only root element.")]
    public ScriptXmlElement GetRoot() => ((Element)Dom.DocumentElement).Wrap(this);

    internal static ScriptXmlDocument Create(string localName, string namespaceUri, XmlDocumentLimits limits)
    {
        var doc = new ScriptXmlDocument(limits);
        doc.Dom.AppendChild(doc.NewElement(localName, namespaceUri, "XML.create"));
        doc._nodes = 1;
        return doc;
    }

    internal Element NewElement(string localName, string namespaceUri, string operation)
    {
        VerifyName(localName, namespaceUri, operation);
        return new Element(namespaceUri == XmlNamespace ? "xml" : "", localName, namespaceUri, Dom);
    }

    internal const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";
    internal const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";

    internal static void VerifyName(string localName, string namespaceUri, string operation)
    {
        if (string.IsNullOrEmpty(localName) || namespaceUri == null || namespaceUri == XmlnsNamespace)
            throw new AuroraRuntimeException($"{operation} requires a local name and a valid namespace URI.");
        try
        {
            XmlConvert.VerifyNCName(localName);
            XmlConvert.VerifyXmlChars(namespaceUri);
        }
        catch (XmlException)
        {
            throw new AuroraRuntimeException($"{operation} received an invalid XML name or namespace URI.");
        }
    }

    internal static void VerifyText(string value, string operation)
    {
        if (value == null) throw new AuroraRuntimeException($"{operation} requires XML text.");
        try { XmlConvert.VerifyXmlChars(value); }
        catch (XmlException) { throw new AuroraRuntimeException($"{operation} requires valid XML text."); }
    }

    internal void ChangeNodeCount(int delta, string operation)
    {
        if (delta > Limits.MaxNodes - _nodes)
            throw new AuroraRuntimeException($"{operation} exceeded MaxNodes.");
        _nodes += delta;
    }
}
