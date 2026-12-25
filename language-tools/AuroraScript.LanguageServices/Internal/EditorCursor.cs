using AuroraScript.Compiler.Syntax;
using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;
using System.Text;

namespace AuroraScript.LanguageServices.Internal;

// Use the compiler scanner for incomplete buffers too. Delimiters in strings
// and comments must not take part in argument or block matching.
internal static class EditorCursor
{
    // An incomplete edit can include an invalid character. Stop this query at
    // the lexical error and leave reporting it to the normal diagnostic pass.
    private static bool TryRead(AuroraSyntaxScanner scanner, out SyntaxElement part)
    {
        try { return scanner.TryRead(out part); }
        catch (AuroraCompilationException) { part = default; return false; }
    }

    public static bool TryToken(string text, int offset, out SyntaxToken token)
    {
        var scanner = new AuroraSyntaxScanner(text);
        while (TryRead(scanner, out var part))
        {
            if (scanner.Offset <= offset) continue;
            token = part.Token;
            return part.IsToken && token.Offset <= offset;
        }
        token = default;
        return false;
    }

    public static bool InLiteralOrComment(string text, int offset)
    {
        if (offset < 1 || text.AsSpan(0, offset).IndexOfAny("/\"'`") < 0) return false;
        var scanner = new AuroraSyntaxScanner(text);
        while (TryRead(scanner, out var part))
        {
            if (scanner.Offset < offset) continue;
            if (!part.IsToken)
                return part.Trivia.Kind == SyntaxTriviaKind.LineComment ||
                    part.Trivia.Kind == SyntaxTriviaKind.BlockComment && scanner.Offset > offset;
            return scanner.Offset > offset &&
                part.Token.Kind is SyntaxTokenKind.String or SyntaxTokenKind.StringBlock or
                    SyntaxTokenKind.StringTemplate or SyntaxTokenKind.Regex;
        }
        return false;
    }

    public static bool FollowsComma(string text, TextPosition position)
    {
        var cursor = TextPositionMapper.ToOffset(text, position);
        var scanner = new AuroraSyntaxScanner(text);
        bool comma = false;
        while (TryRead(scanner, out var part) && scanner.Offset <= cursor)
            if (part.IsToken && part.Token.Length != 0) comma = text[part.Token.Offset] == ',';
        return comma;
    }

    public static string? CompleteCall(string text, TextPosition position)
    {
        int offset = TextPositionMapper.ToOffset(text, position);
        var scanner = new AuroraSyntaxScanner(text);
        var closers = new Stack<char>();
        char previous = default;
        while (TryRead(scanner, out var part) && scanner.Offset <= offset)
        {
            if (!part.IsToken || part.Token.Length == 0) continue;
            previous = text[part.Token.Offset];
            switch (previous)
            {
                case '(': closers.Push(')'); break;
                case '[': closers.Push(']'); break;
                case '{': closers.Push('}'); break;
                case ')': case ']': case '}':
                    if (!closers.TryPop(out var expected) || previous != expected) return null;
                    break;
            }
        }
        if (previous is not ('(' or ',') || !closers.TryPeek(out var next) || next != ')' ||
            InLiteralOrComment(text, offset)) return null;
        var repaired = new StringBuilder(text, 0, offset, offset + 16).Append("null");
        foreach (var closer in closers)
        {
            if (closer == '}' && repaired[^1] != '}') repaired.Append(';');
            repaired.Append(closer);
        }
        if (repaired[^1] != '}') repaired.Append(';');
        return repaired.ToString();
    }
}
