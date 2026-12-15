using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AuroraScript.LanguageServer;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var server = AuroraLanguageServerFactory.CreateDefault(Array.IndexOf(args, "--visual-studio") >= 0);
        var transport = new LspStdioServer(server, input, output);
        await transport.RunAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
