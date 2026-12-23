using AuroraScript.Compiler.Analyzer;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Core;
using AuroraScript.Source;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AuroraScript.Compiler.GlobalDeclarations
{
    internal enum GlobalDeclarationKind
    {
        Const,
        Var,
        Function,
        Type
    }

    internal sealed class GlobalDeclarationInfo(
        string filePath, GlobalDeclarationKind kind, Token name, AstNode symbol)
    {
        public string Name => name.Value;
        public GlobalDeclarationKind Kind => kind;
        public string FilePath => filePath;
        public SourceSpan NameRange => name.Range;
        public SourceSpan DeclarationRange => Symbol.Range;
        public IReadOnlyList<AmbientMemberDeclaration> Members =>
            (Symbol as AmbientDeclaration)?.Members ?? Array.Empty<AmbientMemberDeclaration>();
        internal AstNode Symbol { get; } = symbol;
        internal AmbientDocumentation Documentation { get; set; }
        internal CallableSignature? FunctionSignature => Symbol switch
        {
            FunctionDeclaration function => function.Signature,
            VariableDeclaration { DeclaredType.Declaration: FunctionTypeDeclaration type }
                when Kind == GlobalDeclarationKind.Function => type.Signature,
            _ => null
        };
    }

    internal sealed class GlobalDeclarationIndex
    {
        public static readonly GlobalDeclarationIndex Empty = new(
            new Dictionary<string, GlobalDeclarationInfo>(StringComparer.Ordinal),
            Array.Empty<AuroraCompilationDiagnostic>());

        public GlobalDeclarationIndex(
            IReadOnlyDictionary<string, GlobalDeclarationInfo> declarations,
            IReadOnlyList<AuroraCompilationDiagnostic> diagnostics,
            IReadOnlyDictionary<string, FunctionTypeDeclaration> callableTypes = null,
            IReadOnlyList<ModuleDeclaration> modules = null)
        {
            Declarations = declarations ?? new Dictionary<string, GlobalDeclarationInfo>(StringComparer.Ordinal);
            Diagnostics = diagnostics ?? Array.Empty<AuroraCompilationDiagnostic>();
            Modules = modules ?? Array.Empty<ModuleDeclaration>();
            CallableTypes = callableTypes ??
                new Dictionary<string, FunctionTypeDeclaration>(StringComparer.Ordinal);
        }

        public IReadOnlyDictionary<string, GlobalDeclarationInfo> Declarations { get; }
        public IReadOnlyList<AuroraCompilationDiagnostic> Diagnostics { get; }

        /// <summary>
        /// Ambient callable contracts declared as <c>declare type Name(...) ReturnType;</c>.
        /// </summary>
        public IReadOnlyDictionary<string, FunctionTypeDeclaration> CallableTypes { get; }
        public IReadOnlyList<ModuleDeclaration> Modules { get; }

        public bool IsType(string name) =>
            TryGet(name, out var declaration) && declaration.Kind == GlobalDeclarationKind.Type;

        public bool TryGet(string name, out GlobalDeclarationInfo declaration)
        {
            return Declarations.TryGetValue(name, out declaration);
        }
    }

    internal sealed class GlobalDeclarationWorkspaceIndexBuilder(bool includeDocumentation = false)
    {
        private readonly Dictionary<string, GlobalDeclarationInfo> _declarations = new(StringComparer.Ordinal);
        private readonly List<ModuleDeclaration> _modules = new();
        private readonly Dictionary<string, FunctionTypeDeclaration> _callableTypes = new(StringComparer.Ordinal);
        private readonly List<AuroraCompilationDiagnostic> _diagnostics = new();
        private readonly HashSet<string> _files = new(ScriptPath.Comparer);

        public IReadOnlyDictionary<string, GlobalDeclarationInfo> Declarations => _declarations;
        public IReadOnlyList<AuroraCompilationDiagnostic> Diagnostics => _diagnostics;

        public void AddFile(string filePath, string text)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !GlobalDeclarationScanner.IsGlobalFile(text)) return;
            var fullPath = ScriptPath.NormalizeFullPath(filePath);
            if (!_files.Add(fullPath)) return;

            var source = new MemorySource(ScriptPath.GetDirectoryName(fullPath), fullPath, text);
            using var lexer = new AuroraLexer(source.BaseDirectory, source, text);
            var parser = new AuroraParser(lexer, EngineOptions.Default);
            try { parser.Parse(); }
            catch (AuroraCompilationException error) { _diagnostics.AddRange(error.Diagnostics); }

            // Keep completed declarations visible to tooling if a later statement failed.
            var module = parser.Root;
            if (!module.IsGlobalDeclarationFile) return;
            _modules.Add(module);
            var lines = includeDocumentation ? AmbientDocumentation.Lines(text) : null;
            foreach (var type in module.AmbientDeclarations)
                AddDeclaration(new(filePath, GlobalDeclarationKind.Type, type.Name, type), lines);
            foreach (var signature in module.FunctionTypes)
            {
                if (!signature.IsDeclare) continue;
                AddDeclaration(new(filePath, GlobalDeclarationKind.Type, signature.Name, signature), lines);
                _callableTypes.TryAdd(signature.Name.Value, signature);
            }
            foreach (var statement in module.Statements)
                if (statement is VariableDeclaration { IsDeclare: true } variable)
                    AddDeclaration(new(filePath, variable.IsConst ? GlobalDeclarationKind.Const : GlobalDeclarationKind.Var,
                        variable.Name, variable), lines);
            foreach (var function in module.Functions)
                AddDeclaration(new(filePath, GlobalDeclarationKind.Function, function.Name, GetFunctionSymbol(function)), lines);
        }

        public GlobalDeclarationIndex ToIndex()
        {
            return new GlobalDeclarationIndex(
                new Dictionary<string, GlobalDeclarationInfo>(_declarations, StringComparer.Ordinal),
                _diagnostics.ToArray(),
                new Dictionary<string, FunctionTypeDeclaration>(_callableTypes, StringComparer.Ordinal),
                _modules.ToArray());
        }

        private static AstNode GetFunctionSymbol(FunctionDeclaration function)
        {
            var signature = new FunctionTypeDeclaration(function);
            if (!signature.IsStrong) return function;
            // External functions are replaceable values with the same boundary as a typed variable.
            return new VariableDeclaration(MemberAccess.Internal, false, function.Name, null)
            {
                IsDeclare = true, Range = function.Range, Parent = function.Parent,
                DeclaredType = TypeReference.ForCallable("global", signature)
            };
        }

        private void AddDeclaration(GlobalDeclarationInfo declaration, string[] lines)
        {
            if (lines is { Length: > 0 })
            {
                declaration.Documentation = AmbientDocumentation.Read(lines, declaration.DeclarationRange);
                if (declaration.Symbol is AmbientDeclaration type)
                {
                    type.Documentation = declaration.Documentation;
                    foreach (var member in type.Members)
                        member.Documentation = AmbientDocumentation.Read(lines, member.Range);
                }
            }
            if (_declarations.TryAdd(declaration.Name, declaration)) return;
            var existing = _declarations[declaration.Name];
            _diagnostics.Add(new AuroraCompilationDiagnostic(AuroraCompilationStage.Binding,
                $"Duplicate global declaration '{declaration.Name}'. First declared in {existing.FilePath}.",
                declaration.NameRange));
        }
    }

    internal static class GlobalDeclarationScanner
    {
        // Classify only the header. The parser diagnoses malformed headers and owns all declaration syntax.
        public static bool IsGlobalFile(string text)
        {
            var span = text.AsSpan().TrimStart();
            if (span.IsEmpty) return false;
            if (span[0] == '@' && span.Length > 1 && !char.IsWhiteSpace(span[1]) && span[1] != '/')
                return span.StartsWith("@global", StringComparison.Ordinal) &&
                    (span.Length == 7 || !AuroraLexer.IsIdentifierPart(span[7]));
            if (span[0] is not ('/' or '@' or '\uFEFF')) return false;
            using var reader = new StringReader(text);
            return HasGlobalHeader(reader);
        }

        public static bool TryReadGlobalDeclarationSource(ScriptSource source, out string text)
        {
            text = string.Empty;
            if (source == null)
            {
                return false;
            }

            if (source is FileSource fileSource &&
                !HasGlobalHeader(fileSource.FullPath, fileSource.Encoding))
            {
                return false;
            }

            text = source.ReadSource();
            return IsGlobalFile(text);
        }

        public static GlobalDeclarationIndex BuildIndex(IEnumerable<(string Path, string Text)> documents)
        {
            var builder = new GlobalDeclarationWorkspaceIndexBuilder();
            foreach (var document in documents)
            {
                builder.AddFile(document.Path, document.Text);
            }

            return builder.ToIndex();
        }

        public static async Task<GlobalDeclarationIndex> BuildIndexAsync(
            IScriptSourceResolver resolver,
            string extension,
            CancellationToken cancellationToken = default)
        {
            if (resolver == null)
            {
                return GlobalDeclarationIndex.Empty;
            }

            var builder = new GlobalDeclarationWorkspaceIndexBuilder();
            var resolverRoot = ScriptPath.NormalizeBaseDirectory(resolver.Root);
            var query = new ScriptSourceQuery(extension, Encoding.UTF8);
            await foreach (var source in resolver.GetAllSourcesAsync(query, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceRoot = string.IsNullOrWhiteSpace(source.BaseDirectory)
                    ? resolverRoot
                    : ScriptPath.NormalizeBaseDirectory(source.BaseDirectory);
                if (!IsProjectSource(sourceRoot, source.FullPath))
                {
                    continue;
                }

                try
                {
                    if (TryReadGlobalDeclarationSource(source, out var text))
                    {
                        builder.AddFile(source.FullPath, text);
                    }
                }
                catch (Exception ex) when (IsSourceReadFailure(ex))
                {
                }
            }

            return builder.ToIndex();
        }

        public static IEnumerable<string> EnumerateWorkspaceScriptFiles(string baseDirectory, string extension)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory) ||
                !Directory.Exists(baseDirectory))
            {
                yield break;
            }

            baseDirectory = ScriptPath.NormalizeBaseDirectory(baseDirectory);
            extension = ScriptResolveContext.NormalizeExtension(extension);
            var pending = new Queue<string>();
            pending.Enqueue(baseDirectory);
            while (pending.Count != 0)
            {
                var directory = pending.Dequeue();
                IEnumerable<string> childDirectories;
                try
                {
                    childDirectories = Directory.EnumerateDirectories(directory);
                }
                catch (Exception ex) when (IsSourceReadFailure(ex))
                {
                    continue;
                }

                foreach (var child in childDirectories)
                {
                    pending.Enqueue(child);
                }

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(directory, "*" + extension, SearchOption.TopDirectoryOnly);
                }
                catch (Exception ex) when (IsSourceReadFailure(ex))
                {
                    continue;
                }

                foreach (var file in files)
                {
                    var normalized = ScriptPath.NormalizeFullPath(file);
                    if (IsProjectSource(baseDirectory, normalized))
                    {
                        yield return normalized;
                    }
                }
            }
        }

        public static bool IsProjectSource(string normalizedRoot, string fullPath)
        {
            if (string.IsNullOrWhiteSpace(normalizedRoot) ||
                string.IsNullOrWhiteSpace(fullPath))
            {
                return false;
            }

            fullPath = ScriptPath.NormalizeFullPath(fullPath);
            normalizedRoot = ScriptPath.NormalizeBaseDirectory(normalizedRoot);
            return ScriptPath.IsWithinNormalizedRoot(normalizedRoot, fullPath);
        }

        private static bool IsSourceReadFailure(Exception exception)
        {
            return exception is FileNotFoundException
                or DirectoryNotFoundException
                or IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException
                or KeyNotFoundException;
        }

        private static bool HasGlobalHeader(string path, Encoding encoding)
        {
            using var reader = new StreamReader(path, encoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return HasGlobalHeader(reader);
        }

        private static bool HasGlobalHeader(TextReader reader)
        {
            if (ReadSignificantChar(reader) != '@' || ReadSignificantChar(reader) != 'g') return false;
            foreach (var ch in "lobal")
                if (reader.Read() != ch) return false;
            var next = reader.Peek();
            return next < 0 || !AuroraLexer.IsIdentifierPart((char)next);
        }

        private static int ReadSignificantChar(TextReader reader)
        {
            while (true)
            {
                var ch = reader.Read();
                if (ch < 0) return ch;
                if (char.IsWhiteSpace((char)ch) || ch == '\uFEFF') continue;
                if (ch != '/') return ch;
                switch (reader.Read())
                {
                    case '/':
                        while (reader.Read() is not (-1 or '\r' or '\n')) { }
                        break;
                    case '*':
                        while (true)
                        {
                            var current = reader.Read();
                            if (current < 0) return -1;
                            if (current != '*' || reader.Peek() != '/') continue;
                            reader.Read();
                            break;
                        }
                        break;
                    default: return -1;
                }
            }
        }
    }
}
