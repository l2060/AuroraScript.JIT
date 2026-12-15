using System.Diagnostics;
using System.Text;

namespace AuroraScript.Mcp;

// Only trusted execution requests enter a worker. A stuck script cannot retain the server's input loop.
internal static class ExecutionWorker
{
    internal static JsonObject Failure(string stage, string message) =>
        new() { ["success"] = false, ["stage"] = stage, ["message"] = message };

    public static async Task RunAsync()
    {
        var request = JsonNode.Parse((await Console.In.ReadLineAsync())!)!;
        var result = await ScriptCompilerService.CompileAsync(request["args"]!.AsObject(),
            file: request["file"]!.GetValue<bool>(), execute: true);
        var json = result.ToJsonString();
        if (json.Length > 1_048_576) json = Failure("output", "Response limit exceeded.").ToJsonString();
        await Console.Out.WriteLineAsync(json);
    }

    public static async Task<JsonObject> ExecuteAsync(JsonObject args, bool file)
    {
        var timeout = args["timeoutMs"]?.GetValue<int>() ?? 5000;
        if (timeout is < 100 or > 30000) throw new ArgumentException("timeoutMs must be in 100..30000.");
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        start.ArgumentList.Add("--execute");
        using var process = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(timeout);
        var token = deadline.Token;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var payload = JsonSerializer.Serialize(new { args, file });
            await process.StandardInput.WriteLineAsync(payload.AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            await errors;
            var json = await output;
            if (process.ExitCode == 0 && JsonNode.Parse(json) is JsonObject result) return result;
            return Failure("worker", "Execution process terminated without a result.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Failure("timeout", $"Execution exceeded {timeout} ms.");
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return Failure("worker", ex.Message);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }
}
