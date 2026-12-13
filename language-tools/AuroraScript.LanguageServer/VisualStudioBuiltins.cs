using AuroraScript.LanguageServices.Features.Definition;
using AuroraScript.LanguageServices.Text;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AuroraScript.LanguageServer;

// Visual Studio navigates to physical files. Materialize only the requested
// catalog document, never a URI or file name supplied in an editor request.
internal static class VisualStudioBuiltins
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "AuroraScript.VisualStudio", "Builtins")
        + Path.DirectorySeparatorChar;

    internal static bool IsCachePath(string path) => path.StartsWith(Root, StringComparison.OrdinalIgnoreCase);

    internal static string VirtualUri(string path) => "aurora-builtin:/" + Path.GetFileName(path);

    internal static DefinitionLocation LocalDefinition(BuiltinDocument document, TextRange range)
    {
        var name = Path.GetFileName(document.Uri);
        var bytes = Encoding.UTF8.GetBytes(document.Text);
        // A version or locale change must not replace a file already open in another VS instance.
        var directory = Path.Combine(Root, Convert.ToHexString(SHA256.HashData(bytes), 0, 12));
        var path = Path.Combine(directory, name);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                File.WriteAllBytes(temp, bytes);
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { } // Another VS instance published the same text.
                File.SetAttributes(path, FileAttributes.ReadOnly);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        return new DefinitionLocation(path, range);
    }
}
