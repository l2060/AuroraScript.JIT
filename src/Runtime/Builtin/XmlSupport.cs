using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;
using System;

namespace AuroraScript.Runtime.Builtin;

/// <summary>Limits for XML input, output and document editing.</summary>
public sealed record XmlDocumentLimits
{
    /// <summary>Default limits for each document.</summary>
    public static XmlDocumentLimits Default { get; } = new();

    /// <summary>Maximum XML input length in UTF-16 code units.</summary>
    public int MaxInputCharacters { get; init; } = 4 * 1024 * 1024;
    /// <summary>Maximum serialized length in UTF-16 code units.</summary>
    public int MaxOutputCharacters { get; init; } = 8 * 1024 * 1024;
    /// <summary>Maximum element depth, counting the root as one.</summary>
    public int MaxDepth { get; init; } = 128;
    /// <summary>Maximum number of nodes, including attributes and text.</summary>
    public int MaxNodes { get; init; } = 100_000;
    /// <summary>Maximum number of attributes on an element, including namespace declarations.</summary>
    public int MaxAttributesPerElement { get; init; } = 256;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxInputCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxOutputCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxNodes);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxAttributesPerElement);
        if (MaxDepth is < 1 or > 512) throw new ArgumentOutOfRangeException(nameof(MaxDepth));
    }
}

/// <summary>Script XML document factories and serialization.</summary>
[NativeType("XML")]
[ScriptDoc("Parse, create and serialize XML documents.")]
public sealed partial class XmlSupport : ScriptObject
{
    /// <summary>Reads XML text with the current engine's limits.</summary>
    [Export("parse", MatchFailure.Throw)]
    [ScriptDoc("Parse a single XML document. DTDs and external resources are disabled.")]
    public static ScriptXmlDocument ParseCore(ScriptContext context, [ScriptDoc("XML text.")] string text) =>
        ScriptXmlSerializer.Parse(text, context.Engine.Options.Runtime.XmlLimits);

    /// <summary>Creates a document with one root element.</summary>
    [Export("create", MatchFailure.Throw)]
    [ScriptDoc("Create a document with one root element.")]
    public static ScriptXmlDocument CreateCore(ScriptContext context, string localName, string namespaceUri = "") =>
        ScriptXmlDocument.Create(localName, namespaceUri, context.Engine.Options.Runtime.XmlLimits);

    /// <summary>Writes a document without an encoding declaration.</summary>
    [Export("stringify", MatchFailure.Throw)]
    [ScriptDoc("Write XML text, preserving mixed content and significant whitespace.")]
    public static string StringifyCore(ScriptContext context, ScriptXmlDocument doc, bool indented = false)
    {
        if (doc == null) throw new AuroraRuntimeException("XML.stringify requires an XmlDocument.");
        return ScriptXmlSerializer.Serialize(doc, indented, context.Engine.Options.Runtime.XmlLimits.MaxOutputCharacters);
    }
}
