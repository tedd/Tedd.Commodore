using System;
using System.IO;
using System.Text;

namespace Tedd.Commodore.DevTools.Mcp;

/// <summary>
/// The MCP stdio transport: one JSON-RPC message per line on standard input, one response per line on standard
/// output. Nothing else may write to standard output while it runs; diagnostics belong on standard error.
/// </summary>
public static class StdioTransport
{
    /// <summary>Serves <paramref name="server"/> on the process's standard streams until standard input closes.</summary>
    public static void Run(McpServer server)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        Run(server, input, output);
    }

    /// <summary>Serves <paramref name="server"/> on a pair of text streams until <paramref name="input"/> ends.</summary>
    public static void Run(McpServer server, TextReader input, TextWriter output)
    {
        if (server is null) throw new ArgumentNullException(nameof(server));
        while (input.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string? response = server.HandleMessage(line);
            if (response is null) continue;
            output.WriteLine(response);
            output.Flush();
        }
    }
}
