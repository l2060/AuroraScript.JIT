namespace AuroraScript.Mcp;

internal sealed class DocumentCatalog
{
    private readonly Dictionary<string, Resource> _resources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Resource> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly JsonObject _manifest;
    private readonly Dictionary<string, JsonObject> _examples = new(StringComparer.Ordinal);
    private readonly Lazy<JsonObject> _topics;
    private readonly Lazy<JsonObject> _diagnostics;

    public DocumentCatalog()
    {
        Add("guide", "docs/ai-programming-guide.md", "aurora://docs/guide", "AI programming guide", "Task templates, API selection and acceptance checks.");
        Add("api", "docs/api-reference.md", "aurora://docs/api", "API lookup and verification", "Script built-ins, .NET host members and project declarations.");
        Add("ai", "docs/aurora-script-ai.md", "aurora://docs/ai", "AuroraScript AI reference", "Compact syntax and runtime reference.");
        Add("typed-patterns", "docs/typed-patterns.md", "aurora://docs/typed-patterns", "AuroraScript typed module patterns", "Choose dynamic boundaries, checked callbacks and native buffers. Includes a validation workflow and two runnable examples.");
        Add("script-best-practices", "docs/script-authoring-best-practices.md", "aurora://docs/script-best-practices", "AuroraScript script authoring best practices", "Recommended defaults for AI-generated AuroraScript modules, blocks, imports, data shapes, and validation.");
        Add("language", "docs/language-reference.md", "aurora://docs/language", "AuroraScript language reference", "Human-readable language reference.");
        Add("language-design", "docs/language-design.md", "aurora://docs/language-design", "AuroraScript language design principles", "Dynamic and typed bindings, assertion boundaries and optimization rules (Chinese).");
        Add("performance", "docs/performance-best-practices.md", "aurora://docs/performance", "AuroraScript performance best practices", "Performance guidance for compiler and runtime usage.");
        Add("host-integration", "docs/host-integration.md", "aurora://docs/host-integration", "AuroraScript host integration guide", "Host-side .NET API guide, including resolver, execution, CLR interop, native host exports, and advanced source loading patterns.");
        Add("hot-reload", "docs/hot-reload.md", "aurora://docs/hot-reload", "Hot reload and patch eligibility", "Classify the module, choose incremental or replacement source, preserve dynamic behavior and verify state in a live domain.");
        Add("xml", "docs/xml.md", "aurora://docs/xml", "XML, XmlDocument and XmlElement", "Parse, traverse, edit and serialize XML with namespaces, mixed content and host resource limits.");
        _byId.Add("XmlDocument", _byId["xml"]);
        _byId.Add("XmlElement", _byId["xml"]);
        Add("script-doc", "docs/script-doc.md", "aurora://docs/script-doc", "Document a C# NativeType with ScriptDoc", "Write a host NativeType, document each Export, register the type and verify native.global.as.");
        foreach (var alias in HostTopics) _byId.Add(alias, _byId["script-doc"]);
        Add("ebnf", "schema/aurora-script.ebnf", "aurora://schema/ebnf", "AuroraScript EBNF grammar", "Documentation grammar summary.");
        Add("features", "schema/language-features.json", "aurora://schema/features", "AuroraScript language features", "Structured feature index.");
        Add("runtime-api", "schema/runtime-api.json", "aurora://schema/runtime-api", "AuroraScript runtime API", "Structured runtime API metadata.");
        Add("host-api", "schema/host-api.json", "aurora://schema/host-api", "AuroraScript host API", "Structured host-side .NET API metadata.");
        Add("runtime-api-schema", "schema/runtime-api.schema.json", "aurora://schema/runtime-api-schema", "AuroraScript runtime API schema", "AuroraScript runtime API schema");
        Add("host-api-schema", "schema/host-api.schema.json", "aurora://schema/host-api-schema", "AuroraScript host API schema", "AuroraScript host API schema");
        Add("ast-schema", "schema/ast.schema.json", "aurora://schema/ast-schema", "AuroraScript AST schema", "AuroraScript AST schema");
        Add("diagnostics-schema", "schema/diagnostics.schema.json", "aurora://schema/diagnostics-schema", "AuroraScript diagnostics schema", "AuroraScript diagnostics schema");
        Add("examples-schema", "schema/examples.schema.json", "aurora://schema/examples-schema", "AuroraScript examples schema", "AuroraScript examples schema");
        Add("examples", "examples/examples.manifest.json", "aurora://examples/manifest", "AuroraScript examples manifest", "Valid and invalid example metadata.");
        Add("llms", "llms.txt", "aurora://documents/llms", "AuroraScript LLM entrypoint", "AuroraScript LLM entrypoint");
        Add("readme", "README.md", "aurora://documents/readme", "AuroraScript language pack README", "AuroraScript language pack README");
        Add("guidance", "schema/guidance.json", "aurora://schema/guidance", "Programming topics", "Programming topics");
        Add("diagnostics", "schema/diagnostics.json", "aurora://schema/diagnostics", "Compiler diagnostics", "Compiler diagnostics");
        _manifest = Load("examples");
        foreach (var kind in new[] { "valid", "invalid" })
        foreach (var entry in _manifest[kind]!.AsArray())
        {
            var path = entry!["path"]!.GetValue<string>();
            if (kind == "valid") _examples.Add(path, entry.AsObject());
            Add(path, "examples/" + path, "aurora://examples/" + path, path, "AuroraScript " + kind + " example");
        }
        _topics = new(() => Load("guidance"));
        _diagnostics = new(() => Load("diagnostics"));
    }

    private void Add(string id, string path, string uri, string name, string description)
    {
        var item = new Resource(id, uri, name, description, GetMimeType(path), path);
        _resources.Add(uri, item);
        _byId.Add(id, item);
        _byId.Add(path, item);
    }

    public Resource Find(string id) =>
        _byId.TryGetValue(id, out var item) || _resources.TryGetValue(id, out item)
            ? item : throw new ArgumentException($"Unknown document '{id}'. See aurora_list_documents.");

    public JsonObject Load(string id) => JsonNode.Parse(Find(id).ReadText())!.AsObject();

    private static readonly string[] HostTopics = ["ScriptDoc", "NativeType", "Export"];

    public JsonArray Topics() => new(_topics.Value.Select(t => t.Key).Concat(HostTopics).Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());

    public JsonObject Guidance(string topic)
    {
        if (HostTopics.Contains(topic, StringComparer.OrdinalIgnoreCase)) topic = "script-doc";
        var topics = _topics.Value;
        if (topics[topic] is not JsonObject item)
            throw new ArgumentException("Choose a topic from " + string.Join(", ", topics.Select(t => t.Key).Concat(HostTopics)));
        var result = item.DeepClone().AsObject();
        result["topic"] = topic;
        if (item["language"]?.GetValue<string>() == "csharp")
        {
            result["source"] = Find(item["document"]!.GetValue<string>()).ReadText();
            return result;
        }
        var path = item["example"]!.GetValue<string>();
        var example = _examples[path];
        result["source"] = Find(path).ReadText();
        result["moduleName"] = example["moduleName"]!.GetValue<string>();
        result["methodName"] = example["entry"]!.GetValue<string>();
        result["arguments"] = example["arguments"]?.DeepClone() ?? new JsonArray();
        result["expected"] = example["expected"]?.DeepClone();
        if (example["sources"] is JsonObject sources) result["sources"] = sources.DeepClone();
        return result;
    }

    public JsonObject Explain(string code)
    {
        var item = _diagnostics.Value[code]?.DeepClone().AsObject() ?? new JsonObject
        {
            ["guidance"] = "Use the compiler message and source range to inspect the indicated expression.",
            ["document"] = "language"
        };
        item["code"] = code;
        return item;
    }

    public JsonObject ListResources()
    {
        var resources = new JsonArray();
        foreach (var resource in _resources.Values)
        {
            resources.Add(new JsonObject
            {
                ["uri"] = resource.Uri,
                ["name"] = resource.Name,
                ["description"] = resource.Description,
                ["mimeType"] = resource.MimeType
            });
        }

        return new JsonObject { ["resources"] = resources };
    }

    public JsonObject ReadResource(JsonObject? parameters)
    {
        var uri = parameters?["uri"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(uri) || !_resources.TryGetValue(uri, out var resource))
        {
            throw new InvalidOperationException($"Unknown resource: {uri}");
        }

        var text = resource.ReadText();
        return new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = resource.Uri,
                    ["mimeType"] = resource.MimeType,
                    ["text"] = text
                }
            }
        };
    }

    public JsonObject ListDocuments(JsonObject arguments)
    {
        var prefix = NormalizeResourcePath(arguments["prefix"]?.GetValue<string>() ?? string.Empty);
        var documents = new JsonArray();
        foreach (var resource in _resources.Values.OrderBy(resource => resource.RelativePath, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(prefix) && !resource.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            documents.Add(new JsonObject
            {
                ["id"] = resource.Id,
                ["uri"] = resource.Uri,
                ["path"] = resource.RelativePath,
                ["name"] = resource.Name,
                ["description"] = resource.Description,
                ["mimeType"] = resource.MimeType
            });
        }

        return new JsonObject { ["documents"] = documents };
    }

    public JsonObject ListExamples(JsonObject arguments)
    {
        var kind = arguments["kind"]?.GetValue<string>() ?? "all";
        var manifest = _manifest;
        var result = new JsonObject();
        if (StringComparer.OrdinalIgnoreCase.Equals(kind, "valid") || StringComparer.OrdinalIgnoreCase.Equals(kind, "all"))
        {
            result["valid"] = manifest["valid"]?.DeepClone() ?? new JsonArray();
        }

        if (StringComparer.OrdinalIgnoreCase.Equals(kind, "invalid") || StringComparer.OrdinalIgnoreCase.Equals(kind, "all"))
        {
            result["invalid"] = manifest["invalid"]?.DeepClone() ?? new JsonArray();
        }

        return result;
    }

    public Resource GetExample(JsonObject args)
    {
        var path = NormalizeResourcePath(ReadRequiredString(args, "path"));
        var item = Find(path);
        return item.RelativePath.StartsWith("examples/") && item.RelativePath.EndsWith(".as")
            ? item : throw new ArgumentException("Expected an example path.");
    }

    private static string GetMimeType(string relativePath)
    {
        var extension = Path.GetExtension(relativePath);
        return extension.ToLowerInvariant() switch
        {
            ".json" => "application/json",
            ".md" => "text/markdown",
            ".txt" => "text/plain",
            ".ebnf" => "text/plain",
            ".as" => "text/plain",
            _ => "text/plain"
        };
    }

    internal sealed record Resource(string Id, string Uri, string Name, string Description, string MimeType, string RelativePath)
    {
        public string ReadText()
        {
            var assembly = typeof(DocumentCatalog).Assembly;
            const string prefix = "AuroraScript.Mcp.Documents/";
            using var stream = assembly.GetManifestResourceStream(prefix + RelativePath)
                ?? assembly.GetManifestResourceStream(prefix + RelativePath.Replace('/', '\\'))
                ?? throw new FileNotFoundException(RelativePath);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
