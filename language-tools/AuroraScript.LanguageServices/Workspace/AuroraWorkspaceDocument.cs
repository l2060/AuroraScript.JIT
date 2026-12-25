using AuroraScript.LanguageServices.Diagnostics;
using System;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Workspace;

public sealed class AuroraWorkspaceDocument
{
    public AuroraWorkspaceDocument(string path, string text)
        : this(path, text, version: 0)
    {
    }

    public AuroraWorkspaceDocument(string path, string text, int version)
    {
        Path = string.IsNullOrWhiteSpace(path) ? throw new ArgumentException("Document path is required.", nameof(path)) : path;
        Text = text ?? string.Empty;
        Version = version;
    }

    public string Path { get; }
    public string Text { get; }
    public int Version { get; }

    // An edit replaces the open document. No cache survives a buffer revision.
    internal bool IsNormalized { get; init; }
    internal IReadOnlyList<LanguageDiagnostic>? Diagnostics;
    internal string[] Imports = Array.Empty<string>();
    internal bool HasUnresolvedImport;
}
