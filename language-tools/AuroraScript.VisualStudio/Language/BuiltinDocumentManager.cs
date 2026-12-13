using System;
using System.IO;

namespace AuroraScript.VisualStudio.Language;

internal static class BuiltinDocumentManager
{
    /// <summary>
    /// Directory holding the generated read-only copies of built-in declaration documents.
    /// </summary>
    public static readonly string CacheRootDirectory = Path.Combine(
        Path.GetTempPath(),
        "AuroraScript.VisualStudio",
        "Builtins");

    /// <summary>
    /// Indicates whether a file path points at a generated built-in declaration document.
    /// </summary>
    public static bool IsCachedDocumentPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(filePath);
            return full.StartsWith(CacheRootDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
