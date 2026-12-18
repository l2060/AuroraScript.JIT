namespace AuroraScript.Mcp;

internal sealed partial class AuroraMcpServer
{
    private sealed record Tool(string Name, string Description, JsonObject Input, Func<JsonObject, Task<JsonObject>> Invoke);

    private JsonObject ListTools() => new()
    {
        ["tools"] = new JsonArray(_tools.Values.Select(t => new JsonObject
        {
            ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = t.Input.DeepClone()
        }).ToArray())
    };

    private Task<JsonObject> CallToolAsync(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? "";
        if (!_tools.TryGetValue(name, out var tool)) throw new ArgumentException($"Unknown tool '{name}'.");
        var args = parameters?["arguments"] as JsonObject ?? new JsonObject();
        foreach (var item in tool.Input["required"]!.AsArray())
            if (args[item!.ToString()] == null) throw new ArgumentException($"Missing {item}.");
        return tool.Invoke(args);
    }

    private IEnumerable<Tool> RegisterTools()
    {
        var api = new Lazy<ApiCatalog>(() => new ApiCatalog(_catalog));
        var hostTypes = new Lazy<JsonObject>(() => _catalog.Load("host-api")["types"]!.AsObject());
        static Task<JsonObject> Json(JsonObject item) => Task.FromResult(ToolJson(item));
        static Task<JsonObject> Text(DocumentCatalog.Resource item) => Task.FromResult(ToolResource(item));
        static JsonObject String(string description) => new() { ["type"] = "string", ["description"] = description };
        static JsonObject Input(JsonObject properties, params string[] required) => new()
        {
            ["type"] = "object", ["properties"] = properties, ["required"] = JsonSerializer.SerializeToNode(required)
        };
        static JsonObject Files() => new()
        {
            ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" },
            ["description"] = "Source files keyed by relative path, including imports and globals."
        };
        static JsonObject Source() => new()
        {
            ["source"] = String("AuroraScript source"),
            ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("module", "block") },
            ["sourceName"] = String("Entry filename"), ["sources"] = Files(),
            ["parameters"] = new JsonObject { ["type"] = "array", ["items"] = String("Block parameter name") }
        };
        static JsonObject Workspace() => new()
        {
            ["rootDirectory"] = String("Script directory"), ["extName"] = String("File extension, default .as"),
            ["sources"] = Files()
        };
        static JsonObject FileEntry()
        {
            var input = Workspace();
            input["entryPath"] = String("Entry path inside the script directory");
            return input;
        }
        static JsonObject NativeInput(JsonObject properties)
        {
            properties["sourcePath"] = String("Path to native.global.as or another @global() declaration file.");
            properties["source"] = String("Inline @global() source.");
            properties["rootDirectory"] = String("Script directory to scan for @global() files, including native.global.as.");
            var schema = Input(properties);
            schema["oneOf"] = new JsonArray(new[] { "source", "sourcePath", "rootDirectory" }
                .Select(k => new JsonObject { ["required"] = new JsonArray(k) }).ToArray());
            return schema;
        }
        static JsonObject Compile(JsonObject input)
        {
            input["packages"] = new JsonObject
            {
                ["type"] = "array", ["uniqueItems"] = true,
                ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("http", "fs") },
                ["description"] = "Optional host packages for static checks only. Match the target host configuration."
            };
            return input;
        }
        static JsonObject Invocation(JsonObject input)
        {
            input["moduleName"] = String("Explicit module name, default TEST for in-memory sources");
            input["methodName"] = String("Exported entry, default run");
            input["arguments"] = new JsonObject { ["type"] = "array", ["description"] = "JSON objects arrive as dynamic data." };
            return input;
        }
        static JsonObject Run(JsonObject input)
        {
            Invocation(input);
            input["timeoutMs"] = new JsonObject { ["type"] = "integer", ["minimum"] = 100, ["maximum"] = 30000, ["default"] = 5000 };
            return input;
        }

        yield return new("aurora_get_document", "Read a task template (guide), reference or schema by ID, URI or path.",
            Input(new() { ["id"] = String("ID, URI or path from aurora_list_documents") }, "id"),
            a => Text(_catalog.Find(ReadRequiredString(a, "id"))));
        yield return new("aurora_list_documents", "List available programming resources.",
            Input(new() { ["prefix"] = String("Relative path prefix") }), a => Json(_catalog.ListDocuments(a)));
        yield return new("aurora_get_guidance", "Get script guidance with a runnable example, including hot-reload for patch boundaries and xml for XML documents. Use ScriptDoc, NativeType or Export for a documented C# host implementation.",
            Input(new() { ["topic"] = new JsonObject { ["type"] = "string", ["enum"] = _catalog.Topics() } }, "topic"),
            a => Json(_catalog.Guidance(ReadRequiredString(a, "topic"))));
        yield return new("aurora_list_features", "List language features and syntax.", Input(new()),
            _ => Text(_catalog.Find("features")));
        yield return new("aurora_search_runtime_api", "Find script built-ins by name or text. Results include signatures and member access.",
            Input(new() { ["query"] = String("API name or text"), ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100, ["default"] = 20 } }, "query"),
            a => Json(api.Value.SearchRuntimeApi(a)));
        yield return new("aurora_get_runtime_api", "Get a script API definition by path. Same-name signatures with different access appear in alternatives.",
            Input(new() { ["path"] = String("Example: Array.push") }, "path"), a => Json(api.Value.GetRuntimeApi(a)));
        yield return new("aurora_get_host_api", "Look up a .NET host type or member, including overloads. Omit path to list types.",
            Input(new() { ["path"] = String("Case-sensitive Type or Type.Member, e.g. AuroraEngine.BuildAsync") }),
            a => Json(ApiCatalog.GetHostApi(hostTypes.Value, a)));
        yield return new("aurora_generate_native_declarations", "Extract native type declarations and ScriptDoc comments from @global() source. For C# export use CompilerOptions.GenerateNativeDeclarations(). Returns plain text by default. Supply outputPath to write a file and receive a JSON receipt.",
            NativeInput(new()
            {
                ["outputPath"] = String("Absolute target .as path or existing directory for native.global.as. Omit for text only."),
                ["overwrite"] = new JsonObject { ["type"] = "boolean", ["default"] = false,
                    ["description"] = "Replace the entire file if its contents differ. Preserve manual globals in a separate file." }
            }), a =>
            {
                var source = NativeApiTools.Generate(a);
                return a["outputPath"] == null
                    ? Task.FromResult(ToolText(source, "text/plain"))
                    : Json(NativeApiTools.Write(a, source));
            });
        yield return new("aurora_get_native_type", "Read a project NativeType contract and ScriptDoc comments directly from .as declarations. Check all overloads in the requested static or instance scope and their defaultValue and rest parameters. Omit name to list types.",
            NativeInput(new() { ["name"] = String("Case-sensitive script type name") }), a => Json(NativeApiTools.Lookup(a)));
        yield return new("aurora_validate_native_declarations", "Validate @global() declarations. Supply expected or expectedPath for a signature diff against fresh host declarations, including overloads and defaults.",
            NativeInput(new() { ["expected"] = String("Optional expected @global() text from the host"), ["expectedPath"] = String("Optional expected .as file instead of expected") }),
            a => Json(NativeApiTools.Validate(a)));
        yield return new("aurora_list_examples", "List examples with inputs and expected results.",
            Input(new() { ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("all", "valid", "invalid") } }),
            a => Json(_catalog.ListExamples(a)));
        yield return new("aurora_get_example", "Read example source.",
            Input(new() { ["path"] = String("Manifest path") }, "path"), a => Text(_catalog.GetExample(a)));
        yield return new("aurora_explain_diagnostic", "Explain a compiler diagnostic by its code.",
            Input(new() { ["code"] = String("Diagnostic code from check or analysis") }, "code"),
            a => Json(_catalog.Explain(ReadRequiredString(a, "code"))));

        yield return new("aurora_check_script", "Compile a module or block without executing it.", Input(Compile(Source()), "source"),
            async a => ToolJson(await ScriptCompilerService.CompileAsync(a)));
        yield return new("aurora_analyze_script", "Compile and report selected emission sites, bindings and conditional findings. Optional JSON arguments allow entry checks without execution.",
            Input(Compile(Invocation(Source())), "source"), async a => ToolJson(await ScriptCompilerService.CompileAsync(a, analyze: true)));
        yield return new("aurora_validate_best_practices", "Compile and return findings. Only errors make valid false.",
            Input(Compile(Invocation(Source())), "source"), async a => ToolJson(await ScriptCompilerService.CompileAsync(a, analyze: true, compact: true)));
        yield return new("aurora_check_file", "Compile a workspace entry with optional source overlays.",
            Input(Compile(FileEntry()), "rootDirectory", "entryPath"), async a => ToolJson(await ScriptCompilerService.CompileAsync(a, file: true)));
        yield return new("aurora_build_workspace", "Compile the workspace and return success and diagnostics.", Input(Compile(Workspace()), "rootDirectory"),
            async a => ToolJson(await ScriptCompilerService.CompileAsync(a, file: true, workspace: true)));
        yield return new("aurora_run_script", "Compile and run a trusted block or named module. Check success, result and console output. No host packages or hot reload.",
            Input(Run(Source()), "source"), async a => ToolJson(await ExecutionWorker.ExecuteAsync(a, false)));
        yield return new("aurora_run_file", "Compile and run a trusted workspace entry by moduleName. No host packages or hot reload.",
            Input(Run(FileEntry()), "rootDirectory", "entryPath", "moduleName"),
            async a => ToolJson(await ExecutionWorker.ExecuteAsync(a, true)));
    }
}
