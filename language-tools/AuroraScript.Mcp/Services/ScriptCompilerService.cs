using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Source;
using System.Text;

namespace AuroraScript.Mcp;

internal static class ScriptCompilerService
{
    internal static async Task<JsonObject> CompileAsync(JsonObject args, bool file = false, bool workspace = false,
        bool analyze = false, bool compact = false, bool execute = false)
    {
        var analysis = analyze ? new ScriptAnalysis(args) : null;
        var stdout = execute ? new LimitedWriter() : null;
        var stderr = execute ? new LimitedWriter() : null;
        var status = execute || workspace ? "success" : "valid";
        var result = new JsonObject { [status] = false, ["diagnostics"] = new JsonArray() };
        string? entry = null;
        try
        {
            var mode = file ? "module" : args["mode"]?.GetValue<string>()?.ToLowerInvariant() ?? "module";
            if (mode is not ("module" or "block")) throw new ArgumentException("Choose module or block.");
            var source = args["source"]?.GetValue<string>() ?? "";
            var sources = args["sources"] as JsonObject;
            IScriptSourceResolver resolver;
            if (file)
            {
                var root = Path.GetFullPath(ReadRequiredString(args, "rootDirectory"));
                result["rootDirectory"] = root;
                if (!workspace)
                {
                    entry = NormalizeEntryPath(root, ReadRequiredString(args, "entryPath"));
                    result["entryPath"] = entry;
                }
                resolver = CreateFileResolver(root, sources);
            }
            else
            {
                entry = args["sourceName"]?.GetValue<string>() ?? (mode == "block" ? "__mcp_block__.as" : "main.as");
                var memory = ScriptSources.Memory("mem://mcp/");
                memory.Add(entry, source);
                AddAdditionalSources(memory, sources);
                resolver = memory;
            }

            var options = EngineOptions.Default.WithCompiler(c =>
            {
                c.Mode = CompilationMode.Dynamic;
                c.SourceResolver = resolver;
                if (file) c.ExtName = args["extName"]?.GetValue<string>() ?? ".as";
            }).WithRuntime(r =>
            {
                r.HotReload = false;
                r.ConsoleStdOut = stdout ?? TextWriter.Null;
                r.ConsoleErrorOut = stderr ?? TextWriter.Null;
            }).WithOptimization(o => o.Level = OptimizeOptions.Release);
            if (args["packages"] != null)
            {
                if (execute) throw new ArgumentException("Packages are available only for static checks.");
                var packages = ReadStringArray(args["packages"]!.AsArray());
                options = options.WithPackages(builder =>
                {
                    foreach (var package in packages)
                        builder.Add(package switch
                        {
                            "http" => NativePackages.HttpClient,
                            "fs" => NativePackages.FileSystem,
                            _ => throw new ArgumentException($"Unknown native package '{package}'.")
                        });
                });
            }
            if (analysis != null) options = options with { EmissionObserver = analysis };
            var engine = new AuroraEngine(options);
            var arguments = execute ? ReadArgumentArray(args["arguments"] as JsonArray) : null;
            if (mode == "block")
            {
                using var block = engine.CompileBlock(source, new CompileBlockOptions
                {
                    SourceName = entry, Parameters = ReadStringArray(args["parameters"] as JsonArray)
                });
                if (execute) SetResult(result, block.Invoke(arguments!), options);
            }
            else
            {
                if (workspace) await engine.BuildAsync();
                else await engine.BuildAsync(entry!);
                if (execute)
                {
                    var module = args["moduleName"]?.GetValue<string>() ?? "TEST";
                    var method = args["methodName"]?.GetValue<string>() ?? "run";
                    result["moduleName"] = module;
                    result["methodName"] = method;
                    using var domain = engine.CreateDomain();
                    SetResult(result, domain.Execute(module, method, ScriptObject.Null, arguments!), options);
                }
            }
            result[status] = true;
            analysis?.WriteTo(result, compact);
        }
        catch (AuroraCompilationException ex)
        {
            result["stage"] = "compile";
            result["message"] = ex.Message;
            result["diagnostics"] = ToDiagnosticsJson(ex.Diagnostics);
        }
        catch (AuroraRuntimeException ex)
        {
            result["stage"] = "runtime";
            result["message"] = ex.Message;
            result["stackTrace"] = ToStackTraceJson(ex);
        }
        catch (Exception ex)
        {
            result["stage"] = "host";
            result["message"] = ex.Message;
            result["diagnostics"] = new JsonArray(new JsonObject
            {
                ["code"] = "MCP1001", ["severity"] = "error", ["stage"] = "host",
                ["message"] = ex.Message, ["fileName"] = entry, ["lineNumber"] = -1, ["columnNumber"] = 0
            });
        }
        if (execute)
        {
            if (stdout!.Exceeded || stderr!.Exceeded) return ExecutionWorker.Failure("output", "Console output limit exceeded.");
            result["stdout"] = stdout.ToString();
            result["stderr"] = stderr.ToString();
        }
        if (analyze && result["warnings"] == null) result["warnings"] = new JsonArray();
        return result;
    }

    private static void SetResult(JsonObject output, ScriptDatum value, EngineOptions options)
    {
        output["result"] = ToJsonNode(value, options);
        output["resultText"] = ScriptDatum.ToString(value);
    }

    private sealed class LimitedWriter : TextWriter
    {
        private const int Limit = 65536;
        private readonly StringBuilder _text = new();
        public override Encoding Encoding => Encoding.UTF8;
        public bool Exceeded { get; private set; }
        public override string ToString() => _text.ToString();
        public override void Write(char value) => Write(new ReadOnlySpan<char>(in value));
        public override void Write(string? value) => Write(value.AsSpan());
        public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));
        public override void Write(ReadOnlySpan<char> value)
        {
            if (value.Length > Limit - _text.Length)
            {
                Exceeded = true;
                throw new IOException("Console output limit exceeded.");
            }
            _text.Append(value);
        }
    }

    private static IScriptSourceResolver CreateFileResolver(string rootDirectory, JsonObject? overlaySources)
    {
        var root = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Script root directory not found: {root}");
        }

        var fileSystem = ScriptSources.FileSystem(root, Encoding.UTF8);
        if (overlaySources == null || overlaySources.Count == 0)
        {
            return fileSystem;
        }

        var memory = ScriptSources.Memory(root);
        AddAdditionalSources(memory, overlaySources);
        return ScriptSources.Composite(memory, fileSystem);
    }

    private static string NormalizeEntryPath(string rootDirectory, string entryPath)
    {
        var root = Path.GetFullPath(rootDirectory);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(entryPath, root));
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
            throw new ArgumentException("Entry path must be inside rootDirectory.", nameof(entryPath));
        return NormalizeResourcePath(relative);
    }

    private static void AddAdditionalSources(MemorySourceResolver resolver, JsonObject? sources)
    {
        if (sources == null)
        {
            return;
        }

        foreach (var pair in sources)
        {
            resolver.Add(pair.Key, pair.Value?.GetValue<string>() ?? string.Empty);
        }
    }

    private static ScriptDatum[] ReadArgumentArray(JsonArray? array)
    {
        if (array == null || array.Count == 0)
        {
            return Array.Empty<ScriptDatum>();
        }

        var result = new ScriptDatum[array.Count];
        for (var i = 0; i < array.Count; i++)
        {
            result[i] = ToScriptDatum(array[i]);
        }

        return result;
    }

    private static ScriptDatum ToScriptDatum(JsonNode? node)
    {
        if (node == null)
        {
            return ScriptDatum.Null;
        }

        var json = node.ToJsonString();
        var scriptObject = EngineOptions.Default.Runtime.JsonSerializer.Deserialize(json, EngineOptions.Default);
        return ScriptDatum.FromObject(scriptObject);
    }

    private static JsonNode? ToJsonNode(ScriptDatum result, EngineOptions options)
    {
        var json = options.Runtime.JsonSerializer.Serialize(result, options, false);
        return JsonNode.Parse(json);
    }

    internal static JsonArray ToDiagnosticsJson(IEnumerable<AuroraCompilationDiagnostic> items)
    {
        var diagnostics = new JsonArray();
        foreach (var diagnostic in items)
        {
            diagnostics.Add(new JsonObject
            {
                ["code"] = diagnostic.Code,
                ["stage"] = diagnostic.Stage.ToString().ToLowerInvariant(),
                ["severity"] = diagnostic.Severity.ToString().ToLowerInvariant(),
                ["message"] = diagnostic.Message,
                ["fileName"] = diagnostic.FileName,
                ["lineNumber"] = diagnostic.LineNumber,
                ["columnNumber"] = diagnostic.ColumnNumber,
                ["endLineNumber"] = diagnostic.Location.EndLine,
                ["endColumnNumber"] = diagnostic.Location.EndColumn,
                ["offset"] = diagnostic.Location.Offset,
                ["length"] = diagnostic.Location.Length
            });
        }

        return diagnostics;
    }

    private static JsonArray ToStackTraceJson(AuroraRuntimeException ex)
    {
        var frames = new JsonArray();
        if (ex.StackTrace == null)
        {
            return frames;
        }

        foreach (var frame in ex.StackTrace)
        {
            frames.Add(frame.ToString());
        }

        return frames;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonArray? array)
    {
        if (array == null || array.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new string[array.Count];
        for (var i = 0; i < array.Count; i++)
        {
            result[i] = array[i]?.GetValue<string>() ?? string.Empty;
        }

        return result;
    }
}
