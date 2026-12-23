namespace AuroraScript.Mcp;

internal sealed class ApiCatalog
{
    private readonly RuntimeApiEntry[] _entries;
    private readonly ILookup<string, RuntimeApiEntry> _byPath;

    public ApiCatalog(DocumentCatalog documents)
    {
        _entries = EnumerateRuntimeApiEntries(documents.Load("runtime-api")).ToArray();
        _byPath = _entries.ToLookup(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
    }

    public JsonObject SearchRuntimeApi(JsonObject arguments)
    {
        var query = ReadRequiredString(arguments, "query");
        var limit = Math.Clamp(arguments["limit"]?.GetValue<int>() ?? 20, 1, 100);
        var results = new JsonArray();

        foreach (var exact in _byPath[query].Take(limit)) results.Add(exact.ToJson(includeDefinition: false));
        foreach (var match in _entries)
        {
            if (results.Count == limit) break;
            if (!match.Path.Equals(query, StringComparison.OrdinalIgnoreCase) && match.Matches(query))
                results.Add(match.ToJson(includeDefinition: false));
        }

        return new JsonObject
        {
            ["query"] = query,
            ["results"] = results
        };
    }

    public JsonObject GetRuntimeApi(JsonObject arguments)
    {
        var path = ReadRequiredString(arguments, "path");
        var matches = _byPath[path];
        var result = matches.FirstOrDefault()?.ToJson()
            ?? throw new ArgumentException($"Unknown runtime path '{path}'. Try aurora_search_runtime_api.");
        if (matches.Skip(1).Any())
            result["alternatives"] = new JsonArray(matches.Skip(1).Select(entry => entry.ToJson()).ToArray());
        return result;
    }

    public static JsonObject GetHostApi(JsonObject types, JsonObject arguments)
    {
        if (arguments["path"] == null)
            return new JsonObject { ["types"] = JsonSerializer.SerializeToNode(types.Select(t => t.Key).Order(StringComparer.Ordinal)) };

        var path = ReadRequiredString(arguments, "path");
        var parts = path.Split('.', 2);
        if (types[parts[0]] is not JsonObject type)
            throw new ArgumentException($"Unknown host type '{parts[0]}'. Omit path to list types.");
        var definition = parts.Length == 1 ? type : type["members"]?[parts[1]];
        if (definition == null)
            throw new ArgumentException($"Unknown host member '{path}'. Use path '{parts[0]}' to see its members.");
        return new JsonObject
        {
            ["path"] = path,
            ["namespace"] = type["namespace"]!.ToString(),
            ["definition"] = definition.DeepClone()
        };
    }

    private static IEnumerable<RuntimeApiEntry> EnumerateRuntimeApiEntries(JsonObject api)
    {
        (string Key, string Category)[] sections =
        [
            ("modules", "module"), ("globals", "global"), ("prototypes", "prototype"),
            ("functionTypes", "function-type"), ("objectTypes", "object-type")
        ];
        foreach (var (key, category) in sections)
        {
            if (api[key] is not JsonObject owners) continue;
            foreach (var (owner, value) in owners)
            {
                if (value is not JsonObject node) continue;
                if (category != "prototype") yield return RuntimeApiEntry.FromJson(owner, category, node);
                if (category == "global" && node["constructors"] is JsonArray constructors)
                    foreach (var constructor in constructors.OfType<JsonObject>())
                        yield return RuntimeApiEntry.FromJson($"new {owner}", "constructor", constructor);

                var members = category == "prototype" ? node : node["members"] as JsonObject;
                if (members == null) continue;
                foreach (var (name, member) in members)
                    if (member is JsonObject definition)
                        yield return RuntimeApiEntry.FromJson($"{owner}.{name}", category + "-member", definition);
            }
        }
    }

    private sealed record RuntimeApiEntry(
        string Path,
        string Category,
        string Kind,
        string Returns,
        string Signature,
        string Notes,
        JsonObject Definition)
    {
        public static RuntimeApiEntry FromJson(string path, string category, JsonObject node)
        {
            return new RuntimeApiEntry(
                path,
                category,
                node["kind"]?.GetValue<string>() ?? string.Empty,
                node["returns"]?.GetValue<string>() ?? string.Empty,
                ReadSignature(path, node),
                ReadNotes(node["notes"]),
                node);
        }

        public bool Matches(string query)
        {
            return Contains(Path, query) ||
                Contains(Category, query) ||
                Contains(Kind, query) ||
                Contains(Returns, query) ||
                Contains(Signature, query) ||
                Contains(Notes, query);
        }

        public JsonObject ToJson(bool includeDefinition = true)
        {
            var item = new JsonObject
            {
                ["path"] = Path,
                ["category"] = Category,
                ["kind"] = Kind,
                ["returns"] = Returns,
                ["signature"] = Signature,
                ["notes"] = Notes
            };
            if (includeDefinition) item["definition"] = Definition.DeepClone();
            if (Category is "prototype-member" or "object-type-member")
                item["access"] = "receiver" + Path[Path.IndexOf('.')..];
            else if (Category is "global-member" or "constructor" or "module-member")
                item["access"] = Path;
            return item;
        }

        private static bool Contains(string value, string query)
        {
            return value?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ReadSignature(string path, JsonObject node)
        {
            if (node["kind"]?.GetValue<string>() == "constant" && node["value"] is JsonValue value)
                return path + " = " + value.GetValue<string>();

            if (node["overloads"] is JsonArray overloads)
            {
                return string.Join(" ", overloads
                    .Select(item => item?.GetValue<string>())
                    .Where(text => !string.IsNullOrWhiteSpace(text)));
            }

            if (node["parameters"] is not JsonArray parameters)
            {
                return path;
            }

            var parts = new List<string>();
            foreach (var parameter in parameters)
            {
                if (parameter is not JsonObject parameterNode)
                {
                    continue;
                }

                var name = parameterNode["name"]?.GetValue<string>() ?? string.Empty;
                var type = parameterNode["type"]?.GetValue<string>() ?? "any";
                var optional = parameterNode["optional"]?.GetValue<bool>() == true;
                var variadic = parameterNode["variadic"]?.GetValue<bool>() == true;
                var defaultLiteral = FormatJsonDefault(parameterNode["default"]);
                if (variadic)
                {
                    name = "..." + name;
                }

                if (defaultLiteral != null)
                {
                    parts.Add(name + ": " + type + " = " + defaultLiteral);
                }
                else
                {
                    parts.Add(name + (optional ? "?: " : ": ") + type);
                }
            }

            return path + "(" + string.Join(", ", parts) + "): " + (node["returns"]?.GetValue<string>() ?? string.Empty);
        }

        private static string? FormatJsonDefault(JsonNode? node)
        {
            if (node is null)
            {
                return null;
            }

            return node.GetValueKind() switch
            {
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "null",
                JsonValueKind.Number => node.ToJsonString(),
                JsonValueKind.String => "\"" + (node.GetValue<string>() ?? string.Empty)
                    .Replace("\\", "\\\\")
                    .Replace("\"", "\\\"") + "\"",
                _ => null
            };
        }

        private static string ReadNotes(JsonNode? notes)
        {
            if (notes is JsonArray array)
            {
                return string.Join(" ", array.Select(item => item?.GetValue<string>()).Where(text => !string.IsNullOrWhiteSpace(text)));
            }

            if (notes is JsonObject obj)
            {
                var parts = new List<string>();
                foreach (var pair in obj)
                {
                    if (pair.Value is JsonArray localized)
                    {
                        parts.AddRange(localized
                            .Select(item => item?.GetValue<string>())
                            .Where(text => !string.IsNullOrWhiteSpace(text))!);
                    }
                }

                return string.Join(" ", parts);
            }

            return string.Empty;
        }
    }
}
