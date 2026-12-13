using System;
using System.Text.RegularExpressions;

namespace AuroraScript.LanguageServices.Internal;

internal static class LightweightDeclarations
{
    private const string IdentifierBoundary = @"[$_\p{L}\p{Nd}]";

    internal static bool IsTextuallyDeclaredName(string maskedSource, string name)
    {
        if (string.IsNullOrWhiteSpace(maskedSource) || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        const string identifier = @"[$_\p{L}][$_\p{L}\p{Nd}]*";
        var escapedName = Regex.Escape(name);
        var binding = $@"(?:var|const)\s+(?:{identifier}(?:\s*\.\s*{identifier})?\s+)?{escapedName}(?!{IdentifierBoundary})(?=\s*(?:[;=]|in\b|$))";
        var declaration = $@"(?:type|func|import)\s+{escapedName}(?!{IdentifierBoundary})";
        var parameter = $@"(?:type|func)\s+{identifier}\s*\([^)]*(?<!{IdentifierBoundary}){escapedName}(?!{IdentifierBoundary})(?!\s+(?:\.\.\.)?[$_\p{{L}}])";
        return Regex.IsMatch(maskedSource, $@"(?<!{IdentifierBoundary})(?:{binding}|{declaration}|{parameter})",
            RegexOptions.CultureInvariant);
    }

    internal static string MaskCommentsAndStrings(string sourceText)
    {
        if (string.IsNullOrEmpty(sourceText))
        {
            return string.Empty;
        }

        var chars = sourceText.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var current = chars[i];
            if (current == '/' && i + 1 < chars.Length && chars[i + 1] == '/')
            {
                MaskUntilLineEnd(chars, ref i);
                continue;
            }

            if (current == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
            {
                MaskBlockComment(chars, ref i);
                continue;
            }

            if (current == '"' || current == '\'' || current == '`')
            {
                MaskQuotedString(chars, ref i, current);
            }
        }

        return new string(chars);
    }

    private static void MaskUntilLineEnd(char[] chars, ref int index)
    {
        while (index < chars.Length && chars[index] != '\r' && chars[index] != '\n')
        {
            chars[index++] = ' ';
        }

        index--;
    }

    private static void MaskBlockComment(char[] chars, ref int index)
    {
        chars[index++] = ' ';
        chars[index++] = ' ';
        while (index < chars.Length)
        {
            var current = chars[index];
            if (current == '*' && index + 1 < chars.Length && chars[index + 1] == '/')
            {
                chars[index++] = ' ';
                chars[index] = ' ';
                return;
            }

            if (current != '\r' && current != '\n')
            {
                chars[index] = ' ';
            }

            index++;
        }

        index--;
    }

    private static void MaskQuotedString(char[] chars, ref int index, char quote)
    {
        chars[index++] = ' ';
        while (index < chars.Length)
        {
            var current = chars[index];
            if (current == '\\')
            {
                chars[index++] = ' ';
                if (index < chars.Length && chars[index] != '\r' && chars[index] != '\n')
                {
                    chars[index] = ' ';
                }
            }
            else if (current == quote)
            {
                chars[index] = ' ';
                return;
            }
            else if (current == '\r' || current == '\n')
            {
                return;
            }
            else
            {
                chars[index] = ' ';
            }

            index++;
        }

        index--;
    }
}
