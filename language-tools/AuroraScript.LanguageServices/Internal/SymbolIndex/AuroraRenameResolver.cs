using AuroraScript.Compiler;
using AuroraScript.LanguageServices.Features.References;
using AuroraScript.LanguageServices.Features.Rename;
using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Internal.SymbolIndex;

internal static class AuroraRenameResolver
{
    public static RenameResult Rename(
        AuroraWorkspaceIndex index,
        string path,
        TextPosition position,
        string newName)
    {
        if (!IsValidIdentifier(newName))
        {
            return RenameResult.Fail($"Invalid identifier '{newName}'.");
        }

        var module = index.TryGetModule(path);
        if (module == null)
        {
            return RenameResult.Fail("Document is not available in the workspace index.");
        }

        var local = module.Locals.TryGetRenameReferences(position, out var references);
        var field = local ? null : AuroraReferenceResolver.FieldAt(index, module, position);
        if (!local)
            references = AuroraReferenceResolver.Resolve(index, path, position, includeDeclaration: true, forRename: true);
        if (references.Count == 0)
            return RenameResult.Fail("No renameable symbol found at the requested position.");

        if (local && module.Locals.ConflictsWithRename(position, newName) ||
            field?.Parent is Compiler.Ast.TypeDeclaration type && type.TryGetField(newName, out var other) && other != field)
            return RenameResult.Fail($"Renaming to '{newName}' would change an existing binding.");

        string? original = null;
        var changes = new Dictionary<string, List<TextEdit>>(PathComparer);
        var seen = new HashSet<EditKey>();
        for (var i = 0; i < references.Count; i++)
        {
            var reference = references[i];
            if (!seen.Add(new EditKey(reference.Path, reference.Range)))
            {
                continue;
            }

            if (index.TryGetModule(reference.Path) is not { } owner)
                return RenameResult.Fail("Cannot verify the declaration source.");
            var start = TextPositionMapper.ToOffset(owner.Text, reference.Range.Start);
            var end = TextPositionMapper.ToOffset(owner.Text, reference.Range.End);
            if (start >= end || end > owner.Text.Length)
                return RenameResult.Fail("Invalid reference range.");
            original ??= owner.Text[start..end];
            if (!IsValidIdentifier(original) || !owner.Text.AsSpan(start, end - start).SequenceEqual(original))
                return RenameResult.Fail("A reference does not match the declaration. No changes were applied.");
            if (!local && field == null && newName != original &&
                (owner.Symbols.ContainsKey(newName) || owner.ImportsByAlias.ContainsKey(newName) ||
                 owner.Locals.HasNameAt(reference.Range.Start, newName)))
                return RenameResult.Fail($"The name '{newName}' is already in use.");
            if (!changes.TryGetValue(reference.Path, out var edits))
            {
                edits = new List<TextEdit>();
                changes.Add(reference.Path, edits);
            }

            var replacement = owner.Bindings.IsShorthand(reference.Range.Start) && newName != original
                ? field == null ? $"{original}: {newName}" : $"{newName}: {original}"
                : newName;
            edits.Add(new TextEdit(reference.Range, replacement));
        }

        var result = new List<WorkspaceTextEdit>(changes.Count);
        foreach (var pair in changes)
        {
            result.Add(new WorkspaceTextEdit(pair.Key, pair.Value));
        }

        return RenameResult.Ok(result);
    }

    private static bool IsValidIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value) ||
            !IsIdentifierStart(value[0]) ||
            Symbols.FromString(value) != null)
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (!IsIdentifierPart(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIdentifierStart(char c)
    {
        return (c >= 'a' && c <= 'z') ||
               (c >= 'A' && c <= 'Z') ||
               c == '_' ||
               c == '$' ||
               (c >= 0x4e00 && c <= 0x9fbb);
    }

    private static bool IsIdentifierPart(char c)
    {
        return IsIdentifierStart(c) || (c >= '0' && c <= '9');
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly record struct EditKey(string Path, TextRange Range);
}
