using System;
using System.IO;
using System.Text;
using System.Xml;

namespace AuroraScript.Runtime.Builtin;

internal static class ScriptXmlSerializer
{
    internal static ScriptXmlDocument Parse(string text, XmlDocumentLimits limits)
    {
        if (text == null) throw new AuroraRuntimeException("XML.parse requires XML text.");
        if (text.Length > limits.MaxInputCharacters)
            throw new AuroraRuntimeException("XML.parse exceeded MaxInputCharacters.");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = limits.MaxInputCharacters,
            CheckCharacters = true,
            ConformanceLevel = ConformanceLevel.Document
        };
        try
        {
            using var input = new StringReader(text);
            using var reader = XmlReader.Create(input, settings);
            var document = new ScriptXmlDocument(limits);
            var dom = document.Dom;
            XmlNode parent = dom;
            // Check quotas before expanding each token into DOM storage.
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.XmlDeclaration: continue;
                    case XmlNodeType.EndElement:
                        parent = parent.ParentNode;
                        continue;
                    case XmlNodeType.Element:
                        if (reader.Depth >= limits.MaxDepth)
                            throw new AuroraRuntimeException("XML.parse exceeded MaxDepth.");
                        if (reader.AttributeCount > limits.MaxAttributesPerElement)
                            throw new AuroraRuntimeException("XML.parse exceeded MaxAttributesPerElement.");
                        document.ChangeNodeCount(1 + reader.AttributeCount, "XML.parse");
                        var element = new ScriptXmlDocument.Element(reader.Prefix, reader.LocalName, reader.NamespaceURI, dom);
                        if (reader.MoveToFirstAttribute())
                        {
                            do
                            {
                                var attribute = dom.CreateAttribute(reader.Prefix, reader.LocalName, reader.NamespaceURI);
                                attribute.Value = reader.Value;
                                element.Attributes.Append(attribute);
                            } while (reader.MoveToNextAttribute());
                            reader.MoveToElement();
                        }
                        parent.AppendChild(element);
                        if (!reader.IsEmptyElement) parent = element;
                        continue;
                }
                document.ChangeNodeCount(1, "XML.parse");
                parent.AppendChild(reader.NodeType switch
                {
                    XmlNodeType.Text => dom.CreateTextNode(reader.Value),
                    XmlNodeType.CDATA => dom.CreateCDataSection(reader.Value),
                    XmlNodeType.Whitespace => dom.CreateWhitespace(reader.Value),
                    XmlNodeType.SignificantWhitespace => dom.CreateSignificantWhitespace(reader.Value),
                    XmlNodeType.Comment => dom.CreateComment(reader.Value),
                    XmlNodeType.ProcessingInstruction => dom.CreateProcessingInstruction(reader.Name, reader.Value),
                    _ => throw new AuroraRuntimeException($"XML.parse does not support {reader.NodeType}.")
                });
            }
            return document;
        }
        catch (XmlException ex)
        {
            var reason = ex.Message.Length <= 256 ? ex.Message : ex.Message[..256] + "…";
            throw new AuroraRuntimeException($"XML.parse error at line {ex.LineNumber}, column {ex.LinePosition}: {reason}");
        }
    }

    internal static string Serialize(ScriptXmlDocument document, bool indented, int maxCharacters)
    {
        using var output = new LimitedWriter(Math.Min(document.Limits.MaxOutputCharacters, maxCharacters));
        try
        {
            using (var writer = XmlWriter.Create(output, new XmlWriterSettings
            {
                OmitXmlDeclaration = true,
                NewLineHandling = NewLineHandling.Entitize
            }))
            {
                for (var node = document.Dom.FirstChild; node != null; node = node.NextSibling)
                {
                    if (indented && node is XmlElement root) WriteIndented(writer, root, 0, false);
                    else node.WriteTo(writer);
                }
            }
            return output.ToString();
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or InvalidOperationException)
        {
            throw new AuroraRuntimeException($"XML.stringify error: {ex.Message}");
        }
    }

    // Inspect all siblings before inserting whitespace. Text can follow a child element.
    private static void WriteIndented(XmlWriter writer, XmlElement element, int depth, bool preserve)
    {
        writer.WriteStartElement(element.Prefix, element.LocalName, element.NamespaceURI);
        if (element.HasAttributes)
        {
            foreach (XmlAttribute attribute in element.Attributes)
            {
                attribute.WriteTo(writer);
                if (attribute.NamespaceURI == ScriptXmlDocument.XmlNamespace && attribute.LocalName == "space")
                    preserve = attribute.Value == "preserve";
            }
        }
        var indent = !preserve && element.HasChildNodes;
        for (var node = element.FirstChild; indent && node != null; node = node.NextSibling)
            if (node.NodeType is not (XmlNodeType.Element or XmlNodeType.Comment or XmlNodeType.ProcessingInstruction))
                indent = false;
        for (var node = element.FirstChild; node != null; node = node.NextSibling)
        {
            if (indent) Indent(writer, depth + 1);
            if (node is XmlElement child) WriteIndented(writer, child, depth + 1, preserve);
            else node.WriteTo(writer);
        }
        if (indent) Indent(writer, depth);
        writer.WriteEndElement();
    }

    private static void Indent(XmlWriter writer, int depth)
    {
        writer.WriteWhitespace("\n");
        for (var i = 0; i < depth; i++) writer.WriteWhitespace("  ");
    }

    private sealed class LimitedWriter(int maxCharacters) : TextWriter
    {
        private readonly StringBuilder _text = new();
        public override Encoding Encoding => Encoding.Unicode;
        public override string ToString() => _text.ToString();
        public override void Write(string value) => Write(value.AsSpan());
        public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));
        public override void Write(char value) => Write(new ReadOnlySpan<char>(in value));
        public override void Write(ReadOnlySpan<char> value)
        {
            if (value.Length > maxCharacters - _text.Length)
                throw new AuroraRuntimeException("XML.stringify exceeded MaxOutputCharacters.");
            _text.Append(value);
        }
    }
}
