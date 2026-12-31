using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tedd.Commodore.DevTools;

/// <summary>A failure a tool reports to its caller (bad argument, wrong machine state) rather than a bug.</summary>
public sealed class ToolException : Exception
{
    /// <summary>Creates the exception with the message shown to the caller.</summary>
    public ToolException(string message) : base(message) { }
}

/// <summary>One piece of a tool's answer: text, or a PNG image.</summary>
public readonly record struct ToolContent(string? Text, byte[]? Png);

/// <summary>What a tool returns: text and images, and whether it failed.</summary>
public sealed class ToolResult
{
    /// <summary>The pieces of the answer, in order.</summary>
    public List<ToolContent> Content { get; } = new();

    /// <summary>True when the tool could not do what was asked; the text says why.</summary>
    public bool IsError { get; init; }

    /// <summary>A text answer.</summary>
    public static ToolResult FromText(string text)
    {
        var r = new ToolResult();
        r.Content.Add(new ToolContent(text, null));
        return r;
    }

    /// <summary>A failed call.</summary>
    public static ToolResult Error(string message)
    {
        var r = new ToolResult { IsError = true };
        r.Content.Add(new ToolContent(message, null));
        return r;
    }

    /// <summary>Appends a PNG image.</summary>
    public ToolResult AddImage(byte[] png)
    {
        Content.Add(new ToolContent(null, png));
        return this;
    }

    /// <summary>All text pieces joined (for tests and plain-text callers).</summary>
    public string Text
    {
        get
        {
            var parts = new List<string>();
            foreach (var c in Content)
                if (c.Text is not null) parts.Add(c.Text);
            return string.Join("\n", parts);
        }
    }
}

/// <summary>One tool an agent can call: its name, what it does, its JSON Schema and its implementation.</summary>
public sealed class ToolDefinition
{
    /// <summary>Creates a tool.</summary>
    public ToolDefinition(string name, string description, JsonObject inputSchema, Func<ToolArgs, ToolResult> handler, bool exclusive = true)
    {
        Name = name;
        Description = description;
        InputSchema = inputSchema;
        Handler = handler;
        Exclusive = exclusive;
    }

    /// <summary>Tool name (snake_case).</summary>
    public string Name { get; }
    /// <summary>What the tool does, written for the agent that picks it.</summary>
    public string Description { get; }
    /// <summary>JSON Schema of the arguments object.</summary>
    public JsonObject InputSchema { get; }
    /// <summary>The implementation.</summary>
    public Func<ToolArgs, ToolResult> Handler { get; }
    /// <summary>True when the handler needs exclusive access to the machine (it then runs between frames).</summary>
    public bool Exclusive { get; }
}

/// <summary>Builds the JSON Schema of a tool's arguments.</summary>
public sealed class SchemaBuilder
{
    private readonly JsonObject _properties = new();
    private readonly JsonArray _required = new();

    private const string AddressNote = " Number, or a string: \"$C000\" / \"0xC000\" hex, \"%1010\" binary, decimal, or a symbol name.";

    private SchemaBuilder Add(string name, JsonObject schema, bool required)
    {
        _properties[name] = schema;
        if (required) _required.Add(name);
        return this;
    }

    /// <summary>An address or other integer that may be given as a number, as "$hex" text or as a symbol.</summary>
    public SchemaBuilder Address(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = new JsonArray("integer", "string"), ["description"] = description + AddressNote }, required);

    /// <summary>An integer.</summary>
    public SchemaBuilder Int(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = new JsonArray("integer", "string"), ["description"] = description }, required);

    /// <summary>A number with a fraction.</summary>
    public SchemaBuilder Number(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "number", ["description"] = description }, required);

    /// <summary>A string.</summary>
    public SchemaBuilder String(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "string", ["description"] = description }, required);

    /// <summary>A string limited to the given values.</summary>
    public SchemaBuilder Enum(string name, string description, string[] values, bool required = false)
    {
        var list = new JsonArray();
        foreach (var v in values) list.Add(v);
        return Add(name, new JsonObject { ["type"] = "string", ["enum"] = list, ["description"] = description }, required);
    }

    /// <summary>A boolean.</summary>
    public SchemaBuilder Bool(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "boolean", ["description"] = description }, required);

    /// <summary>An array of strings.</summary>
    public SchemaBuilder StringArray(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = description }, required);

    /// <summary>An array of integers (bytes).</summary>
    public SchemaBuilder IntArray(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = description }, required);

    /// <summary>The finished schema.</summary>
    public JsonObject Build()
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = _properties };
        if (_required.Count > 0) schema["required"] = _required;
        return schema;
    }
}

/// <summary>The arguments of one tool call, with the lenient number parsing agents need ("$C000", symbols).</summary>
public sealed class ToolArgs
{
    private readonly JsonElement _element;
    private readonly Func<string, int?> _symbols;

    /// <summary>Wraps the arguments object of a call. <paramref name="symbols"/> resolves symbol names to addresses.</summary>
    public ToolArgs(JsonElement element, Func<string, int?>? symbols = null)
    {
        _element = element;
        _symbols = symbols ?? (_ => null);
    }

    /// <summary>Arguments from JSON text (tests, command line).</summary>
    public static ToolArgs Parse(string json, Func<string, int?>? symbols = null)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return new ToolArgs(doc.RootElement.Clone(), symbols);
    }

    private bool TryGet(string name, out JsonElement value)
    {
        value = default;
        if (_element.ValueKind != JsonValueKind.Object) return false;
        if (!_element.TryGetProperty(name, out value)) return false;
        return value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    }

    /// <summary>True when the argument is present and not null.</summary>
    public bool Has(string name) => TryGet(name, out _);

    /// <summary>A string argument, or <paramref name="fallback"/>.</summary>
    public string? Str(string name, string? fallback = null)
    {
        if (!TryGet(name, out var v)) return fallback;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
    }

    /// <summary>A required string argument.</summary>
    public string RequiredStr(string name) => Str(name) ?? throw new ToolException($"Missing argument '{name}'");

    /// <summary>A boolean argument, or <paramref name="fallback"/>.</summary>
    public bool Bool(string name, bool fallback = false)
    {
        if (!TryGet(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.GetDouble() != 0,
            JsonValueKind.String => v.GetString() is "true" or "1" or "yes" or "on",
            _ => fallback,
        };
    }

    /// <summary>A boolean argument that may be absent.</summary>
    public bool? OptBool(string name) => Has(name) ? Bool(name) : null;

    /// <summary>An integer argument (number, "$hex", "0xhex", "%binary", decimal text or a symbol), or <paramref name="fallback"/>.</summary>
    public long Long(string name, long fallback)
    {
        if (!TryGet(name, out var v)) return fallback;
        return ToLong(name, v);
    }

    /// <summary>An integer argument, or <paramref name="fallback"/>.</summary>
    public int Int(string name, int fallback) => checked((int)Long(name, fallback));

    /// <summary>An integer argument that may be absent.</summary>
    public int? OptInt(string name) => Has(name) ? Int(name, 0) : null;

    /// <summary>A required integer argument.</summary>
    public int RequiredInt(string name)
    {
        if (!Has(name)) throw new ToolException($"Missing argument '{name}'");
        return Int(name, 0);
    }

    /// <summary>A double argument, or null.</summary>
    public double? OptDouble(string name)
    {
        if (!TryGet(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
        throw new ToolException($"Argument '{name}' is not a number");
    }

    /// <summary>The elements of an array argument (an empty list when absent).</summary>
    public IReadOnlyList<JsonElement> Array(string name)
    {
        var list = new List<JsonElement>();
        if (TryGet(name, out var v))
        {
            if (v.ValueKind != JsonValueKind.Array) throw new ToolException($"Argument '{name}' must be an array");
            foreach (var item in v.EnumerateArray()) list.Add(item);
        }
        return list;
    }

    /// <summary>An array argument as strings.</summary>
    public string[] Strings(string name)
    {
        var items = Array(name);
        var result = new string[items.Count];
        for (int i = 0; i < items.Count; i++)
            result[i] = items[i].ValueKind == JsonValueKind.String ? items[i].GetString()! : items[i].GetRawText();
        return result;
    }

    /// <summary>An array argument as bytes.</summary>
    public byte[] ByteArray(string name)
    {
        var items = Array(name);
        var result = new byte[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            long v = ToLong(name, items[i]);
            if (v is < 0 or > 255) throw new ToolException($"'{name}' element {i} is not a byte: {v}");
            result[i] = (byte)v;
        }
        return result;
    }

    private long ToLong(string name, JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Number:
                if (v.TryGetInt64(out long l)) return l;
                return (long)v.GetDouble();
            case JsonValueKind.True: return 1;
            case JsonValueKind.False: return 0;
            case JsonValueKind.String:
                return ParseNumber(v.GetString()!, _symbols) ?? throw new ToolException($"Argument '{name}': cannot understand '{v.GetString()}' (use a number, \"$hex\", or a known symbol)");
            default:
                throw new ToolException($"Argument '{name}' must be a number");
        }
    }

    /// <summary>Parses "$C000", "0xC000", "%1010", "49152" or a symbol name; null when it is none of them.</summary>
    public static long? ParseNumber(string text, Func<string, int?>? symbols = null)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        // A sum of terms: "table+3", "$C000-1", "label+$10".
        int op = text.LastIndexOfAny(new[] { '+', '-' });
        if (op > 0)
        {
            long? left = ParseNumber(text[..op], symbols);
            long? right = ParseNumber(text[(op + 1)..], symbols);
            if (left is null || right is null) return null;
            return text[op] == '+' ? left + right : left - right;
        }
        bool negative = false;
        string t = text;
        if (t[0] == '-')
        {
            negative = true;
            t = t[1..];
        }
        long? value = null;
        if (t.StartsWith('$'))
        {
            if (long.TryParse(t.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long h)) value = h;
        }
        else if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(t.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long h)) value = h;
        }
        else if (t.StartsWith('%'))
        {
            try { value = Convert.ToInt64(t[1..], 2); }
            catch (Exception) { value = null; }
        }
        else if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out long d))
        {
            value = d;
        }
        if (value is null)
        {
            int? symbol = symbols?.Invoke(text);
            return symbol;
        }
        return negative ? -value : value;
    }
}
