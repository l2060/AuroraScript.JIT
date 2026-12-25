using AuroraScript.LanguageServer.Protocol;
using AuroraScript.LanguageServices;
using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AuroraScript.LanguageServer;

public sealed class AuroraLanguageServer : IDisposable
{
    private readonly AuroraLanguageService _languageService;
    internal bool VisualStudio { get; init; }

    public AuroraLanguageServer(AuroraLanguageService languageService)
    {
        _languageService = languageService ?? throw new ArgumentNullException(nameof(languageService));
    }

    public Task<LspResult> HandleAsync(JsonObject message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var method = message.TryGetPropertyValue("method", out var methodNode)
            ? methodNode?.GetValue<string>()
            : null;
        var id = message.TryGetPropertyValue("id", out var idNode) ? idNode?.DeepClone() : null;
        var parameters = message.TryGetPropertyValue("params", out var paramsNode) && paramsNode is JsonObject paramsObject
            ? paramsObject
            : new JsonObject();

        if (string.IsNullOrEmpty(method))
        {
            return Task.FromResult(LspResult.Empty);
        }

        var result = id == null
            ? HandleNotification(method, parameters)
            : HandleRequest(id, method, parameters);
        return Task.FromResult(result);
    }

    private LspResult HandleRequest(JsonNode id, string method, JsonObject parameters)
    {
        switch (method)
        {
            case "initialize":
                ConfigureWorkspace(parameters);
                return Respond(id, InitializeResult());
            case "shutdown":
                return Respond(id, null);
            case "textDocument/hover":
                return Respond(id, HandleHover(parameters));
            case "textDocument/completion":
                return Respond(id, HandleCompletion(parameters));
            case "textDocument/signatureHelp":
                return Respond(id, HandleSignatureHelp(parameters));
            case "textDocument/definition":
                return Respond(id, HandleDefinition(parameters));
            case "textDocument/documentHighlight":
                return Respond(id, HandleDocumentHighlights(parameters));
            case "textDocument/references":
                return Respond(id, HandleReferences(parameters));
            case "textDocument/rename":
                return Respond(id, HandleRename(parameters));
            case "textDocument/codeAction":
                return Respond(id, HandleCodeActions(parameters));
            case "textDocument/formatting":
                return Respond(id, HandleFormatting(parameters));
            case "textDocument/semanticTokens/full":
                return Respond(id, HandleSemanticTokens(parameters));
            case "aurora/builtinDocument":
                return Respond(id, HandleBuiltinDocument(parameters));
            case "aurora/builtinDocuments":
                return Respond(id, HandleBuiltinDocuments());
            default:
                return Respond(id, null);
        }
    }

    private LspResult HandleNotification(string method, JsonObject parameters)
    {
        switch (method)
        {
            case "initialized":
                return LspResult.Empty;
            case "exit":
                return new LspResult(null, Array.Empty<LspNotification>(), shutdown: true);
            case "textDocument/didOpen":
                return HandleDidOpen(parameters);
            case "textDocument/didChange":
                return HandleDidChange(parameters);
            case "textDocument/didClose":
                return HandleDidClose(parameters);
            default:
                return LspResult.Empty;
        }
    }

    private LspResult HandleDidOpen(JsonObject parameters)
    {
        var textDocument = parameters["textDocument"]!.AsObject();
        var uri = textDocument["uri"]!.GetValue<string>();
        var text = textDocument["text"]!.GetValue<string>();
        var path = SourceName(uri);
        if (VisualStudio && VisualStudioBuiltins.IsCachePath(path)) return LspResult.Empty;
        _languageService.OpenOrUpdateDocument(path, text);
        return PublishWorkspaceDiagnostics();
    }

    private LspResult HandleDidChange(JsonObject parameters)
    {
        var textDocument = parameters["textDocument"]!.AsObject();
        var uri = textDocument["uri"]!.GetValue<string>();
        var changes = parameters["contentChanges"]!.AsArray();
        if (changes.Count == 0 || changes[changes.Count - 1] is not JsonObject lastChange)
        {
            return LspResult.Empty;
        }

        var text = lastChange["text"]!.GetValue<string>();
        var path = SourceName(uri);
        if (VisualStudio && VisualStudioBuiltins.IsCachePath(path)) return LspResult.Empty;
        _languageService.OpenOrUpdateDocument(path, text);
        return PublishWorkspaceDiagnostics();
    }

    private LspResult HandleDidClose(JsonObject parameters)
    {
        var textDocument = parameters["textDocument"]!.AsObject();
        var uri = textDocument["uri"]!.GetValue<string>();
        var path = SourceName(uri);
        if (VisualStudio && VisualStudioBuiltins.IsCachePath(path)) return LspResult.Empty;
        _languageService.CloseDocument(path);
        return PublishWorkspaceDiagnostics(uri);
    }

    private JsonNode? HandleHover(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var hover = _languageService.GetHover(SourceName(uri), LspMapper.ReadPosition(parameters));
        return hover == null ? null : LspMapper.Hover(hover);
    }

    private JsonNode HandleCompletion(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var result = _languageService.GetCompletions(SourceName(uri), LspMapper.ReadPosition(parameters));
        return LspMapper.CompletionItems(result);
    }

    private JsonNode? HandleSignatureHelp(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var result = _languageService.GetSignatureHelp(SourceName(uri), LspMapper.ReadPosition(parameters));
        return result == null ? null : LspMapper.SignatureHelp(result);
    }

    private JsonNode? HandleDefinition(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var path = SourceName(uri);
        if (VisualStudio && VisualStudioBuiltins.IsCachePath(path))
            path = VisualStudioBuiltins.VirtualUri(path);

        var definition = _languageService.GetDefinition(path, LspMapper.ReadPosition(parameters));
        if (definition == null) return null;
        if (VisualStudio && _languageService.GetBuiltinDocument(definition.Path) is { } document)
        {
            try
            {
                definition = VisualStudioBuiltins.LocalDefinition(document, definition.Range);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Cannot open built-in declaration {document.Uri}. {ex.Message}");
                return null;
            }
        }
        return LspMapper.Location(definition);
    }

    private JsonArray HandleDocumentHighlights(JsonObject parameters)
    {
        var path = SourceName(LspMapper.ReadTextDocumentUri(parameters));
        var locations = _languageService.GetDocumentHighlights(path, LspMapper.ReadPosition(parameters));
        var highlights = new JsonArray();
        foreach (var location in locations)
            highlights.Add(new JsonObject { ["range"] = LspMapper.Range(location.Range) });
        return highlights;
    }

    private JsonNode HandleReferences(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var includeDeclaration = true;
        if (parameters.TryGetPropertyValue("context", out var contextNode) &&
            contextNode is JsonObject context &&
            context.TryGetPropertyValue("includeDeclaration", out var includeNode) &&
            includeNode != null)
        {
            includeDeclaration = includeNode.GetValue<bool>();
        }

        var references = _languageService.GetReferences(SourceName(uri), LspMapper.ReadPosition(parameters), includeDeclaration);
        return LspMapper.Locations(references);
    }

    private JsonNode HandleRename(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var newName = parameters.TryGetPropertyValue("newName", out var newNameNode) && newNameNode != null
            ? newNameNode.GetValue<string>()
            : string.Empty;
        var result = _languageService.Rename(SourceName(uri), LspMapper.ReadPosition(parameters), newName);
        return LspMapper.WorkspaceEdit(result);
    }

    private JsonNode HandleSemanticTokens(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var result = _languageService.GetSemanticTokens(SourceName(uri));
        return LspMapper.SemanticTokens(result, omitNumbers: VisualStudio);
    }

    private JsonArray HandleCodeActions(JsonObject parameters)
    {
        var actions = new JsonArray();
        if (parameters["context"]?["only"] is JsonArray kinds &&
            !System.Linq.Enumerable.Any(kinds, kind => kind?.GetValue<string>() == "quickfix"))
            return actions;
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var range = parameters["range"]!.AsObject();
        var start = LspMapper.PositionValue(range["start"]!.AsObject());
        var end = LspMapper.PositionValue(range["end"]!.AsObject());
        // Recompute against the open buffer. A client can send stale diagnostics.
        foreach (var diagnostic in _languageService.GetDiagnostics(SourceName(uri)))
        {
            if (diagnostic.QuickFixes.Count == 0 || Before(end, diagnostic.Range.Start) ||
                Before(diagnostic.Range.End, start)) continue;
            foreach (var fix in diagnostic.QuickFixes)
            {
                actions.Add(new JsonObject
                {
                    ["title"] = fix.Title,
                    ["kind"] = "quickfix",
                    ["isPreferred"] = fix.IsPreferred,
                    ["diagnostics"] = new JsonArray(LspMapper.Diagnostic(diagnostic)),
                    ["edit"] = new JsonObject
                    {
                        ["changes"] = new JsonObject { [uri] = LspMapper.TextEdits(new[] { fix.Edit }) }
                    }
                });
            }
        }
        return actions;

        static bool Before(TextPosition a, TextPosition b) =>
            a.Line < b.Line || a.Line == b.Line && a.Character < b.Character;
    }

    private JsonNode HandleFormatting(JsonObject parameters)
    {
        var uri = LspMapper.ReadTextDocumentUri(parameters);
        var result = _languageService.FormatDocument(SourceName(uri), LspMapper.ReadFormattingOptions(parameters));
        return LspMapper.TextEdits(result.Edits);
    }

    private JsonNode? HandleBuiltinDocument(JsonObject parameters)
    {
        var uri = parameters.TryGetPropertyValue("uri", out var uriNode) && uriNode != null
            ? uriNode.GetValue<string>()
            : string.Empty;
        var document = _languageService.GetBuiltinDocument(uri);
        if (document == null)
        {
            return null;
        }

        return new JsonObject
        {
            ["uri"] = document.Uri,
            ["languageId"] = document.LanguageId,
            ["text"] = document.Text
        };
    }

    private JsonArray HandleBuiltinDocuments()
    {
        var documents = _languageService.GetBuiltinDocuments();
        var array = new JsonArray();
        for (var i = 0; i < documents.Count; i++)
        {
            var document = documents[i];
            array.Add(new JsonObject
            {
                ["uri"] = document.Uri,
                ["languageId"] = document.LanguageId,
                ["text"] = document.Text
            });
        }

        return array;
    }

    public void Dispose() => _languageService.Dispose();

    private void ConfigureWorkspace(JsonObject parameters)
    {
        if (parameters.TryGetPropertyValue("locale", out var localeNode) &&
            localeNode != null)
        {
            _languageService.SetDocumentationLocale(localeNode.GetValue<string>());
        }

        if (TryReadWorkspaceRoot(parameters, out var root))
        {
            _languageService.SetWorkspaceRoot(root);
        }

        _languageService.WarmWorkspaceIndex(watchFiles: VisualStudio);
    }

    private static bool TryReadWorkspaceRoot(JsonObject parameters, out string root)
    {
        root = string.Empty;
        if (parameters.TryGetPropertyValue("workspaceFolders", out var foldersNode) &&
            foldersNode is JsonArray folders &&
            folders.Count > 0)
        {
            for (var i = 0; i < folders.Count; i++)
            {
                if (folders[i] is JsonObject folder &&
                    folder.TryGetPropertyValue("uri", out var uriNode) &&
                    uriNode != null &&
                    TryGetSourceName(uriNode.GetValue<string>(), out root))
                {
                    return true;
                }
            }
        }

        if (parameters.TryGetPropertyValue("rootUri", out var rootUriNode) &&
            rootUriNode != null &&
            TryGetSourceName(rootUriNode.GetValue<string>(), out root))
        {
            return true;
        }

        if (parameters.TryGetPropertyValue("rootPath", out var rootPathNode) &&
            rootPathNode != null)
        {
            root = rootPathNode.GetValue<string>();
            return !string.IsNullOrWhiteSpace(root);
        }

        return false;
    }

    private static bool TryGetSourceName(string value, out string sourceName)
    {
        sourceName = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        sourceName = SourceName(value);
        return !string.IsNullOrWhiteSpace(sourceName);
    }

    private LspResult PublishWorkspaceDiagnostics(params string[] clearedUris)
    {
        var notifications = new List<LspNotification>();
        if (clearedUris != null)
        {
            for (var i = 0; i < clearedUris.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(clearedUris[i]))
                {
                    continue;
                }

                notifications.Add(new LspNotification("textDocument/publishDiagnostics", new JsonObject
                {
                    ["uri"] = clearedUris[i],
                    ["diagnostics"] = new JsonArray()
                }));
            }
        }

        foreach (var document in _languageService.Workspace.Documents)
        {
            if (!_languageService.NeedsDiagnostics(document)) continue;
            var diagnostics = _languageService.GetDiagnostics(document);
            notifications.Add(new LspNotification("textDocument/publishDiagnostics", new JsonObject
            {
                ["uri"] = UriFromSourceName(document.Path),
                ["diagnostics"] = LspMapper.Diagnostics(diagnostics)
            }));
        }

        return new LspResult(null, notifications, false);
    }

    private static LspResult Respond(JsonNode id, JsonNode? result)
    {
        return new LspResult(new LspResponse(id, result), Array.Empty<LspNotification>(), false);
    }

    private static JsonObject InitializeResult()
    {
        return new JsonObject
        {
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "AuroraScript Language Server",
                ["version"] = typeof(AuroraLanguageServer).Assembly.GetName().Version!.ToString(3)
            },
            ["capabilities"] = new JsonObject
            {
                ["textDocumentSync"] = 1,
                ["hoverProvider"] = true,
                ["completionProvider"] = new JsonObject
                {
                    ["resolveProvider"] = false,
                    ["triggerCharacters"] = new JsonArray(".")
                },
                ["signatureHelpProvider"] = new JsonObject
                {
                    ["triggerCharacters"] = new JsonArray("(", ",")
                },
                ["definitionProvider"] = true,
                ["documentHighlightProvider"] = true,
                ["referencesProvider"] = true,
                ["renameProvider"] = true,
                ["documentFormattingProvider"] = true,
                ["codeActionProvider"] = true,
                ["semanticTokensProvider"] = new JsonObject
                {
                    ["legend"] = LspMapper.SemanticTokenLegend(),
                    ["range"] = false,
                    ["full"] = true
                }
            }
        };
    }

    private static string SourceName(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            return parsed.LocalPath;
        }

        return uri;
    }

    private static string UriFromSourceName(string sourceName)
    {
        if (Path.IsPathRooted(sourceName))
        {
            return new Uri(sourceName).AbsoluteUri;
        }

        return sourceName;
    }

}
