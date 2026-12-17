using System.Text;

namespace AuroraScript.Mcp;

internal sealed partial class AuroraMcpServer
{
    private readonly DocumentCatalog _catalog = new();
    private readonly Dictionary<string, Tool> _tools;

    public AuroraMcpServer() => _tools = RegisterTools().ToDictionary(t => t.Name, StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public async Task RunAsync()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true };

        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonObject? request;
            try
            {
                request = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                await writer.WriteLineAsync(Error(null, -32700, "Parse error").ToJsonString());
                continue;
            }

            if (request == null)
            {
                await writer.WriteLineAsync(Error(null, -32600, "Invalid request").ToJsonString());
                continue;
            }

            var response = await HandleRequestAsync(request).ConfigureAwait(false);
            if (response != null)
            {
                await writer.WriteLineAsync(response.ToJsonString(JsonOptions)).ConfigureAwait(false);
            }
        }
    }

    private async Task<JsonObject?> HandleRequestAsync(JsonObject request)
    {
        var id = request["id"]?.DeepClone();
        var method = (request["method"] as JsonValue)?.TryGetValue<string>(out var name) == true ? name : null;
        var parameters = request["params"] as JsonObject;

        if (method == null || request["jsonrpc"]?.ToString() != "2.0")
            return Error(id, -32600, "Invalid request");
        if (id == null) return null;
        try
        {
            return method switch
            {
                "initialize" => Response(id, InitializeResult()),
                "notifications/initialized" => null,
                "ping" => Response(id, new JsonObject()),
                "prompts/list" => Response(id, ListPrompts()),
                "prompts/get" => Response(id, GetDesignPrompt(parameters)),
                "resources/list" => Response(id, _catalog.ListResources()),
                "resources/read" => Response(id, _catalog.ReadResource(parameters)),
                "tools/list" => Response(id, ListTools()),
                "tools/call" => Response(id, await CallToolAsync(parameters).ConfigureAwait(false)),
                _ => Error(id, -32601, $"Method not found: {method}")
            };
        }
        catch (ArgumentException ex)
        {
            return Error(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            return Error(id, -32603, ex.Message);
        }
    }

    private static JsonObject InitializeResult()
    {
        const string protocolVersion = "2025-06-18";

        return new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "AuroraScript.Mcp",
                ["version"] = typeof(AuroraMcpServer).Assembly.GetName().Version!.ToString(3)
            },
            ["instructions"] = "Start with aurora_get_document(id=guide) or aurora_get_guidance(topic=types). Choose input contracts and data structures first. Before writing hot patches, read aurora_get_document(id=hot-reload) for module eligibility, patch sources and host checks. For XML documents use aurora_get_guidance(topic=xml) and aurora_get_document(id=xml). For project NativeTypes query aurora_get_native_type with rootDirectory or native.global.as and check all matching overloads and defaults. For C# host exports and ScriptDoc use aurora_get_document(id=script-doc). Keep native.global.as separate from manual globals. Compile with aurora_check_script or aurora_check_file. Use aurora_analyze_script for selected compiler facts. Run only trusted inputs. Measure performance independently.",
            ["capabilities"] = new JsonObject
            {
                ["prompts"] = new JsonObject(),
                ["resources"] = new JsonObject(),
                ["tools"] = new JsonObject()
            }
        };
    }

    private static JsonObject ToolText(string text, string mimeType = "text/markdown")
    {
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["mimeType"] = mimeType,
                    ["text"] = text
                }
            }
        };
    }

    private static JsonObject ToolResource(DocumentCatalog.Resource resource)
    {
        return ToolText(resource.ReadText(), resource.MimeType);
    }

    private static JsonObject ToolJson(JsonObject value)
    {
        return ToolText(value.ToJsonString(JsonOptions), "application/json");
    }

    private static JsonObject Response(JsonNode? id, JsonObject result)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        };
    }

    private static JsonObject Error(JsonNode? id, int code, string message)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
    }
}
