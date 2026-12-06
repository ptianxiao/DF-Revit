using System.Net;
using System.Text;
using System.Text.Json;

namespace DFRevit.Bridge;

/// <summary>
/// The local server: POST /mcp for AI clients (MCP over Streamable HTTP, JSON responses only),
/// /bridge for the app and Rhino (WebSocket, see BridgeHub) and GET /health.
/// It listens on localhost only and refuses browser pages from any origin not on the list.
/// </summary>
public sealed class BridgeServer : IDisposable
{
    public const int DefaultPort = 48884;
    public const string Version = "0.1.0";

    private static readonly string[] ProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26"];

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _origins;
    private readonly ToolRegistry _tools;
    private readonly string _instructions;

    public BridgeHub Hub { get; }
    public int Port { get; }

    public BridgeServer(ToolRegistry tools, BridgeHub hub, int port, IEnumerable<string> allowedOrigins, string instructions)
    {
        _tools = tools;
        Hub = hub;
        Port = port;
        _instructions = instructions;
        _origins = new HashSet<string>(allowedOrigins.Select(o => o.TrimEnd('/')), StringComparer.OrdinalIgnoreCase);
        _listener.Prefixes.Add($"http://localhost:{port}/");
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var res = ctx.Response;
            // Browsers always send Origin on these requests; other programs have none.
            var origin = req.Headers["Origin"];
            if (origin is not null)
            {
                if (!_origins.Contains(origin))
                {
                    await WriteAsync(res, 403, new { error = $"Origin {origin} is not allowed." });
                    return;
                }
                res.Headers["Access-Control-Allow-Origin"] = origin;
                res.Headers["Vary"] = "Origin";
            }

            if (req.HttpMethod == "OPTIONS")
            {
                res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                res.Headers["Access-Control-Allow-Headers"] = "Content-Type, Accept, Mcp-Session-Id, MCP-Protocol-Version";
                res.Headers["Access-Control-Allow-Private-Network"] = "true";
                res.StatusCode = 204;
                res.Close();
                return;
            }

            switch (req.Url?.AbsolutePath.TrimEnd('/'))
            {
                case "/mcp" when req.HttpMethod == "POST":
                    await HandleMcpAsync(ctx, fromBrowser: origin is not null);
                    break;
                case "/mcp":
                    // This server opens no SSE stream and keeps no session, as the transport allows.
                    res.Headers["Allow"] = "POST";
                    res.StatusCode = 405;
                    res.Close();
                    break;
                case "/bridge" when req.IsWebSocketRequest:
                    var ws = await ctx.AcceptWebSocketAsync(null, TimeSpan.FromSeconds(30));
                    await Hub.ServeAsync(ws.WebSocket, req.QueryString["role"] != "rhino", _stop.Token);
                    break;
                case "/health" when req.HttpMethod == "GET":
                    await WriteAsync(res, 200, new { name = "df-revit-bridge", version = Version, appClients = Hub.AppCount, rhinoClients = Hub.ClientCount - Hub.AppCount });
                    break;
                default:
                    await WriteAsync(res, 404, new { error = "Not found." });
                    break;
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or IOException or OperationCanceledException)
        {
            // The client went away or Revit is shutting down.
        }
    }

    private async Task HandleMcpAsync(HttpListenerContext ctx, bool fromBrowser)
    {
        JsonDocument doc;
        try { doc = await JsonDocument.ParseAsync(ctx.Request.InputStream, cancellationToken: _stop.Token); }
        catch (JsonException)
        {
            await WriteAsync(ctx.Response, 400, RpcError(null, -32700, "The body is not valid JSON."));
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteAsync(ctx.Response, 400, RpcError(null, -32600, "Expected a single JSON-RPC message."));
                return;
            }

            // Notifications and responses need no answer.
            if (!root.TryGetProperty("method", out var methodEl) || !root.TryGetProperty("id", out var idEl))
            {
                ctx.Response.StatusCode = 202;
                ctx.Response.Close();
                return;
            }

            var id = idEl.Clone();
            var @params = root.TryGetProperty("params", out var p) ? p : default;
            object response;
            switch (methodEl.GetString())
            {
                case "initialize":
                    response = RpcResult(id, Initialize(@params));
                    break;
                case "ping":
                    response = RpcResult(id, new { });
                    break;
                case "tools/list":
                    response = RpcResult(id, new
                    {
                        tools = _tools.All.Where(t => t.AiVisible && !(fromBrowser && t.ProgramsOnly)).Select(t => new
                        {
                            name = t.Name,
                            description = t.Description,
                            inputSchema = t.InputSchema,
                            annotations = new { readOnlyHint = t.ReadOnly },
                        }),
                    });
                    break;
                case "tools/call":
                    response = await CallToolAsync(id, @params, fromBrowser);
                    break;
                default:
                    response = RpcError(id, -32601, $"Unknown method {methodEl.GetString()}.");
                    break;
            }
            await WriteAsync(ctx.Response, 200, response);
        }
    }

    private object Initialize(JsonElement @params)
    {
        var asked = @params.Str("protocolVersion");
        return new
        {
            protocolVersion = ProtocolVersions.Contains(asked) ? asked : ProtocolVersions[0],
            capabilities = new { tools = new { listChanged = false } },
            serverInfo = new { name = "df-revit-bridge", version = Version },
            instructions = _instructions,
        };
    }

    private async Task<object> CallToolAsync(JsonElement id, JsonElement @params, bool fromBrowser)
    {
        var name = @params.Str("name");
        var tool = name is null ? null : _tools.Find(name);
        if (tool is null || !tool.AiVisible || (fromBrowser && tool.ProgramsOnly)) return RpcError(id, -32602, $"Unknown tool {name}.");

        var args = @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("arguments", out var a) ? a : default;
        try
        {
            var result = await tool.Run(args, _stop.Token);
            return RpcResult(id, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(result, BridgeHub.Json) } } });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var message = e is ToolException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            return RpcResult(id, new { content = new[] { new { type = "text", text = message } }, isError = true });
        }
    }

    private static object RpcResult(JsonElement id, object result) => new { jsonrpc = "2.0", id, result };

    private static object RpcError(JsonElement? id, int code, string message) =>
        new { jsonrpc = "2.0", id, error = new { code, message } };

    private static async Task WriteAsync(HttpListenerResponse res, int status, object body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, BridgeHub.Json);
        res.StatusCode = status;
        res.ContentType = "application/json";
        res.ContentEncoding = Encoding.UTF8;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }
}
