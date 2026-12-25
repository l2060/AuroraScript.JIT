using AuroraScript.Core;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.GlobalDeclarations;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Diagnostics;
using AuroraScript.LanguageServices.Features.Completion;
using AuroraScript.LanguageServices.Features.Definition;
using AuroraScript.LanguageServices.Features.Formatting;
using AuroraScript.LanguageServices.Features.Hover;
using AuroraScript.LanguageServices.Features.References;
using AuroraScript.LanguageServices.Features.Rename;
using AuroraScript.LanguageServices.Features.SemanticTokens;
using AuroraScript.LanguageServices.Features.SignatureHelp;
using AuroraScript.LanguageServices.Internal;
using AuroraScript.LanguageServices.Internal.SymbolIndex;
using AuroraScript.LanguageServices.Parsing;
using AuroraScript.LanguageServices.Semantics;
using AuroraScript.LanguageServices.Text;
using AuroraScript.LanguageServices.Workspace;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AuroraScript.LanguageServices;

public sealed class AuroraLanguageService : IDisposable
{
    private readonly AuroraLanguageServiceOptions _options;
    private AuroraParseService _parseService;
    private AuroraWorkspace _workspace;
    private readonly BuiltinApiCatalog _builtins;
    private BuiltinDefinitionDocuments _builtinDocuments;
    private readonly object _indexLock = new();
    private FileSystemWatcher? _watcher;
    private volatile bool _diskChanged;
    private bool _refreshWorkspace;
    private AuroraWorkspaceSnapshot? _ambientSnapshot;
    private string? _ambientRoot;
    private List<AuroraWorkspaceDocument>? _diskDocuments;
    private AuroraWorkspaceSnapshot? _indexSnapshot;
    private readonly AuroraWorkspaceIndexCache _workspaceIndexCache = new();
    private readonly Dictionary<string, string> _globalSources = new(AuroraWorkspaceSnapshot.PathComparer);
    private AmbientContractCatalog _ambientCatalog = AmbientContractCatalog.Empty;

    public AuroraLanguageService(BuiltinApiCatalog builtins)
        : this(new AuroraLanguageServiceOptions(builtins))
    {
    }

    public AuroraLanguageService(AuroraLanguageServiceOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _builtins = options.Builtins;
        _parseService = new AuroraParseService(options.ToEngineOptions());
        _workspace = new AuroraWorkspace(options.BaseDirectory);
        DocumentationLocale = options.DocumentationLocale;
        _builtinDocuments = new BuiltinDefinitionDocuments(_builtins, DocumentationLocale);
    }

    public AuroraWorkspace Workspace => _workspace;

    public string DocumentationLocale { get; private set; }

    public void SetDocumentationLocale(string? locale)
    {
        var normalized = AuroraLanguageServiceOptions.NormalizeDocumentationLocale(locale);
        if (DocumentationLocale == normalized) return;
        DocumentationLocale = normalized;
        _builtinDocuments = new BuiltinDefinitionDocuments(_builtins, DocumentationLocale);
    }

    public void SetWorkspaceRoot(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return;
        }

        var normalized = ScriptPath.NormalizeBaseDirectory(baseDirectory);
        lock (_indexLock)
        {
            if (string.Equals(_workspace.BaseDirectory, normalized, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return;
            }

            StopWatching();
            _workspace = _workspace.Rebase(normalized);
            if (!_options.HasExplicitSourceResolver)
            {
                _parseService = new AuroraParseService(_options.ToEngineOptions(normalized));
            }
            _workspaceIndexCache.Clear();
            _globalSources.Clear();
            _ambientCatalog = AmbientContractCatalog.Empty;
        }
    }

    public void OpenOrUpdateDocument(string path, string text, int version = 0)
    {
        var normalized = ScriptPath.GetFullPath(_workspace.BaseDirectory, path);
        bool global = IsGlobal(normalized) || GlobalDeclarationScanner.IsGlobalFile(text);
        _workspace.Update(normalized, text, version);
        InvalidateDiagnostics(normalized, global);
    }

    public void CloseDocument(string path)
    {
        var normalized = ScriptPath.GetFullPath(_workspace.BaseDirectory, path);
        var global = IsGlobal(normalized);
        _workspace.Remove(normalized);
        // A closed buffer can reveal an on-disk global declaration.
        InvalidateDiagnostics(normalized, global || _diskDocuments?.Exists(file =>
            ScriptPath.Comparer.Equals(file.Path, normalized) && GlobalDeclarationScanner.IsGlobalFile(file.Text)) == true);
    }

    private bool IsGlobal(string path) =>
        (_workspace.TryGetNormalized(path, out var open) ||
         _indexSnapshot?.Documents.TryGetValue(path, out open) == true) &&
        GlobalDeclarationScanner.IsGlobalFile(open.Text);

    private void InvalidateDiagnostics(string changed, bool all)
    {
        _refreshWorkspace = all || _diskChanged;
        if (_refreshWorkspace) _workspaceIndexCache.Clear();
        HashSet<string>? dirty = null;
        foreach (var doc in _workspace.Documents)
        {
            if (_refreshWorkspace || doc.HasUnresolvedImport || ScriptPath.Comparer.Equals(doc.Path, changed))
            {
                doc.Diagnostics = null;
                if (doc.HasUnresolvedImport)
                    (dirty ??= new(ScriptPath.Comparer)).Add(doc.Path);
            }
        }
        if (_refreshWorkspace) return;
        // Propagate through open importers, including cycles and previously missing files.
        bool again;
        do
        {
            again = false;
            foreach (var doc in _workspace.Documents)
            {
                if (doc.Diagnostics == null) continue;
                foreach (var dependency in doc.Imports)
                {
                    if (!ScriptPath.Comparer.Equals(dependency, changed) && dirty?.Contains(dependency) != true) continue;
                    doc.Diagnostics = null;
                    (dirty ??= new(ScriptPath.Comparer)).Add(doc.Path);
                    again = true;
                    break;
                }
            }
        } while (again);
    }

    internal bool NeedsDiagnostics(AuroraWorkspaceDocument document) =>
        _refreshWorkspace || document.Diagnostics == null;

    public void WarmWorkspaceIndex(bool watchFiles = false)
    {
        lock (_indexLock)
        {
            if (watchFiles && _watcher == null && _options.IndexWorkspaceFiles &&
                Directory.Exists(_workspace.BaseDirectory))
            {
                try
                {
                    _watcher = new FileSystemWatcher(_workspace.BaseDirectory, "*" + _options.Extension)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                    };
                    _watcher.Created += InvalidateDisk;
                    _watcher.Changed += InvalidateDisk;
                    _watcher.Renamed += InvalidateDisk;
                    _watcher.Deleted += InvalidateDisk;
                    _watcher.Error += InvalidateDisk;
                    _watcher.EnableRaisingEvents = true;
                }
                catch (Exception ex) when (IsFileReadFailure(ex) || ex is ArgumentException)
                {
                    StopWatching(); // Fall back to fresh reads on unwatchable roots.
                }
            }
            var snapshot = CreateIndexSnapshot();
            GetAmbientCatalog(snapshot, _workspace.BaseDirectory);
        }
    }

    private void InvalidateDisk(object sender, EventArgs args) => _diskChanged = true;

    private void StopWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
        _diskDocuments = null;
        _indexSnapshot = null;
    }

    public void Dispose()
    {
        lock (_indexLock) StopWatching();
    }

    public AuroraParseResult ParseText(string sourceName, string sourceText, string? baseDirectory = null)
    {
        return _parseService.ParseText(sourceName, sourceText, baseDirectory);
    }

    public AuroraParseResult ParseDocument(string path)
    {
        if (!TryGetWorkspaceText(path, out var normalizedPath, out var text))
        {
            return new AuroraParseResult(null, Array.Empty<LanguageDiagnostic>());
        }

        GlobalDeclarationIndex globals;
        lock (_indexLock) globals = GetAmbientCatalog(CreateIndexSnapshot(), normalizedPath).Index;
        return _parseService.ParseText(normalizedPath, text, _workspace.BaseDirectory, _workspace.CreateSnapshot(), globals);
    }

    public IReadOnlyList<LanguageDiagnostic> GetDiagnostics(string sourceName, string sourceText, string? baseDirectory = null)
    {
        var parseResult = ParseText(sourceName, sourceText, baseDirectory);
        var diagnostics = AnalyzeDocument(parseResult, sourceName, sourceText, baseDirectory, null);
        return AppendGlobalDiagnostics(diagnostics, baseDirectory, sourceName, sourceText, null);
    }

    public IReadOnlyList<LanguageDiagnostic> GetDiagnostics(string path)
    {
        return _workspace.TryGetDocument(path, out var doc) ? GetDiagnostics(doc) : Array.Empty<LanguageDiagnostic>();
    }

    internal IReadOnlyList<LanguageDiagnostic> GetDiagnostics(AuroraWorkspaceDocument doc)
    {
        lock (_indexLock)
        {
            var snapshot = CreateIndexSnapshot();
            var ambient = GetAmbientCatalog(snapshot, doc.Path);
            if (doc.Diagnostics != null && doc.Imports.Length == 0 && !doc.HasUnresolvedImport)
                return doc.Diagnostics;
            var parsed = _parseService.ParseText(doc.Path, doc.Text, _workspace.BaseDirectory, snapshot, ambient.Index);
            if (parsed.Module is { Imports.Count: > 0 } module)
            {
                doc.Imports = new string[module.Imports.Count];
                doc.HasUnresolvedImport = false;
                for (int i = 0; i < module.Imports.Count; i++)
                {
                    var target = module.Imports[i].Reference.FullPath;
                    if (string.IsNullOrEmpty(target)) doc.HasUnresolvedImport = true;
                    doc.Imports[i] = target ?? string.Empty;
                }
            }
            var diagnostics = AnalyzeDocument(parsed, doc.Path, doc.Text, _workspace.BaseDirectory, ambient);
            return doc.Diagnostics = AppendGlobalDiagnostics(diagnostics, ambient.Index, doc.Path);
        }
    }

    private IReadOnlyList<LanguageDiagnostic> AnalyzeDocument(AuroraParseResult parsed, string path, string text,
        string? baseDirectory, AmbientContractCatalog? ambient)
    {
        if (parsed.Diagnostics is not [{ Code: "AS2110" } error])
            return new AuroraSemanticAnalyzer(_builtins).Analyze(parsed, ambient).Diagnostics;

        // The compiler rejected a type prefix, so there is no AST to query.
        // Preview the quoted key in memory to infer the alternative expression.
        var range = error.Range;
        var start = TextPositionMapper.ToOffset(text, range.Start);
        var end = TextPositionMapper.ToOffset(text, range.End);
        var name = text[start..end];
        var quote = LanguageQuickFix.QuoteTDocName(name, range);
        var preview = text[..start] + quote.Edit.NewText + text[end..];
        var module = _parseService.ParseText(path, preview, baseDirectory, null, ambient?.Index, resolveImports: false).Module;
        var type = module != null && AstQuery.Find(module, range.Start)?.Expression is MapKeyValueExpression entry &&
            entry.Value is TypedDocumentExpression value
            ? new ExpressionTypeResolver(module, _builtins, ambient).InferDocumentContract(value.Value) : null;
        return new[] { error.WithTDocFixes(name, type) };
    }

    public HoverResult? GetHover(string sourceName, string sourceText, TextPosition position, string? baseDirectory = null)
    {
        if (GlobalDeclarationScanner.IsGlobalFile(sourceText))
        {
            var declarations = new GlobalDeclarationWorkspaceIndexBuilder(includeDocumentation: true);
            declarations.AddFile(sourceName, sourceText);
            var declarationHover = AmbientDeclarationQuery.DeclarationHover(new AmbientContractCatalog(declarations.ToIndex()), sourceName, position);
            if (declarationHover != null) return declarationHover;
        }
        var snapshot = CreateWorkspaceSnapshot(sourceName, sourceText, null, out var path, baseDirectory);
        var ambient = new AmbientContractCatalog(BuildGlobalDeclarationIndex(snapshot));
        var index = AuroraWorkspaceIndex.ForDocument(_parseService, snapshot, path, null, ambient.Index);
        var module = index.TryGetModule(path)?.Module;
        if (module == null && GlobalDeclarationScanner.IsGlobalFile(sourceText))
            module = ParseText(sourceName, sourceText, baseDirectory).Module;
        return ResolveHover(index, ambient, module, path, sourceText, position);
    }

    public HoverResult? GetHover(string path, TextPosition position)
    {
        if (!TryGetWorkspaceText(path, out var normalizedPath, out var text))
        {
            return null;
        }

        var index = GetDocumentIndex(normalizedPath, out var ambient);
        var indexed = index.TryGetModule(normalizedPath);
        var module = indexed?.Module;
        if (GlobalDeclarationScanner.IsGlobalFile(text))
        {
            var declarationHover = AmbientDeclarationQuery.DeclarationHover(ambient, normalizedPath, position);
            if (declarationHover != null) return declarationHover;
            module ??= ParseDocument(normalizedPath).Module;
        }
        return ResolveHover(index, ambient, module, normalizedPath, text, position);
    }

    private HoverResult? ResolveHover(AuroraWorkspaceIndex index, AmbientContractCatalog ambient,
        ModuleDeclaration? module, string normalizedPath, string text, TextPosition position)
    {
        if (module == null)
        {
            if (AnnotationDocumentation.TryGetHover(text, position, DocumentationLocale, out var fallbackAnnotationHover))
            {
                return fallbackAnnotationHover;
            }

            return LightweightBuiltinHoverQuery.TryResolve(_builtins, text, position, DocumentationLocale, out var fallbackBuiltinHover)
                ? fallbackBuiltinHover
                : null;
        }

        var expressionTypes = new ExpressionTypeResolver(module, _builtins, ambient, index, normalizedPath);
        var docs = new ScriptDocumentationQuery(expressionTypes, DocumentationLocale);
        if (docs.TryGetHover(module, normalizedPath, text, position, out var scriptHover))
        {
            return scriptHover;
        }

        if (AnnotationDocumentation.TryGetHover(text, position, DocumentationLocale, out var annotationHover))
        {
            return annotationHover;
        }

        var context = AstQuery.Find(module, position);
        if (context == null)
        {
            return LightweightBuiltinHoverQuery.TryResolve(_builtins, text, position, DocumentationLocale, out var fallbackBuiltinHover)
                ? fallbackBuiltinHover
                : null;
        }

        if (BuiltinQuery.TryGetHover(
                _builtins,
                module,
                context,
                DocumentationLocale,
                out var hover,
                expressionTypes))
        {
            return hover;
        }

        if (TryGetStructuralTypeHover(
            module,
            context,
            index,
            normalizedPath,
            out var structuralHover))
        {
            return structuralHover;
        }

        if (AmbientDeclarationQuery.TryGetHover(
                ambient,
                index.TryGetModule(normalizedPath) ?? new AuroraModuleIndex(normalizedPath, text, module),
                context,
                position,
                out var ambientHover,
                index,
                _builtins))
        {
            return ambientHover;
        }

        if (AuroraShapeQuery.TryGetFieldHover(
            module,
            context,
            index,
            normalizedPath,
            out var fieldHover))
        {
            return fieldHover;
        }

        if (TryGetUserSymbolHover(index, normalizedPath, expressionTypes, position, context, out var userHover))
        {
            return userHover;
        }

        return LightweightBuiltinHoverQuery.TryResolve(_builtins, text, position, DocumentationLocale, out var lightweightHover)
            ? lightweightHover
            : null;
    }

    public CompletionResult GetCompletions(string sourceName, string sourceText, TextPosition position, string? baseDirectory = null)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(baseDirectory)
            ? AuroraWorkspaceIndex.NormalizePath(sourceName)
            : AuroraWorkspaceSnapshot.NormalizePath(sourceName, baseDirectory);
        return CompleteDocument(normalizedPath, sourceText, position, useWorkspace: false);
    }

    public CompletionResult GetCompletions(string path, TextPosition position)
    {
        return TryGetWorkspaceText(path, out var normalizedPath, out var text)
            ? CompleteDocument(normalizedPath, text, position, useWorkspace: true)
            : BuiltinQuery.GetCompletions(_builtins, null, null, DocumentationLocale);
    }

    private CompletionResult CompleteDocument(string path, string text, TextPosition position, bool useWorkspace)
    {
        AuroraWorkspaceSnapshot Snapshot(string source) => useWorkspace
            ? CreateCompletionSnapshot(path, source)
            : CreateWorkspaceSnapshot(path, source, null, out _);

        var offset = TextPositionMapper.ToOffset(text, position);
        if (EditorCursor.InLiteralOrComment(text, offset))
            return new CompletionResult(Array.Empty<CompletionItem>());

        AmbientContractCatalog ambient;
        AuroraWorkspaceIndex index;
        if (useWorkspace)
            index = GetDocumentIndex(path, out ambient);
        else
        {
            var snapshot = Snapshot(text);
            ambient = new AmbientContractCatalog(BuildGlobalDeclarationIndex(snapshot));
            index = AuroraWorkspaceIndex.ForDocument(_parseService, snapshot, path, null, ambient.Index);
        }
        var module = index.TryGetModule(path);
        if (module == null)
        {
            var completionText = GetCompletionSourceText(text, position);
            if (!ReferenceEquals(completionText, text))
            {
                index = AuroraWorkspaceIndex.ForDocument(_parseService, Snapshot(completionText), path, null, ambient.Index);
                module = index.TryGetModule(path);
            }
        }

        if (module == null)
        {
            // An unfinished call may still lack its closing delimiter.
            if (LightweightCompletionQuery.TryGetMemberOwner(text, position, out var owner))
            {
                return ambient.TryGetRoot(owner, out _)
                    ? AmbientDeclarationQuery.GetMemberCompletions(ambient, owner, instanceMembers: false)
                    : BuiltinQuery.GetMemberCompletions(_builtins, null, owner, DocumentationLocale);
            }
            var global = BuiltinQuery.GetCompletions(_builtins, null, null, DocumentationLocale);
            var keywords = AnnotationDocumentation.StatementKeywords(text, position, DocumentationLocale);
            return keywords.IsEmpty ? global : MergeCompletions(null, global, keywords);
        }

        var context = AstQuery.Find(module.Module, position);
        var expressionTypes = new ExpressionTypeResolver(module.Module, _builtins, ambient, index, path);
        var builtins = BuiltinQuery.GetCompletions(_builtins, module.Module, context, DocumentationLocale, expressionTypes);
        var script = AuroraCompletionResolver.GetCompletions(index, module, position, context, ambient, expressionTypes);
        return MergeCompletions(script, builtins, AnnotationDocumentation.StatementKeywords(text, position, DocumentationLocale));
    }

    public SignatureHelpResult? GetSignatureHelp(string sourceName, string sourceText, TextPosition position, string? baseDirectory = null)
    {
        var parseResult = ParseText(sourceName, sourceText, baseDirectory);
        if (parseResult.Module == null)
        {
            var repaired = EditorCursor.CompleteCall(sourceText, position);
            if (repaired == null) return null;
            parseResult = ParseText(sourceName, repaired, baseDirectory);
            if (parseResult.Module == null) return null;
            sourceText = repaired;
        }

        var context = AstQuery.Find(parseResult.Module, position);
        if (context == null)
        {
            return null;
        }

        var snapshot = CreateWorkspaceSnapshot(sourceName, sourceText, null, out var path, baseDirectory);
        var index = AuroraWorkspaceIndex.Build(_parseService, snapshot, path);
        var ambient = new AmbientContractCatalog(BuildGlobalDeclarationIndex(snapshot));
        return ResolveSignatureHelp(path, sourceText, parseResult.Module, context, position, index, ambient);
    }

    public SignatureHelpResult? GetSignatureHelp(string path, TextPosition position)
    {
        if (!TryGetWorkspaceText(path, out var normalizedPath, out var text))
        {
            return null;
        }

        var index = GetDocumentIndex(normalizedPath, out var ambient);
        var indexed = index.TryGetModule(normalizedPath);
        var module = indexed?.Module;
        if (module == null && GlobalDeclarationScanner.IsGlobalFile(text))
            module = ParseDocument(normalizedPath).Module;
        if (module == null)
        {
            var repaired = EditorCursor.CompleteCall(text, position);
            if (repaired == null) return null;
            index = AuroraWorkspaceIndex.ForDocument(_parseService,
                CreateCompletionSnapshot(normalizedPath, repaired), normalizedPath, null, ambient.Index);
            module = index.TryGetModule(normalizedPath)?.Module;
            if (module == null) return null;
            text = repaired;
        }

        var context = AstQuery.Find(module, position);
        if (context == null)
        {
            return null;
        }


        return ResolveSignatureHelp(normalizedPath, text, module, context, position, index, ambient);
    }

    private SignatureHelpResult? ResolveSignatureHelp(string normalizedPath, string text, ModuleDeclaration module,
        AstQueryContext context, TextPosition position, AuroraWorkspaceIndex index, AmbientContractCatalog ambient)
    {
        var expressionTypes = new ExpressionTypeResolver(module, _builtins, ambient, index, normalizedPath);
        var result = BuiltinQuery.GetSignatureHelp(_builtins, module, context, position, DocumentationLocale, expressionTypes);
        if (result == null)
        {
            var indexed = index.TryGetModule(normalizedPath) ?? new AuroraModuleIndex(normalizedPath, text, module);
            result = AmbientDeclarationQuery.TryGetSignatureHelp(ambient, indexed, context, position, expressionTypes) ??
                ScriptSignatureQuery.TryGetSignatureHelp(index, normalizedPath, expressionTypes, context, position);
        }
        if (result == null || context.Call is not { } call || result.ActiveParameter < 0 ||
            result.ActiveParameter >= call.Arguments.Count ||
            call.Arguments[result.ActiveParameter].Range.Contains(position) || !EditorCursor.FollowsComma(text, position))
            return result;
        var next = result.ActiveParameter + 1;
        return next < result.Signatures[result.ActiveSignature].Parameters.Count
            ? new SignatureHelpResult(result.Signatures, result.ActiveSignature, next) : result;
    }

    public DefinitionLocation? GetDefinition(
        string sourceName,
        string sourceText,
        TextPosition position,
        IEnumerable<AuroraWorkspaceDocument>? workspaceDocuments = null)
    {
        if (BuiltinDefinitionDocuments.IsBuiltinUri(sourceName))
        {
            return _builtinDocuments.TryGetDocumentDefinition(sourceName, position, out var builtinDefinition)
                ? builtinDefinition
                : null;
        }

        var snapshot = CreateWorkspaceSnapshot(sourceName, sourceText, workspaceDocuments, out var normalizedSource);
        var index = AuroraWorkspaceIndex.Build(_parseService, snapshot, normalizedSource);
        var globalIndex = BuildGlobalDeclarationIndex(snapshot);
        return ResolveBuiltinDefinition(normalizedSource, sourceText, position, index, new AmbientContractCatalog(globalIndex)) ??
            ResolveStructuralTypeDefinition(index, normalizedSource, position) ??
            ResolveAmbientDefinition(index, normalizedSource, position, globalIndex) ??
            AuroraDefinitionResolver.Resolve(index, normalizedSource, position, globalIndex);
    }

    public DefinitionLocation? GetDefinition(string path, TextPosition position)
    {
        if (BuiltinDefinitionDocuments.IsBuiltinUri(path))
        {
            return _builtinDocuments.TryGetDocumentDefinition(path, position, out var builtinDefinition)
                ? builtinDefinition
                : null;
        }

        if (!TryGetWorkspaceText(path, out var normalizedPath, out var text))
        {
            return null;
        }

        var index = GetDocumentIndex(normalizedPath, out var ambient);
        return ResolveBuiltinDefinition(normalizedPath, text, position, index, ambient) ??
            ResolveStructuralTypeDefinition(index, normalizedPath, position) ??
            ResolveAmbientDefinition(index, normalizedPath, position, ambient.Index) ??
            AuroraDefinitionResolver.Resolve(index, normalizedPath, position, ambient.Index);
    }

    public IReadOnlyList<BuiltinDocument> GetBuiltinDocuments()
    {
        return _builtinDocuments.GetDocuments();
    }

    public BuiltinDocument? GetBuiltinDocument(string uri)
    {
        return _builtinDocuments.TryGetDocument(uri, out var document)
            ? document
            : null;
    }

    internal IReadOnlyList<ReferenceLocation> GetDocumentHighlights(string path, TextPosition position)
    {
        if (!TryGetWorkspaceText(path, out var normalized, out _))
            return Array.Empty<ReferenceLocation>();

        // Cursor movement must never trigger a reference scan of the entire workspace.
        var index = GetDocumentIndex(normalized, out _);
        return AuroraReferenceResolver.Resolve(index, normalized, position, includeDeclaration: true, documentOnly: true);
    }

    public IReadOnlyList<ReferenceLocation> GetReferences(
        string sourceName,
        string sourceText,
        TextPosition position,
        bool includeDeclaration,
        IEnumerable<AuroraWorkspaceDocument>? workspaceDocuments = null)
    {
        var snapshot = CreateWorkspaceSnapshot(sourceName, sourceText, workspaceDocuments, out var normalizedSource);
        var index = AuroraWorkspaceIndex.Build(_parseService, snapshot, normalizedSource);
        return AuroraReferenceResolver.Resolve(index, normalizedSource, position, includeDeclaration);
    }

    public IReadOnlyList<ReferenceLocation> GetReferences(string path, TextPosition position, bool includeDeclaration)
    {
        if (!TryGetWorkspaceText(path, out var normalizedPath, out _))
        {
            return Array.Empty<ReferenceLocation>();
        }

        var index = GetWorkspaceIndex(normalizedPath);
        return AuroraReferenceResolver.Resolve(index, normalizedPath, position, includeDeclaration);
    }

    public RenameResult Rename(
        string sourceName,
        string sourceText,
        TextPosition position,
        string newName,
        IEnumerable<AuroraWorkspaceDocument>? workspaceDocuments = null)
    {
        var snapshot = CreateWorkspaceSnapshot(sourceName, sourceText, workspaceDocuments, out var normalizedSource);
        var index = AuroraWorkspaceIndex.Build(_parseService, snapshot, normalizedSource);
        return AuroraRenameResolver.Rename(index, normalizedSource, position, newName);
    }

    public RenameResult Rename(string path, TextPosition position, string newName)
    {
        if (!TryGetWorkspaceText(path, out var normalizedPath, out _))
        {
            return RenameResult.Fail("Document is not open in the workspace.");
        }

        var index = GetWorkspaceIndex(normalizedPath);
        return AuroraRenameResolver.Rename(index, normalizedPath, position, newName);
    }

    public SemanticTokensResult GetSemanticTokens(string sourceName, string sourceText, string? baseDirectory = null)
    {
        return SemanticTokenScanner.Scan(sourceName, sourceText, baseDirectory, _builtins);
    }

    public SemanticTokensResult GetSemanticTokens(string path)
    {
        if (!TryGetWorkspaceText(path, out var normalizedPath, out var text))
        {
            return new SemanticTokensResult(Array.Empty<SemanticToken>());
        }

        GlobalDeclarationIndex globalIndex;
        lock (_indexLock)
        {
            globalIndex = GetAmbientCatalog(CreateIndexSnapshot(), normalizedPath).Index;
        }

        var externalSymbols = SemanticExternalSymbols.FromGlobalDeclarationIndex(globalIndex);
        return SemanticTokenScanner.Scan(normalizedPath, text, _workspace.BaseDirectory, _builtins, externalSymbols);
    }

    public FormattingResult FormatDocument(string sourceName, string sourceText, FormattingOptions options)
    {
        return AuroraDocumentFormatter.Format(sourceName, sourceText, options);
    }

    public FormattingResult FormatDocument(string path, FormattingOptions options)
    {
        if (!TryGetWorkspaceText(path, out var normalizedPath, out var text))
        {
            return FormattingResult.Empty;
        }

        GlobalDeclarationIndex? globals = null;
        if (text.Contains("tdoc", StringComparison.Ordinal))
            lock (_indexLock) globals = GetAmbientCatalog(CreateIndexSnapshot(), normalizedPath).Index;
        return AuroraDocumentFormatter.Format(normalizedPath, text, options, globals);
    }

    private bool TryGetUserSymbolHover(
        AuroraWorkspaceIndex index,
        string normalizedSource,
        ExpressionTypeResolver expressionTypes,
        TextPosition position,
        AstQueryContext context,
        out HoverResult hover)
    {
        hover = null!;
        if (expressionTypes.GetParameter(context) is { Parent: FunctionDeclaration { Parent: LambdaExpression } } parameter)
        {
            var range = TextRange.FromSourceSpan((context.Name?.Identifier ?? parameter.Name).Range);
            expressionTypes.TryResolveLambdaParameterType(parameter, out var type, out _, out _);
            hover = ScriptDocumentationQuery.CreateParameterHover(parameter, range, type);
            return true;
        }

        var definition =
            ResolveStructuralTypeDefinition(index, normalizedSource, position) ??
            AuroraDefinitionResolver.Resolve(index, normalizedSource, position);
        if (definition == null || BuiltinDefinitionDocuments.IsBuiltinUri(definition.Path))
        {
            return false;
        }

        var hoverRange = GetHoverRange(context, position);
        var normalizedDefinitionPath = AuroraWorkspaceIndex.NormalizePath(definition.Path);
        var targetModule = index.TryGetModule(normalizedDefinitionPath);
        if (targetModule != null)
        {
            var targetTypes = expressionTypes.ForModule(targetModule.Module, targetModule.Path);
            return new ScriptDocumentationQuery(targetTypes, DocumentationLocale).TryGetHoverAtDefinition(
                targetModule.Module,
                targetModule.Path,
                targetModule.Text,
                definition.Range,
                hoverRange,
                out hover);
        }

        if (!TryGetWorkspaceText(definition.Path, out normalizedDefinitionPath, out var definitionText))
        {
            return false;
        }

        var parseResult = _parseService.ParseText(normalizedDefinitionPath, definitionText, _workspace.BaseDirectory, _workspace.CreateSnapshot());
        if (parseResult.Module == null)
        {
            return false;
        }

        var resolvedTypes = expressionTypes.ForModule(parseResult.Module, normalizedDefinitionPath);
        return new ScriptDocumentationQuery(resolvedTypes, DocumentationLocale).TryGetHoverAtDefinition(
            parseResult.Module,
            normalizedDefinitionPath,
            definitionText,
            definition.Range,
            hoverRange,
            out hover);
    }

    private static TextRange GetHoverRange(
        AstQueryContext context,
        TextPosition position)
    {
        if (context.PropertyAccess != null &&
            context.IsOnPropertyName &&
            context.PropertyAccess.Property is NameExpression propertyName)
        {
            return TextRange.FromSourceSpan(propertyName.Identifier.Range);
        }

        if (context.PropertyAccess != null &&
            context.IsOnPropertyOwner &&
            context.PropertyAccess.Object is NameExpression ownerName)
        {
            return TextRange.FromSourceSpan(ownerName.Identifier.Range);
        }

        if (context.Name != null)
        {
            return TextRange.FromSourceSpan(context.Name.Identifier.Range);
        }

        if (context.TypeReference != null)
        {
            return TextRange.FromSourceSpan(
                context.TypeQualifier?.Range.Contains(position) == true
                    ? context.TypeQualifier.Range
                    : context.TypeReference.Range);
        }

        return default;
    }

    private static CompletionResult MergeCompletions(CompletionResult? script, CompletionResult builtins,
        ReadOnlySpan<CompletionItem> keywords)
    {
        var capacity = (script?.Items.Count ?? 0) + builtins.Items.Count + keywords.Length;
        var items = new List<CompletionItem>(capacity);
        var seen = new HashSet<string>(capacity, StringComparer.Ordinal);
        void Add(IReadOnlyList<CompletionItem> source)
        {
            for (var i = 0; i < source.Count; i++)
                if (seen.Add(source[i].Label)) items.Add(source[i]);
        }
        if (script != null) Add(script.Items);
        Add(builtins.Items);
        foreach (var item in keywords)
            if (seen.Add(item.Label)) items.Add(item);
        return new CompletionResult(items);
    }

    private static string GetCompletionSourceText(string sourceText, TextPosition position)
    {
        var offset = TextPositionMapper.ToOffset(sourceText, position);
        if (offset < 0 || offset > sourceText.Length)
        {
            return sourceText;
        }

        var previous = PreviousNonWhitespace(sourceText, offset);
        if (previous >= 0 && sourceText[previous] == '=')
            return sourceText.Insert(offset, "null;");
        if (previous >= 0 && sourceText[previous] == '.')
        {
            // Complete the member expression without terminating an enclosing call or initializer.
            var next = offset;
            while (next < sourceText.Length && char.IsWhiteSpace(sourceText[next]))
            {
                next++;
            }
            var needsTerminator = next == sourceText.Length || sourceText[next] == '}' ||
                (next > offset && (char.IsLetter(sourceText[next]) || sourceText[next] is '_' or '$'));
            return sourceText.Insert(offset, needsTerminator ? "__completion__;" : "__completion__");
        }

        if (previous >= 0 &&
            sourceText[previous] != ';' &&
            sourceText[previous] != '{' &&
            sourceText[previous] != '}')
        {
            return sourceText.Insert(offset, ";");
        }

        return sourceText;
    }

    private static int PreviousNonWhitespace(string text, int offset)
    {
        for (var i = Math.Min(offset, text.Length) - 1; i >= 0; i--)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static AuroraWorkspaceSnapshot CreateWorkspaceSnapshot(
        string sourceName,
        string sourceText,
        IEnumerable<AuroraWorkspaceDocument>? workspaceDocuments,
        out string normalizedSource,
        string? baseDirectory = null)
    {
        var documents = new List<AuroraWorkspaceDocument>();
        normalizedSource = string.IsNullOrWhiteSpace(baseDirectory)
            ? AuroraWorkspaceIndex.NormalizePath(sourceName)
            : AuroraWorkspaceSnapshot.NormalizePath(sourceName, baseDirectory);
        documents.Add(new AuroraWorkspaceDocument(normalizedSource, sourceText));
        if (workspaceDocuments != null)
        {
            foreach (var document in workspaceDocuments)
            {
                if (document == null)
                {
                    continue;
                }

                var normalized = AuroraWorkspaceIndex.NormalizePath(document.Path);
                if (string.Equals(normalized, normalizedSource, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    continue;
                }

                documents.Add(new AuroraWorkspaceDocument(normalized, document.Text));
            }
        }

        return new AuroraWorkspaceSnapshot(documents);
    }

    private bool TryGetWorkspaceText(string path, out string normalizedPath, out string text)
    {
        normalizedPath = ScriptPath.GetFullPath(_workspace.BaseDirectory, path);
        if (_workspace.TryGetDocument(normalizedPath, out var document))
        {
            text = document.Text;
            return true;
        }

        if (File.Exists(normalizedPath))
        {
            text = File.ReadAllText(normalizedPath);
            return true;
        }

        text = string.Empty;
        return false;
    }

    private AuroraWorkspaceIndex GetDocumentIndex(string path, out AmbientContractCatalog ambient)
    {
        lock (_indexLock)
        {
            var snapshot = CreateIndexSnapshot();
            ambient = GetAmbientCatalog(snapshot, path);
            return AuroraWorkspaceIndex.ForDocument(_parseService, snapshot, path, _workspaceIndexCache, ambient.Index);
        }
    }

    private AuroraWorkspaceIndex GetWorkspaceIndex(string rootPath)
    {
        lock (_indexLock)
        {
            var snapshot = CreateIndexSnapshot();
            return AuroraWorkspaceIndex.Build(_parseService, snapshot, rootPath, _workspaceIndexCache, GetAmbientCatalog(snapshot, rootPath).Index);
        }
    }

    private AuroraWorkspaceSnapshot CreateIndexSnapshot()
    {
        if (!_options.IndexWorkspaceFiles) return _workspace.CreateSnapshot();

        if (_diskChanged)
        {
            // Clear before reading so changes during a scan invalidate the next request.
            _diskChanged = false;
            _workspaceIndexCache.Clear();
            foreach (var doc in _workspace.Documents) doc.Diagnostics = null;
            _diskDocuments = null;
            _indexSnapshot = null;
        }
        if (_indexSnapshot?.Version == _workspace.Version) return _indexSnapshot;

        var files = _diskDocuments ?? ReadWorkspaceFiles();
        // Open buffers override disk files. Closing a buffer restores its disk version.
        var snapshot = new AuroraWorkspaceSnapshot(files.Concat(_workspace.Documents),
            _workspace.BaseDirectory, _workspace.Version);
        if (_watcher != null)
        {
            _diskDocuments = files;
            _indexSnapshot = snapshot;
        }
        return snapshot;
    }

    private List<AuroraWorkspaceDocument> ReadWorkspaceFiles()
    {
        var files = new List<AuroraWorkspaceDocument>();
        foreach (var path in EnumerateWorkspaceScriptFiles(_workspace.BaseDirectory))
        {
            try
            {
                files.Add(new AuroraWorkspaceDocument(path, File.ReadAllText(path)) { IsNormalized = true });
            }
            catch (Exception ex) when (IsFileReadFailure(ex))
            {
            }
        }
        return files;
    }

    private AmbientContractCatalog GetAmbientCatalog(AuroraWorkspaceSnapshot snapshot, string sourceName)
    {
        if (_ambientSnapshot == snapshot && _ambientRoot == null) return _ambientCatalog;
        // An explicitly opened document may be outside the workspace (e.g. a loose file).
        // Resolve its declarations relative to that document without leaking them into the project.
        var root = GlobalDeclarationScanner.IsProjectSource(snapshot.BaseDirectory, sourceName)
            ? snapshot.BaseDirectory : ScriptPath.GetDirectoryName(sourceName);
        if (_ambientSnapshot == snapshot && _ambientRoot == root) return _ambientCatalog;
        _ambientSnapshot = snapshot;
        _ambientRoot = root;
        var count = 0;
        var anyGlobals = false;
        var changed = false;
        foreach (var document in snapshot.Documents.Values)
        {
            if (!GlobalDeclarationScanner.IsGlobalFile(document.Text)) continue;
            anyGlobals = true;
            if (!GlobalDeclarationScanner.IsProjectSource(root, document.Path)) continue;
            count++;
            if (!_globalSources.TryGetValue(document.Path, out var previous) ||
                !string.Equals(previous, document.Text, StringComparison.Ordinal))
            {
                changed = true;
                break;
            }
        }
        if (!anyGlobals) _ambientRoot = null;
        if (!changed && count == _globalSources.Count) return _ambientCatalog;

        var builder = new GlobalDeclarationWorkspaceIndexBuilder(includeDocumentation: true);
        _globalSources.Clear();
        foreach (var document in snapshot.Documents.Values)
        {
            if (!GlobalDeclarationScanner.IsGlobalFile(document.Text) ||
                !GlobalDeclarationScanner.IsProjectSource(root, document.Path)) continue;
            builder.AddFile(document.Path, document.Text);
            _globalSources.Add(document.Path, document.Text);
        }
        foreach (var doc in _workspace.Documents) doc.Diagnostics = null;
        // A changed ambient type can change the parse of an unchanged TDoc member.
        _workspaceIndexCache.Clear();
        return _ambientCatalog = new AmbientContractCatalog(builder.ToIndex());
    }

    internal static GlobalDeclarationIndex BuildGlobalDeclarationIndex(AuroraWorkspaceSnapshot snapshot)
    {
        var builder = new GlobalDeclarationWorkspaceIndexBuilder(includeDocumentation: true);
        foreach (var document in snapshot.Documents.Values)
        {
            if (!GlobalDeclarationScanner.IsProjectSource(snapshot.BaseDirectory, document.Path))
            {
                continue;
            }

            builder.AddFile(document.Path, document.Text);
        }

        return builder.ToIndex();
    }

    private IReadOnlyList<LanguageDiagnostic> AppendGlobalDiagnostics(
        IReadOnlyList<LanguageDiagnostic> diagnostics,
        string? baseDirectory,
        string sourceName,
        string sourceText,
        IEnumerable<AuroraWorkspaceDocument>? workspaceDocuments)
    {
        var snapshot = CreateWorkspaceSnapshot(sourceName, sourceText, workspaceDocuments, out _, baseDirectory);
        return AppendGlobalDiagnostics(diagnostics, BuildGlobalDeclarationIndex(snapshot));
    }

    private static IReadOnlyList<LanguageDiagnostic> AppendGlobalDiagnostics(
        IReadOnlyList<LanguageDiagnostic> diagnostics,
        GlobalDeclarationIndex globalIndex)
    {
        return AppendGlobalDiagnostics(diagnostics, globalIndex, pathFilter: null);
    }

    private static IReadOnlyList<LanguageDiagnostic> AppendGlobalDiagnostics(
        IReadOnlyList<LanguageDiagnostic> diagnostics,
        GlobalDeclarationIndex globalIndex,
        string? pathFilter)
    {
        if (globalIndex.Diagnostics.Count == 0)
        {
            return diagnostics;
        }

        var result = new List<LanguageDiagnostic>(diagnostics.Count + globalIndex.Diagnostics.Count);
        result.AddRange(diagnostics);
        for (var i = 0; i < globalIndex.Diagnostics.Count; i++)
        {
            var diagnostic = globalIndex.Diagnostics[i];
            if (!string.IsNullOrEmpty(pathFilter) &&
                !string.Equals(
                    AuroraWorkspaceIndex.NormalizePath(diagnostic.FileName),
                    AuroraWorkspaceIndex.NormalizePath(pathFilter),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                continue;
            }

            result.Add(new LanguageDiagnostic(
                "AURORA-GLOBAL",
                diagnostic.Message,
                TextRange.FromSourceSpan(diagnostic.Location),
                LanguageDiagnosticSeverity.Error));
        }

        return result.Count == diagnostics.Count ? diagnostics : result;
    }

    private AuroraWorkspaceSnapshot CreateCompletionSnapshot(string rootPath, string sourceText)
    {
        var workspaceSnapshot = _workspace.CreateSnapshot();
        var documents = new List<AuroraWorkspaceDocument>();
        var normalizedRoot = AuroraWorkspaceIndex.NormalizePath(rootPath);
        var foundRoot = false;
        foreach (var document in workspaceSnapshot.Documents.Values)
        {
            if (string.Equals(document.Path, normalizedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                documents.Add(new AuroraWorkspaceDocument(document.Path, sourceText, document.Version));
                foundRoot = true;
            }
            else
            {
                documents.Add(document);
            }
        }

        if (!foundRoot)
        {
            documents.Add(new AuroraWorkspaceDocument(normalizedRoot, sourceText));
        }

        return new AuroraWorkspaceSnapshot(documents, _workspace.BaseDirectory, workspaceSnapshot.Version);
    }

    private IEnumerable<string> EnumerateWorkspaceScriptFiles(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory) ||
            !Directory.Exists(baseDirectory))
        {
            yield break;
        }

        var count = 0;
        var pending = new Queue<string>();
        pending.Enqueue(baseDirectory);
        while (pending.Count != 0)
        {
            var directory = pending.Dequeue();
            IEnumerable<string> childDirectories;
            try
            {
                childDirectories = Directory.EnumerateDirectories(directory).ToArray();
            }
            catch (Exception ex) when (IsFileReadFailure(ex))
            {
                continue;
            }

            foreach (var child in childDirectories)
            {
                if (!ShouldSkipWorkspaceDirectory(child))
                {
                    pending.Enqueue(child);
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory, "*" + _options.Extension, SearchOption.TopDirectoryOnly).ToArray();
            }
            catch (Exception ex) when (IsFileReadFailure(ex))
            {
                continue;
            }

            foreach (var file in files)
            {
                if (++count > _options.MaxWorkspaceIndexFiles)
                {
                    yield break;
                }

                yield return ScriptPath.NormalizeFullPath(file);
            }
        }
    }

    private static bool ShouldSkipWorkspaceDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, ".vs", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFileReadFailure(Exception exception)
    {
        return exception is IOException
            or UnauthorizedAccessException
            or DirectoryNotFoundException
            or FileNotFoundException
            or PathTooLongException
            or NotSupportedException;
    }

    private static bool TryGetStructuralTypeHover(
        ModuleDeclaration module,
        AstQueryContext context,
        AuroraWorkspaceIndex? index,
        string? sourceName,
        out HoverResult hover)
    {
        hover = null!;
        if (context.TypeReference == null ||
            !TryResolveStructuralType(
                module,
                context,
                index,
                sourceName,
                out var declaration))
        {
            return false;
        }

        hover = AuroraShapeQuery.CreateTypeHover(declaration, TextRange.FromSourceSpan(context.TypeReference.Range),
            AuroraShapeQuery.DocumentationLines(index, declaration, sourceName));
        return true;
    }

    private static bool TryResolveStructuralType(
        ModuleDeclaration module,
        AstQueryContext context,
        AuroraWorkspaceIndex? index,
        string? sourceName,
        out TypeDeclaration declaration)
    {
        declaration = null!;
        if (context.TypeReference == null)
        {
            return false;
        }
        if (context.TypeQualifier == null)
        {
            return module.TryGetType(
                context.TypeReference.Value,
                out declaration);
        }
        if (index == null || string.IsNullOrEmpty(sourceName))
        {
            return false;
        }

        var indexedModule = index.TryGetModule(sourceName);
        if (indexedModule == null ||
            !indexedModule.ImportsByAlias.TryGetValue(
                context.TypeQualifier.Value,
                out var import))
        {
            return false;
        }
        var target = index.TryGetModule(import.TargetPath);
        if (target == null ||
            !target.Exports.TryGetValue(
                context.TypeReference.Value,
                out var symbol) ||
            symbol.Kind != AuroraSymbolKind.Type)
        {
            return false;
        }
        return target.Module.TryGetType(symbol.Name, out declaration);
    }

    private static DefinitionLocation? ResolveStructuralTypeDefinition(
        AuroraWorkspaceIndex index,
        string sourceName,
        TextPosition position)
    {
        var module = index.TryGetModule(sourceName);
        if (module == null)
        {
            return null;
        }
        var context = AstQuery.Find(module.Module, position);
        if (context?.TypeReference == null)
        {
            return null;
        }

        if (context.TypeQualifier?.Range.Contains(position) == true &&
            module.ImportsByAlias.TryGetValue(context.TypeQualifier.Value, out var import))
            return new DefinitionLocation(module.Path, import.AliasRange);

        var type = AuroraReferenceResolver.ResolveType(index, module, context.TypeReference, context.TypeQualifier);
        return type == null ? null : new DefinitionLocation(type.FilePath, type.NameRange);
    }

    private DefinitionLocation? ResolveAmbientDefinition(
        AuroraWorkspaceIndex index,
        string sourceName,
        TextPosition position,
        GlobalDeclarationIndex globalIndex)
    {
        var module = index.TryGetModule(sourceName);
        if (module == null)
        {
            return null;
        }

        var context = AstQuery.Find(module.Module, position);
        if (context == null)
        {
            return null;
        }

        if (context.TypeReference != null &&
            context.TypeQualifier == null &&
            globalIndex.TryGet(context.TypeReference.Value, out var typeDeclaration))
        {
            return new DefinitionLocation(
                typeDeclaration.FilePath,
                TextRange.FromSourceSpan(typeDeclaration.NameRange));
        }

        var ambient = new AmbientContractCatalog(globalIndex);
        return AmbientDeclarationQuery.TryGetDefinition(
            ambient,
            module,
            context,
            position,
            out var definition,
            index,
            _builtins)
            ? definition
            : null;
    }

    private DefinitionLocation? ResolveBuiltinDefinition(
        string sourceName,
        string sourceText,
        TextPosition position,
        AuroraWorkspaceIndex definitionIndex,
        AmbientContractCatalog definitionAmbient)
    {
        var indexed = definitionIndex.TryGetModule(sourceName);
        if (indexed == null)
        {
            return LightweightBuiltinDefinitionQuery.TryResolve(_builtinDocuments, sourceText, position, out var fallbackLocation)
                ? fallbackLocation
                : null;
        }

        var context = AstQuery.Find(indexed.Module, position);
        if (context == null)
        {
            return LightweightBuiltinDefinitionQuery.TryResolve(_builtinDocuments, sourceText, position, out var fallbackLocation)
                ? fallbackLocation
                : null;
        }

        if (context.Expression is MapKeyValueExpression)
        {
            return null;
        }

        if (context.TypeReference != null &&
            _builtinDocuments.TryGetTypeLocation(context.TypeReference.Value, out var typeLocation))
        {
            return typeLocation;
        }

        if (context.PropertyAccess != null &&
            context.PropertyAccess.Object is NameExpression moduleOwner &&
            BuiltinModuleQuery.TryResolve(
                _builtins,
                indexed.Module,
                moduleOwner.Identifier.Value,
                out var builtinModule))
        {
            if (context.IsOnPropertyOwner &&
                moduleOwner.Identifier.Range.Contains(position) &&
                _builtinDocuments.TryGetModuleLocation(builtinModule.ModulePath, out var moduleLocation))
            {
                return moduleLocation;
            }

            if (context.IsOnPropertyName &&
                context.PropertyAccess.Property is NameExpression moduleMember &&
                _builtinDocuments.TryGetModuleMemberLocation(
                    builtinModule.ModulePath,
                    moduleMember.Identifier.Value,
                    out var moduleMemberLocation))
            {
                return moduleMemberLocation;
            }
        }

        var localIndex = AuroraLocalSymbolIndex.Build(indexed);
        var expressionTypes = new ExpressionTypeResolver(
            indexed.Module,
            _builtins,
            definitionAmbient,
            definitionIndex,
            sourceName);
        if (context.PropertyAccess != null &&
            context.IsOnPropertyName &&
            context.PropertyAccess.Property is NameExpression instanceProperty &&
            expressionTypes.TryResolveBuiltinPrototype(
                context.PropertyAccess.Object,
                out var prototypeName) &&
            _builtins.TryGetPrototypeMember(
                prototypeName,
                instanceProperty.Identifier.Value,
                out _) &&
            _builtinDocuments.TryGetMemberLocation(
                prototypeName,
                instanceProperty.Identifier.Value,
                out var prototypeLocation))
        {
            return prototypeLocation;
        }

        if (context.PropertyAccess != null &&
            context.IsOnPropertyOwner &&
            context.PropertyAccess.Object is NameExpression propertyOwner &&
            propertyOwner.Identifier.Range.Contains(position) &&
            !IsScriptDefinedName(indexed.Module, localIndex, propertyOwner) &&
            _builtinDocuments.TryGetGlobalLocation(propertyOwner.Identifier.Value, out var ownerLocation))
        {
            return ownerLocation;
        }

        if (context.PropertyAccess != null &&
            context.IsOnPropertyName &&
            context.PropertyAccess.Object is NameExpression owner &&
            context.PropertyAccess.Property is NameExpression property &&
            !IsScriptDefinedName(indexed.Module, localIndex, owner) &&
            _builtinDocuments.TryGetMemberLocation(owner.Identifier.Value, property.Identifier.Value, out var memberLocation))
        {
            return memberLocation;
        }

        if (context.Name != null &&
            !IsScriptDefinedName(indexed.Module, localIndex, context.Name) &&
            _builtinDocuments.TryGetGlobalLocation(context.Name.Identifier.Value, out var globalLocation))
        {
            return globalLocation;
        }

        if (ShouldSuppressLightweightBuiltinFallback(indexed.Module, localIndex, context))
        {
            return null;
        }

        return LightweightBuiltinDefinitionQuery.TryResolve(_builtinDocuments, sourceText, position, out var lightweightLocation)
            ? lightweightLocation
            : null;
    }

    private static bool ShouldSuppressLightweightBuiltinFallback(
        Compiler.Ast.ModuleDeclaration module,
        AuroraLocalSymbolIndex localIndex,
        AstQueryContext context)
    {
        if (context.PropertyAccess != null &&
            (context.IsOnPropertyOwner || context.IsOnPropertyName) &&
            context.PropertyAccess.Object is NameExpression owner &&
            IsScriptDefinedName(module, localIndex, owner))
        {
            return true;
        }

        return context.Name != null && IsScriptDefinedName(module, localIndex, context.Name);
    }

    private static bool IsScriptDefinedName(
        Compiler.Ast.ModuleDeclaration module,
        AuroraLocalSymbolIndex localIndex,
        NameExpression name)
    {
        if (localIndex.IsLocalReference(name))
        {
            return true;
        }

        var value = name.Identifier.Value;
        if (module.Imports != null)
        {
            for (var i = 0; i < module.Imports.Count; i++)
            {
                var importName = module.Imports[i].Name?.Value;
                if (!string.IsNullOrEmpty(importName) &&
                    string.Equals(importName, value, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        for (var i = 0; i < module.Statements.Count; i++)
        {
            switch (module.Statements[i])
            {
                case VariableDeclaration variable when variable.Name != null &&
                    string.Equals(variable.Name.Value, value, StringComparison.Ordinal):
                    return true;
                case Compiler.Ast.EnumDeclaration enumDeclaration when enumDeclaration.Identifier != null &&
                    string.Equals(enumDeclaration.Identifier.Value, value, StringComparison.Ordinal):
                    return true;
            }
        }

        for (var i = 0; i < module.Functions.Count; i++)
        {
            var functionName = module.Functions[i].Name?.Value;
            if (!string.IsNullOrEmpty(functionName) &&
                string.Equals(functionName, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
