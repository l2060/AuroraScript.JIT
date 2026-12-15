using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AuroraScript.Mcp.Tests;

[CollectionDefinition("MCP")]
public class ServerCollection : ICollectionFixture<McpHost>;

public sealed class McpHost : IDisposable
{
    private readonly Process _process;
    private int _id;

    public McpHost()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "AuroraScript.Mcp.dll");
        _process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { dll },
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            UseShellExecute = false
        })!;
    }

    public async Task<JsonNode> Request(string method, object? args = null, bool expectError = false)
    {
        var packet = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++_id, method, @params = args });
        await _process.StandardInput.WriteLineAsync(packet);
        var line = await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var reply = JsonNode.Parse(line!)!;
        Assert.Equal(_id, reply["id"]!.GetValue<int>());
        if (expectError)
        {
            Assert.True(reply["error"]?["code"]?.GetValue<int>() == -32602, line);
            return reply["error"]!;
        }
        Assert.True(reply["error"] == null, line);
        return reply["result"]!;
    }

    public async Task<string> Text(string tool, object args)
    {
        var result = await Request("tools/call", new { name = "aurora_" + tool, arguments = args });
        return result["content"]![0]!["text"]!.GetValue<string>();
    }

    public async Task<JsonNode> Tool(string tool, object args) => JsonNode.Parse(await Text(tool, args))!;

    public void Dispose()
    {
        _process.StandardInput.Close();
        if (!_process.WaitForExit(3000)) _process.Kill(true);
        _process.Dispose();
    }
}
