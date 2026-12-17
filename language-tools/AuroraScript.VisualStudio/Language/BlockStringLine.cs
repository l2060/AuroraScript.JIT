using AuroraScript.Compiler.Syntax;
using System;

namespace AuroraScript.VisualStudio.Language;

internal static class BlockStringLine
{
    internal static bool TryRead(
        string text,
        int start,
        out int contentStart,
        out int contentEnd,
        out int nextLineStart)
    {
        contentStart = 0;
        contentEnd = 0;
        nextLineStart = start;

        if (!IsLineStart(text, start))
        {
            return false;
        }

        var markerStart = start;
        while (markerStart < text.Length && (text[markerStart] == ' ' || text[markerStart] == '\t'))
        {
            markerStart++;
        }

        if (!BlockStringSyntax.HasPrefix(text.AsSpan(markerStart)))
        {
            return false;
        }

        contentStart = markerStart + 3;
        contentEnd = contentStart;
        while (contentEnd < text.Length && text[contentEnd] != '\r' && text[contentEnd] != '\n')
        {
            contentEnd++;
        }

        nextLineStart = contentEnd;
        if (nextLineStart < text.Length)
        {
            if (text[nextLineStart] == '\r' && nextLineStart + 1 < text.Length && text[nextLineStart + 1] == '\n')
            {
                nextLineStart += 2;
            }
            else
            {
                nextLineStart++;
            }
        }

        return true;
    }

    private static bool IsLineStart(string text, int position)
    {
        return position == 0 ||
            (position > 0 && (text[position - 1] == '\n' || text[position - 1] == '\r'));
    }
}
