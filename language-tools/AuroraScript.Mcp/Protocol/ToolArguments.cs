namespace AuroraScript.Mcp;

internal static class ToolArguments
{
    internal static string ReadRequiredString(JsonObject arguments, string name)
    {
        var value = arguments[name]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"'{name}' is required.", name);
        }

        return value;
    }

    internal static string NormalizeResourcePath(string path)
    {
        return path.TrimStart('/', '\\').Replace('\\', '/');
    }
}
