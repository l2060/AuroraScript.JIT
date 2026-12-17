namespace AuroraScript.Mcp;

internal sealed partial class AuroraMcpServer
{
    private const string DesignPrompt = "aurora_design_script";

    private static JsonObject ListPrompts() => new()
    {
        ["prompts"] = new JsonArray(new JsonObject
        {
            ["name"] = DesignPrompt,
            ["description"] = "Design and validate an AuroraScript module or function body with a tested example.",
            ["arguments"] = new JsonArray(
                new JsonObject { ["name"] = "task", ["description"] = "Goal, inputs, outputs and host constraints", ["required"] = true },
                new JsonObject { ["name"] = "pattern", ["description"] = "Optional guidance topic, hot-reload for patch design, ScriptDoc for C# NativeTypes, jobs for callbacks or packed for numeric buffers" })
        })
    };

    private JsonObject GetDesignPrompt(JsonObject? parameters)
    {
        if (parameters?["name"]?.GetValue<string>() != DesignPrompt)
            throw new ArgumentException("Unknown AuroraScript prompt.");
        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();
        var task = ReadRequiredString(arguments, "task");
        var topic = arguments["pattern"]?.GetValue<string>() switch
        {
            "jobs" => "callable",
            "packed" => "packed-array",
            var chosen => chosen
        };
        var reference = topic == null ? null : _catalog.Guidance(topic);
        var host = reference?["language"]?.ToString() == "csharp";
        var topicGuide = topic switch
        {
            "hot-reload" => _catalog.Find(topic).ReadText(),
            _ when host => reference!["source"]!.ToString(),
            _ => null
        };
        var guide = topicGuide ?? _catalog.Find("guide").ReadText();
        var example = topicGuide != null || reference == null ? "" : $"""
            Example from {reference["example"]}
            {reference["rule"]} {reference["condition"]}
            ```as
            {reference["source"]}
            ```
            {(reference["sources"] is JsonObject sources ? "Include these sources: " + sources.ToJsonString() : "")}
            Invoke {reference["moduleName"]}.{reference["methodName"]} with {reference["arguments"]}.
            Expected result: {reference["expected"]}.
            """;
        var text = $"""
            Write {(host ? "a documented C# NativeType and its AuroraScript usage" : "AuroraScript")} for the following request. State any host assumptions.
            Give a brief design, runnable code, and the checks performed. Keep only
            the patterns the task needs. Use the user's language for explanations.

            {guide}

            {example}

            User request
            {task}
            """;
        return new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
            })
        };
    }
}
