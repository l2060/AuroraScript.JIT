namespace AuroraScript.Mcp;

internal sealed partial class AuroraMcpServer
{
    private const string DesignPrompt = "aurora_design_script";

    private static JsonObject ListPrompts() => new()
    {
        ["prompts"] = new JsonArray(new JsonObject
        {
            ["name"] = DesignPrompt,
            ["description"] = "Complete an AuroraScript or host task and verify the requested behavior.",
            ["arguments"] = new JsonArray(
                new JsonObject { ["name"] = "task", ["description"] = "Goal and relevant caller context", ["required"] = true },
                new JsonObject { ["name"] = "pattern", ["description"] = "Optional guidance topic, including hot-reload, ScriptDoc, jobs (callable) or packed (packed-array)" },
                new JsonObject { ["name"] = "deliverables", ["description"] = "Requested artifacts, entry points or output format" },
                new JsonObject { ["name"] = "acceptance", ["description"] = "Observable results, examples, regression checks or performance targets" },
                new JsonObject { ["name"] = "constraints", ["description"] = "Host capabilities, compatibility or other boundaries" })
        })
    };

    private JsonObject GetDesignPrompt(JsonObject? parameters)
    {
        if (parameters?["name"]?.GetValue<string>() != DesignPrompt)
            throw new ArgumentException("Unknown AuroraScript prompt.");
        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();
        string? Optional(string key)
        {
            if (arguments[key] == null) return null;
            if (arguments[key] is not JsonValue value || !value.TryGetValue<string>(out var text))
                throw new ArgumentException($"'{key}' must be a string.");
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        var task = Optional("task") ?? throw new ArgumentException("'task' is required.");
        var topic = Optional("pattern") switch
        {
            "jobs" => "callable",
            "packed" => "packed-array",
            var chosen => chosen
        };
        var reference = topic == null ? null : _catalog.Guidance(topic);
        var deliverables = Optional("deliverables") ?? (reference?["language"]?.ToString() == "csharp"
            ? "Follow the request. For a new NativeType include registration, documentation and a script call."
            : "Follow the request. For script changes provide runnable AuroraScript matching the caller's entry point and dependencies.");
        var text = $"""
            Goal
            {task}

            Deliverables
            {deliverables}

            Acceptance criteria
            {Optional("acceptance") ?? "Derive concrete checks from the request and existing behavior, including relevant edge cases."}
            """;
        if (Optional("constraints") is { } constraints)
            text += $"\n\nConstraints\n{constraints}";
        text += """


            Choose the approach and use available project evidence to resolve routine details.
            Verify the actual deliverables against the criteria. Execute only trusted code.
            Diagnose failures, fix their cause and rerun affected checks. If blocked, finish
            independent work. Report observed results, material assumptions and any unverified
            criteria with the reason, in the user's language.
            """;
        if (reference != null) text += "\n\n" + FormatReference(reference);
        return new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
            })
        };
    }

    private static string FormatReference(JsonObject reference)
    {
        var context = $"""
            Optional reference for {reference["topic"]} (aurora_get_document(id={reference["document"]}))
            {reference["rule"]} {reference["condition"]}
            """;
        if (reference["verification"] is { } verification) context += "\n" + verification;
        if (reference["language"]?.ToString() == "csharp") return context;
        return context + $"""

            Example from {reference["example"]}
            ```as
            {reference["source"]}
            ```
            {(reference["sources"] is JsonObject sources ? "Example dependencies in sources: " + sources.ToJsonString() : "")}
            {reference["moduleName"]}.{reference["methodName"]} with {reference["arguments"]!.ToJsonString()} returns {reference["expected"]?.ToJsonString() ?? "null"}.
            """;
    }
}
