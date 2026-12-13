using AuroraScript.LanguageServices.Features.Definition;
using AuroraScript.LanguageServices.Text;
using System;

namespace AuroraScript.LanguageServices.Internal;

internal static class LightweightBuiltinDefinitionQuery
{
    public static bool TryResolve(
        BuiltinDefinitionDocuments builtinDocuments,
        string sourceText,
        TextPosition position,
        out DefinitionLocation location)
    {
        location = null!;
        if (builtinDocuments == null ||
            !TryGetIdentifierAtPosition(sourceText, position, out var token))
        {
            return false;
        }

        var maskedSource = LightweightDeclarations.MaskCommentsAndStrings(sourceText);
        if (token.Start >= maskedSource.Length ||
            maskedSource[token.Start] == ' ')
        {
            return false;
        }

        if (TryReadIdentifierBeforeDot(maskedSource, token.Start, out var ownerName))
        {
            return !LightweightDeclarations.IsTextuallyDeclaredName(maskedSource, ownerName) &&
                builtinDocuments.TryGetMemberLocation(ownerName, token.Value, out location);
        }

        if (!LightweightDeclarations.IsTextuallyDeclaredName(maskedSource, token.Value) &&
            builtinDocuments.TryGetGlobalLocation(token.Value, out location))
        {
            return true;
        }

        return false;
    }

    private static bool TryGetIdentifierAtPosition(
        string sourceText,
        TextPosition position,
        out IdentifierToken token)
    {
        token = default;
        if (string.IsNullOrEmpty(sourceText))
        {
            return false;
        }

        var offset = TextPositionMapper.ToOffset(sourceText, position);
        if (offset >= sourceText.Length)
        {
            offset = sourceText.Length - 1;
        }

        if (offset > 0 && !IsIdentifierPart(sourceText[offset]) && IsIdentifierPart(sourceText[offset - 1]))
        {
            offset--;
        }

        if (offset < 0 || offset >= sourceText.Length || !IsIdentifierPart(sourceText[offset]))
        {
            return false;
        }

        var start = offset;
        while (start > 0 && IsIdentifierPart(sourceText[start - 1]))
        {
            start--;
        }

        if (!IsIdentifierStart(sourceText[start]))
        {
            return false;
        }

        var end = offset + 1;
        while (end < sourceText.Length && IsIdentifierPart(sourceText[end]))
        {
            end++;
        }

        token = new IdentifierToken(sourceText.Substring(start, end - start), start, end);
        return true;
    }

    private static bool TryReadIdentifierBeforeDot(string sourceText, int tokenStart, out string identifier)
    {
        identifier = string.Empty;
        var index = tokenStart - 1;
        while (index >= 0 && char.IsWhiteSpace(sourceText[index]))
        {
            index--;
        }

        if (index < 0 || sourceText[index] != '.')
        {
            return false;
        }

        index--;
        while (index >= 0 && char.IsWhiteSpace(sourceText[index]))
        {
            index--;
        }

        var end = index + 1;
        while (index >= 0 && IsIdentifierPart(sourceText[index]))
        {
            index--;
        }

        var start = index + 1;
        if (start >= end || !IsIdentifierStart(sourceText[start]))
        {
            return false;
        }

        identifier = sourceText.Substring(start, end - start);
        return true;
    }

    private static bool IsIdentifierStart(char value)
    {
        return value == '_' || value == '$' || char.IsLetter(value);
    }

    private static bool IsIdentifierPart(char value)
    {
        return IsIdentifierStart(value) || char.IsDigit(value);
    }

    private readonly record struct IdentifierToken(string Value, int Start, int End);
}
