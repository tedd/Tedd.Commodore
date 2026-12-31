using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace Tedd.Commodore.DevTools.Mcp;

/// <summary>
/// The MCP streamable HTTP transport, in its plain request/response form, on the loopback interface only:
/// <c>POST /mcp</c> takes a JSON-RPC message and answers with <c>application/json</c>. For clients without MCP
/// support there are two plain endpoints as well: <c>GET /tools</c> lists the tools and
/// <c>POST /tools/&lt;name&gt;</c> calls one with the JSON arguments in the body.
/// <para>
/// Only requests from this computer are served, and a request that carries an <c>Origin</c> header from another
/// site is refused, so a web page in a browser cannot drive the emulator.
/// </para>
/// </summary>
public sealed class HttpTransport : IDisposable
{
    private readonly McpServer _server;
    private HttpListener _listener = new();
    private Thread? _thread;
    private volatile bool _running;

    /// <summary>Creates the transport for <paramref name="server"/> on <c>http://localhost:port/</c>.</summary>
    public HttpTransport(McpServer server, int port)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        Port = port;
    }

    // Windows lets a normal user listen on "localhost" only; the numeric loopback address needs a URL
    // reservation there. Try both and fall back to localhost alone.
    private void StartListener()
    {
        try
        {
            _listener.Prefixes.Clear();
            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
        }
        catch (HttpListenerException)
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
        }
    }

    /// <summary>The TCP port.</summary>
    public int Port { get; }

    /// <summary>The address an MCP client connects to.</summary>
    public string Url => $"http://localhost:{Port}/mcp";

    /// <summary>Starts serving on a background thread.</summary>
    public void Start()
    {
        if (_running) return;
        StartListener();
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "c64dev MCP HTTP" };
        _thread.Start();
    }

    /// <summary>Serves on the calling thread until <see cref="Dispose"/> is called from another one.</summary>
    public void Run()
    {
        if (!_running)
        {
            StartListener();
            _running = true;
        }
        Loop();
    }

    private void Loop()
    {
        while (_running)
        {
            HttpListenerContext context;
            try
            {
                context = _listener.GetContext();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            // One request at a time is enough for a debugger, and it keeps the calls in order.
            try
            {
                Handle(context);
            }
            catch (Exception e)
            {
                try
                {
                    Respond(context, 500, "text/plain", e.GetType().Name + ": " + e.Message);
                }
                catch (Exception)
                {
                    // The client went away.
                }
            }
        }
    }

    private static bool OriginAllowed(string? origin)
    {
        if (string.IsNullOrEmpty(origin) || origin == "null") return string.IsNullOrEmpty(origin);
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return uri.IsLoopback;
    }

    private void Handle(HttpListenerContext context)
    {
        var request = context.Request;
        if (!request.IsLocal || !OriginAllowed(request.Headers["Origin"]))
        {
            Respond(context, 403, "text/plain", "Only requests from this computer are served.");
            return;
        }
        string path = request.Url?.AbsolutePath.TrimEnd('/') ?? "";
        string method = request.HttpMethod;

        if (path is "/mcp" or "")
        {
            if (method == "POST")
            {
                string body = ReadBody(request);
                string? response = _server.HandleMessage(body);
                if (response is null) Respond(context, 202, null, null);
                else Respond(context, 200, "application/json", response);
            }
            else if (method == "GET" && path == "")
            {
                Respond(context, 200, "text/plain", $"{_server.Name} {_server.Version}: MCP endpoint POST /mcp; plain endpoints GET /tools and POST /tools/<name>.\n");
            }
            else if (method == "DELETE")
            {
                Respond(context, 200, null, null);
            }
            else
            {
                context.Response.Headers["Allow"] = "POST";
                Respond(context, 405, "text/plain", "This server answers POST only (no server-initiated stream).");
            }
            return;
        }

        if (path == "/tools" && method == "GET")
        {
            Respond(context, 200, "application/json", _server.ToolsList().ToJsonString());
            return;
        }
        if (path.StartsWith("/tools/", StringComparison.Ordinal) && method == "POST")
        {
            string name = Uri.UnescapeDataString(path["/tools/".Length..]);
            var result = _server.Host.Call(name, ReadBody(request));
            JsonObject json = McpServer.ToJson(result);
            Respond(context, 200, "application/json", json.ToJsonString());
            return;
        }
        Respond(context, 404, "text/plain", "Not found. POST /mcp, GET /tools, POST /tools/<name>.");
    }

    private static string ReadBody(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void Respond(HttpListenerContext context, int status, string? contentType, string? body)
    {
        var response = context.Response;
        response.StatusCode = status;
        if (body is null)
        {
            response.ContentLength64 = 0;
            response.Close();
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        response.ContentType = contentType + "; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
        response.Close();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _running = false;
        try
        {
            if (_listener.IsListening) _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
