using System;

namespace AuroraScript.Compiler.Syntax;

internal static class BlockStringSyntax
{
    // Only the first space or tab belongs to the marker. All further whitespace is text.
    internal static bool HasPrefix(ReadOnlySpan<char> text) =>
        text.Length >= 3 && text[0] == '|' && text[1] == '>' && text[2] is ' ' or '\t';
}
