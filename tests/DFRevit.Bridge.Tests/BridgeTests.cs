using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DFRevit.Bridge;
using Xunit;

public sealed class BridgeTests : IDisposable
{
    private const string AppOrigin = "http://localhost:5274";
    private readonly BridgeServer _server;
    private readonly HttpClient _http = new();
    private readonly string _base;

    public BridgeTests()
    {
        var tools = new ToolRegistry();
        var hub = new BridgeHub(tools);
        tools.Add(new Tool("echo", "Echoes", Schema.Object(), (a, _) => Task.FromResult<object?>(new { said = a.Str("text") })));
        tools.Add(new Tool("fail", "Fails", Schema.Object(), (_, _) => throw new ToolException("Nope")));
        tools.Add(new Tool("hidden", "Hidden from AI", Schema.Object(), (_, _) => Task.FromResult<object?>("secret"), AiVisible: false));
        tools.Add(new Tool("ask_app", "Calls the app", Schema.Object(), async (_, ct) => await hub.CallAppAsync("hello", new { n = 1 }, TimeSpan.FromSeconds(5), ct)));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        _server = new BridgeServer(tools, hub, port, [AppOrigin], "Test");
        _server.Start();
        _base = $"localhost:{port}";
    }

    public void Dispose()
    {
        _server.Dispose();
        _http.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Rpc(string json, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{_base}/mcp") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (origin is not null) request.Headers.Add("Origin", origin);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }

    private static string Call(string tool, string args = "{}") =>
        $$$"""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{args}}}}}""";

    [Fact]
    public async Task Initialize_echoes_a_supported_version_and_declares_tools()
    {
        var (_, body) = await Rpc("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""");
        var result = body.GetProperty("result");
        Assert.Equal(1, body.GetProperty("id").GetInt32());
        Assert.Equal("2025-06-18", result.GetProperty("protocolVersion").GetString());
        Assert.True(result.GetProperty("capabilities").TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task Initialize_answers_an_unknown_version_with_its_own()
    {
        var (_, body) = await Rpc("""{"jsonrpc":"2.0","id":"a","method":"initialize","params":{"protocolVersion":"1999-01-01"}}""");
        Assert.Equal("a", body.GetProperty("id").GetString());
        Assert.Equal("2025-11-25", body.GetProperty("result").GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public async Task A_notification_gets_202_and_no_body()
    {
        var (status, _) = await Rpc("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(HttpStatusCode.Accepted, status);
    }

    [Fact]
    public async Task Tools_list_leaves_out_tools_hidden_from_AI()
    {
        var (_, body) = await Rpc("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var names = body.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("echo", names);
        Assert.DoesNotContain("hidden", names);
    }

    [Fact]
    public async Task A_hidden_tool_cannot_be_called_over_MCP()
    {
        var (_, body) = await Rpc(Call("hidden"));
        Assert.Equal(-32602, body.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Tools_call_returns_text_content()
    {
        var (_, body) = await Rpc(Call("echo", """{"text":"hi"}"""));
        var text = body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Equal("""{"said":"hi"}""", text);
    }

    [Fact]
    public async Task A_failing_tool_reports_isError_rather_than_a_protocol_error()
    {
        var (_, body) = await Rpc(Call("fail"));
        var result = body.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal("Nope", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":3,"method":"nope"}""", -32601, HttpStatusCode.OK)]
    [InlineData("""{ not json""", -32700, HttpStatusCode.BadRequest)]
    [InlineData("""[1,2]""", -32600, HttpStatusCode.BadRequest)]
    public async Task Bad_requests_get_the_right_errors(string json, int code, HttpStatusCode status)
    {
        var (actual, body) = await Rpc(json);
        Assert.Equal(status, actual);
        Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task A_page_from_another_origin_is_refused_on_both_doors()
    {
        var (status, _) = await Rpc(Call("echo"), "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, status);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "https://evil.example");
        await Assert.ThrowsAsync<WebSocketException>(() => ws.ConnectAsync(new Uri($"ws://{_base}/bridge"), CancellationToken.None));
    }

    [Fact]
    public async Task The_app_origin_gets_CORS_headers()
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, $"http://{_base}/mcp");
        request.Headers.Add("Origin", AppOrigin);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(AppOrigin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Get_on_mcp_is_405_as_the_transport_allows()
    {
        var response = await _http.GetAsync($"http://{_base}/mcp");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    private async Task<ClientWebSocket> App()
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", AppOrigin);
        await ws.ConnectAsync(new Uri($"ws://{_base}/bridge"), CancellationToken.None);
        await WaitFor(() => _server.Hub.ClientCount == 1);
        return ws;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private static Task Send(WebSocket ws, string json) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> Receive(WebSocket ws)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[1 << 16];
        var part = await ws.ReceiveAsync(buffer, cts.Token);
        return JsonDocument.Parse(buffer.AsMemory(0, part.Count)).RootElement;
    }

    [Fact]
    public async Task The_app_can_call_tools_even_hidden_ones()
    {
        using var ws = await App();
        await Send(ws, """{"id":1,"tool":"hidden"}""");
        var reply = await Receive(ws);
        Assert.Equal(1, reply.GetProperty("id").GetInt32());
        Assert.Equal("secret", reply.GetProperty("result").GetString());
    }

    [Fact]
    public async Task The_app_hears_tool_errors_and_unknown_tools()
    {
        using var ws = await App();
        await Send(ws, """{"id":2,"tool":"fail"}""");
        Assert.Equal("Nope", (await Receive(ws)).GetProperty("error").GetString());
        await Send(ws, """{"id":3,"tool":"nothing"}""");
        Assert.Contains("Unknown tool", (await Receive(ws)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Broadcast_reaches_the_app()
    {
        using var ws = await App();
        _server.Hub.Broadcast("selectionChanged", new { ids = new[] { 5L } });
        var message = await Receive(ws);
        Assert.Equal("selectionChanged", message.GetProperty("event").GetString());
        Assert.Equal(5, message.GetProperty("data").GetProperty("ids")[0].GetInt64());
    }

    [Fact]
    public async Task An_AI_client_can_reach_the_app_and_get_its_answer()
    {
        using var ws = await App();
        var mcp = Rpc(Call("ask_app"));
        var call = await Receive(ws);
        Assert.Equal("hello", call.GetProperty("method").GetString());
        await Send(ws, $$$"""{"replyTo":"{{{call.GetProperty("callId").GetString()}}}","result":{"ok":true}}""");
        var (_, body) = await mcp;
        Assert.Equal("""{"ok":true}""", body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Calling_the_app_when_none_is_connected_says_so()
    {
        var (_, body) = await Rpc(Call("ask_app"));
        Assert.True(body.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("not connected", body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    private async Task<ClientWebSocket> Rhino()
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://{_base}/bridge?role=rhino"), CancellationToken.None);
        await WaitFor(() => _server.Hub.ClientCount >= 1);
        return ws;
    }

    [Fact]
    public async Task Rhino_calls_tools_and_hears_events_but_does_not_count_as_an_app()
    {
        using var ws = await Rhino();
        Assert.Equal(0, _server.Hub.AppCount);
        await Send(ws, """{"id":1,"tool":"hidden"}""");
        Assert.Equal("secret", (await Receive(ws)).GetProperty("result").GetString());
        _server.Hub.Broadcast("selectionChanged", new { ids = new[] { 5L } });
        Assert.Equal("selectionChanged", (await Receive(ws)).GetProperty("event").GetString());
    }

    [Fact]
    public async Task App_calls_go_to_the_app_even_when_Rhino_connected_last()
    {
        using var app = await App();
        using var rhino = await Rhino();
        await WaitFor(() => _server.Hub.ClientCount == 2);
        var mcp = Rpc(Call("ask_app"));
        var call = await Receive(app);
        await Send(app, $$$"""{"replyTo":"{{{call.GetProperty("callId").GetString()}}}","result":1}""");
        var (_, body) = await mcp;
        Assert.False(body.GetProperty("result").TryGetProperty("isError", out _));
    }

    [Fact]
    public async Task Calling_the_app_with_only_Rhino_connected_says_so()
    {
        using var ws = await Rhino();
        var (_, body) = await Rpc(Call("ask_app"));
        Assert.True(body.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task Apps_only_events_skip_Rhino()
    {
        using var app = await App();
        using var rhino = await Rhino();
        await WaitFor(() => _server.Hub.ClientCount == 2);
        _server.Hub.Broadcast("geometry", new { }, appsOnly: true);
        Assert.Equal("geometry", (await Receive(app)).GetProperty("event").GetString());
        _server.Hub.Broadcast("selectionChanged", new { });
        Assert.Equal("selectionChanged", (await Receive(rhino)).GetProperty("event").GetString());
    }

    [Fact]
    public async Task A_closing_tab_is_forgotten()
    {
        var ws = await App();
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await WaitFor(() => _server.Hub.ClientCount == 0);
    }
}
