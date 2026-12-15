using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Ast;

// Only tooling requests documentation. Bind adjacent // and /// lines by declaration
// position so an overload can never inherit a sibling's parameter descriptions.
internal sealed class AmbientDocumentation
{
    internal string Summary { get; private set; }
    internal string Returns { get; private set; }
    private Dictionary<string, string> _parameters;

    internal string Parameter(string name) =>
        _parameters != null && _parameters.TryGetValue(name, out var text) ? text : null;

    internal static string[] Lines(string text) => text.Contains("//", StringComparison.Ordinal)
        ? text.ReplaceLineEndings("\n").Split('\n') : Array.Empty<string>();

    internal static AmbientDocumentation Read(string[] lines, SourceSpan span)
    {
        var end = span.StartLine - 1;
        if (end < 0 || end >= lines.Length || span.StartColumn <= 0) return null;
        var first = end;
        var prefix = lines[end].AsSpan(0, Math.Min(span.StartColumn - 1, lines[end].Length)).Trim();
        if (prefix.IsEmpty || prefix.SequenceEqual("export"))
        {
            while (first > 0 && lines[first - 1].AsSpan().TrimStart().StartsWith("//", StringComparison.Ordinal))
                first--;
        }

        // A same-line note must immediately follow the declaration terminator.
        var tail = ReadOnlySpan<char>.Empty;
        if (span.EndLine > 0 && span.EndLine <= lines.Length && span.EndColumn > 0)
        {
            var last = lines[span.EndLine - 1];
            if (span.EndColumn <= last.Length)
            {
                var suffix = last.AsSpan(span.EndColumn - 1);
                if (suffix[0] is ';' or '}') suffix = suffix[1..];
                suffix = suffix.TrimStart();
                if (suffix.StartsWith("//", StringComparison.Ordinal)) tail = suffix;
            }
        }
        if (first == end && tail.IsEmpty) return null;

        var doc = new AmbientDocumentation();
        for (var i = first; i < end; i++)
            doc.AddLine(lines[i].TrimStart());
        if (!tail.IsEmpty) doc.AddLine(tail.ToString());
        return doc;
    }

    private void AddLine(string comment)
    {
        var structured = comment.StartsWith("///", StringComparison.Ordinal);
        var line = comment.Substring(structured ? 3 : 2);
        if (line.StartsWith(' ')) line = line.Substring(1);
        if (!structured)
            Summary = Append(Summary, line);
        else if (line.StartsWith("@param ", StringComparison.Ordinal))
        {
            var split = line.IndexOf(' ', 7);
            var name = split < 0 ? line.Substring(7) : line.Substring(7, split - 7);
            var value = split < 0 ? "" : line.Substring(split + 1);
            _parameters ??= new(StringComparer.Ordinal);
            _parameters[name] = Append(Parameter(name), value);
        }
        else if (line == "@returns" || line.StartsWith("@returns ", StringComparison.Ordinal))
            Returns = Append(Returns, line.Length == 8 ? "" : line.Substring(9));
        else
            Summary = Append(Summary, line.StartsWith("@@", StringComparison.Ordinal) ? line.Substring(1) : line);

        static string Append(string text, string line) => text == null ? line : text + "\n" + line;
    }
}
