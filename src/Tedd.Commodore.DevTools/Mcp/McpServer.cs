using System;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tedd.Commodore.DevTools.Mcp;

/// <summary>
/// A Model Context Protocol server over a <see cref="DevToolsHost"/>: it answers JSON-RPC 2.0 messages
/// (initialize, tools/list, tools/call, ping) with the host's tools. The transport is separate: see
/// <see cref="StdioTransport"/> and <see cref="HttpTransport"/>.
/// </summary>
public sealed class McpServer
{
    private static readonly string[] SupportedVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };

    private readonly DevToolsHost _host;

    /// <summary>Creates a server for <paramref name="host"/>.</summary>
    public McpServer(DevToolsHost host, string name = "c64dev", string? version = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        Name = name;
        Version = version ?? typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    /// <summary>Server name reported to the client.</summary>
    public string Name { get; }

    /// <summary>Server version reported to the client.</summary>
    public string Version { get; }

    /// <summary>The tools behind the server.</summary>
    public DevToolsHost Host => _host;

    /// <summary>What a client is told about the server when it connects: how to work with the tools.</summary>
    public const string Instructions =
        "Development and debugging tools for a cycle-exact Commodore 64 / Commodore 128 emulator (Tedd.Commodore).\n" +
        "Start with machine_status. Addresses accept numbers, \"$C000\", \"0xC000\", \"%1010\" and symbol names (assemble adds its labels).\n" +
        "Typical loop: assemble (inject code) or machine_load (a .prg/.d64) -> break_set / run until_pc -> step, cpu_get, mem_read, screenshot, screen_text.\n" +
        "Cycle work: 'call' and 'measure' give exact cycle counts (CPU cycles and cycles stolen by the VIC-II); 'profile' shows where the cycles of a frame go; 'trace' lists executed instructions as assembly with cycles and memory before -> after.\n" +
        "Sound and video: io_trace chip=sid logs every SID write with its cycle; chip_get/chip_set read and write chip registers; sprite_get/sprite_set and charset_get/charset_set work on sprite and character data.\n" +
        "Memory before/after an operation: mem_snapshot take, run, mem_snapshot diff.\n" +
        "A headless machine stands still between calls and advances only through run, step, call, measure and key taps, so results are reproducible. A live machine (front-end attached) runs by itself: use pause, resume and wait_for_stop.";

    /// <summary>
    /// Handles one JSON-RPC message and returns the response as JSON text, or null when the message needs no
    /// response (a notification).
    /// </summary>
    public string? HandleMessage(string json)
    {
        JsonNode? id = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var responses = new JsonArray();
                foreach (var item in root.EnumerateArray())
                    if (HandleOne(item) is { } r) responses.Add(r);
                return responses.Count > 0 ? responses.ToJsonString() : null;
            }
            return HandleOne(root)?.ToJsonString();
        }
        catch (JsonException e)
        {
            return Error(id, -32700, "Parse error: " + e.Message).ToJsonString();
        }
    }

    private JsonObject? HandleOne(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return Error(null, -32600, "Invalid request");
        JsonNode? id = message.TryGetProperty("id", out var idElement) && idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String
            ? JsonNode.Parse(idElement.GetRawText())
            : null;
        bool isRequest = id is not null;
        if (!message.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
            return isRequest ? Error(id, -32600, "Invalid request: no method") : null;   // a response from the client: nothing to do
        string method = methodElement.GetString()!;
        message.TryGetProperty("params", out var parameters);

        try
        {
            JsonObject? result = method switch
            {
                "initialize" => Initialize(parameters),
                "ping" => new JsonObject(),
                "tools/list" => ToolsList(),
                "tools/call" => ToolsCall(parameters),
                "resources/list" => new JsonObject { ["resources"] = new JsonArray() },
                "resources/templates/list" => new JsonObject { ["resourceTemplates"] = new JsonArray() },
                "prompts/list" => new JsonObject { ["prompts"] = new JsonArray() },
                _ => null,
            };
            if (!isRequest) return null;
            if (result is null) return Error(id, -32601, $"Method not found: {method}");
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (McpRequestException e)
        {
            return isRequest ? Error(id, e.Code, e.Message) : null;
        }
        catch (Exception e)
        {
            return isRequest ? Error(id, -32603, $"Internal error: {e.GetType().Name}: {e.Message}") : null;
        }
    }

    private sealed class McpRequestException : Exception
    {
        public McpRequestException(int code, string message) : base(message) => Code = code;
        public int Code { get; }
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private JsonObject Initialize(JsonElement parameters)
    {
        string version = SupportedVersions[0];
        if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("protocolVersion", out var v) && v.ValueKind == JsonValueKind.String)
        {
            string requested = v.GetString()!;
            if (Array.IndexOf(SupportedVersions, requested) >= 0) version = requested;
        }
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = Name, ["title"] = "Tedd.Commodore development tools", ["version"] = Version },
            ["instructions"] = Instructions,
        };
    }

    /// <summary>The tool list as the <c>tools/list</c> result.</summary>
    public JsonObject ToolsList()
    {
        var tools = new JsonArray();
        foreach (var tool in _host.Tools)
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
            });
        }
        return new JsonObject { ["tools"] = tools };
    }

    private JsonObject ToolsCall(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
            throw new McpRequestException(-32602, "tools/call needs params.name");
        JsonElement arguments = default;
        if (parameters.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object) arguments = a;
        return ToJson(_host.Call(nameElement.GetString()!, arguments));
    }

    /// <summary>A tool result as the <c>tools/call</c> result object.</summary>
    public static JsonObject ToJson(ToolResult result)
    {
        var content = new JsonArray();
        foreach (var item in result.Content)
        {
            if (item.Png is { } png)
                content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" });
            else
                content.Add(new JsonObject { ["type"] = "text", ["text"] = item.Text ?? "" });
        }
        return new JsonObject { ["content"] = content, ["isError"] = result.IsError };
    }
}
