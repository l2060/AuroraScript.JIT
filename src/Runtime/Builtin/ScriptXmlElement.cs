using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;
using System.Xml;

namespace AuroraScript.Runtime.Builtin;

/// <summary>Navigation and editing of a document element.</summary>
[NativeType("XmlElement")]
[ScriptDoc("An XML element. Names are matched by local name and namespace URI.")]
public sealed partial class ScriptXmlElement : ScriptObject
{
    private readonly ScriptXmlDocument _document;
    private readonly XmlElement _node;

    internal ScriptXmlElement(ScriptXmlDocument document, XmlElement element) : base(NativePrototype)
    {
        _document = document;
        _node = element;
    }

    /// <summary>Gets the local name without a prefix.</summary>
    [Export("localName", IsGetter = true)]
    [ScriptDoc("Element name without its namespace prefix.")]
    public string GetLocalName() => _node.LocalName;

    /// <summary>Gets the namespace URI.</summary>
    [Export("namespaceUri", IsGetter = true)]
    [ScriptDoc("Namespace URI or an empty string.")]
    public string GetNamespaceUri() => _node.NamespaceURI;

    /// <summary>Gets the concatenated text of this subtree.</summary>
    [Export("text", IsGetter = true)]
    [ScriptDoc("Text and CDATA of this element and its descendants in document order.")]
    public string GetText() => _node.InnerText;

    /// <summary>Finds a direct child element.</summary>
    [Export("child", MatchFailure.Throw)]
    [ScriptDoc("Find the first matching child element. Omit the name to match any element.")]
    [return: ScriptDoc("A matching element or null.")]
    public ScriptXmlElement Child(string localName = "", string namespaceUri = "") =>
        Find(_node.FirstChild, localName, namespaceUri, "XmlElement.child");

    /// <summary>Finds a following sibling element.</summary>
    [Export("next", MatchFailure.Throw)]
    [ScriptDoc("Find the next matching sibling element. Omit the name to match any element.")]
    [return: ScriptDoc("A matching element or null.")]
    public ScriptXmlElement Next(string localName = "", string namespaceUri = "") =>
        Find(_node.NextSibling, localName, namespaceUri, "XmlElement.next");

    private ScriptXmlElement Find(XmlNode node, string name, string uri, string operation)
    {
        if (name == null || uri == null || (name.Length == 0 && uri.Length != 0))
            throw new AuroraRuntimeException($"{operation} requires a local name when a namespace URI is supplied.");
        for (; node != null; node = node.NextSibling)
            if (node is ScriptXmlDocument.Element element &&
                (name.Length == 0 || (name == element.LocalName && uri == element.NamespaceURI)))
                return element.Wrap(_document);
        return null;
    }

    /// <summary>Checks whether an attribute exists.</summary>
    [Export("hasAttribute", MatchFailure.Throw)]
    [ScriptDoc("True for any present attribute, including an empty value.")]
    public bool HasAttribute(string localName, string namespaceUri = "") => _node.HasAttribute(localName, namespaceUri);

    /// <summary>Reads an attribute value.</summary>
    [Export("getAttribute", MatchFailure.Throw)]
    [ScriptDoc("Read an attribute. Use hasAttribute to distinguish empty and absent values.")]
    [return: ScriptDoc("The attribute value or an empty string.")]
    public string GetAttribute(string localName, string namespaceUri = "") => _node.GetAttribute(localName, namespaceUri);

    /// <summary>Creates or updates an attribute.</summary>
    [Export("setAttribute", MatchFailure.Throw)]
    [ScriptDoc("Set an attribute to unescaped text. Namespace declarations are managed by XML.")]
    public void SetAttribute(string localName, string value, string namespaceUri = "")
    {
        const string op = "XmlElement.setAttribute";
        CheckAttribute(localName, namespaceUri, op);
        ScriptXmlDocument.VerifyText(value, op);
        if (namespaceUri == ScriptXmlDocument.XmlNamespace && localName == "space" && value is not ("default" or "preserve"))
            throw new AuroraRuntimeException("XmlElement.setAttribute requires xml:space to be default or preserve.");
        var attribute = _node.GetAttributeNode(localName, namespaceUri);
        if (attribute != null)
        {
            attribute.Value = value;
            return;
        }
        if (_node.Attributes.Count >= _document.Limits.MaxAttributesPerElement)
            throw new AuroraRuntimeException("XmlElement.setAttribute exceeded MaxAttributesPerElement.");
        var prefix = namespaceUri == ScriptXmlDocument.XmlNamespace ? "xml" :
            namespaceUri.Length == 0 ? "" : _node.GetPrefixOfNamespace(namespaceUri);
        attribute = _document.Dom.CreateAttribute(prefix, localName, namespaceUri);
        attribute.Value = value;
        _document.ChangeNodeCount(1, op);
        _node.SetAttributeNode(attribute);
    }

    /// <summary>Removes an attribute if present.</summary>
    [Export("removeAttribute", MatchFailure.Throw)]
    [ScriptDoc("Remove the named attribute if it exists.")]
    public void RemoveAttribute(string localName, string namespaceUri = "")
    {
        const string op = "XmlElement.removeAttribute";
        CheckAttribute(localName, namespaceUri, op);
        if (_node.RemoveAttributeNode(localName, namespaceUri) != null)
            _document.ChangeNodeCount(-1, op);
    }

    private void CheckAttribute(string name, string uri, string operation)
    {
        AttachedDepth(operation);
        ScriptXmlDocument.VerifyName(name, uri, operation);
        if (name == "xmlns" && uri.Length == 0)
            throw new AuroraRuntimeException($"{operation} cannot change XML namespace declarations.");
    }

    /// <summary>Appends a child element.</summary>
    [Export("appendElement", MatchFailure.Throw)]
    [ScriptDoc("Append a child element and return it.")]
    public ScriptXmlElement AppendElement(string localName, string namespaceUri = "")
    {
        const string op = "XmlElement.appendElement";
        if (AttachedDepth(op) >= _document.Limits.MaxDepth)
            throw new AuroraRuntimeException("XmlElement.appendElement exceeded MaxDepth.");
        var element = _document.NewElement(localName, namespaceUri, op);
        _document.ChangeNodeCount(1, op);
        _node.AppendChild(element);
        return element.Wrap(_document);
    }

    /// <summary>Appends a plain text node.</summary>
    [Export("appendText", MatchFailure.Throw)]
    [ScriptDoc("Append plain text after the existing content.")]
    public void AppendText(string value)
    {
        const string op = "XmlElement.appendText";
        AttachedDepth(op);
        ScriptXmlDocument.VerifyText(value, op);
        if (value.Length == 0) return;
        _document.ChangeNodeCount(1, op);
        _node.AppendChild(_document.Dom.CreateTextNode(value));
    }

    /// <summary>Replaces text-only content.</summary>
    [Export("setText", MatchFailure.Throw)]
    [ScriptDoc("Replace text and CDATA. Reject elements containing child elements, comments or processing instructions.")]
    public void SetText(string value)
    {
        const string op = "XmlElement.setText";
        AttachedDepth(op);
        ScriptXmlDocument.VerifyText(value, op);
        var count = 0;
        for (var child = _node.FirstChild; child != null; child = child.NextSibling)
        {
            if (child.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
                throw new AuroraRuntimeException("XmlElement.setText requires text-only content.");
            count++;
        }
        _document.ChangeNodeCount((value.Length == 0 ? 0 : 1) - count, op);
        while (_node.FirstChild != null) _node.RemoveChild(_node.FirstChild);
        if (value.Length != 0) _node.AppendChild(_document.Dom.CreateTextNode(value));
    }

    /// <summary>Detaches a non-root element and its subtree.</summary>
    [Export("remove", MatchFailure.Throw)]
    [ScriptDoc("Detach this non-root element. Detached subtrees remain readable.")]
    public void Remove()
    {
        const string op = "XmlElement.remove";
        if (AttachedDepth(op) == 1)
            throw new AuroraRuntimeException("XmlElement.remove cannot remove the document root.");
        var count = CountNodes(_node);
        _node.ParentNode.RemoveChild(_node);
        _document.ChangeNodeCount(-count, op);
    }

    private static int CountNodes(XmlElement element)
    {
        var count = 1 + (element.HasAttributes ? element.Attributes.Count : 0);
        for (var child = element.FirstChild; child != null; child = child.NextSibling)
            count += child is XmlElement nested ? CountNodes(nested) : 1;
        return count;
    }

    private int AttachedDepth(string operation)
    {
        var depth = 0;
        XmlNode current = _node;
        while (current is XmlElement)
        {
            depth++;
            current = current.ParentNode;
        }
        if (current != _document.Dom)
            throw new AuroraRuntimeException($"{operation} cannot modify a detached element.");
        return depth;
    }
}
