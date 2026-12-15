using AuroraScript.Mcp;

if (args is ["--execute"])
    await ExecutionWorker.RunAsync();
else
    await new AuroraMcpServer().RunAsync();
