using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace DFRevit.Bridge;

/// <summary>
/// The clients' side of the bridge, over one WebSocket per open browser tab or Rhino (which connects
/// with ?role=rhino). Rhino calls tools and hears events, but is not an "app": app_call and pushed
/// geometry stay with the browser tabs. All messages are JSON text:
///   app to Revit:   { id, tool, args }                then { id, result } or { id, error }
///   Revit to app:   { event, data }                   pushed as things change
///   Revit to app:   { callId, method, args }          then { replyTo: callId, result } or { replyTo, error }
/// </summary>
public sealed class BridgeHub(ToolRegistry tools)
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class Client(WebSocket socket, bool isApp)
    {
        public readonly WebSocket Socket = socket;
        public readonly bool IsApp = isApp;
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> Pending = new();
        public readonly long ConnectedAt = Environment.TickCount64;
    }

    private readonly ConcurrentDictionary<Guid, Client> _clients = new();
    private long _nextCall;

    /// <summary>Everyone connected, Rhino included.</summary>
    public int ClientCount => _clients.Count;

    /// <summary>The browser tabs.</summary>
    public int AppCount => _clients.Values.Count(c => c.IsApp);

    /// <summary>Tells every client, or only the apps; never blocks the caller, which may be Revit's own thread.</summary>
    public void Broadcast(string eventName, object? data, bool appsOnly = false)
    {
        var clients = _clients.Values.Where(c => c.IsApp || !appsOnly).ToArray();
        if (clients.Length == 0) return;
        _ = Task.Run(async () =>
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { @event = eventName, data }, Json);
            foreach (var c in clients) await SendAsync(c, bytes, CancellationToken.None);
        });
    }

    /// <summary>Asks the most recently connected app (the tab opened last) to run a method it registered.</summary>
    public async Task<JsonElement> CallAppAsync(string method, object? args, TimeSpan timeout, CancellationToken ct)
    {
        var client = _clients.Values.Where(c => c.IsApp).MaxBy(c => c.ConnectedAt)
            ?? throw new ToolException("The app is not connected. Open it with the Revit bridge enabled.");
        var callId = $"c{Interlocked.Increment(ref _nextCall)}";
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Pending[callId] = reply;
        try
        {
            await SendAsync(client, JsonSerializer.SerializeToUtf8Bytes(new { callId, method, args }, Json), ct);
            return await reply.Task.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            throw new ToolException($"The app did not answer '{method}' within {timeout.TotalSeconds:0} seconds.");
        }
        finally
        {
            client.Pending.TryRemove(callId, out _);
        }
    }

    internal async Task ServeAsync(WebSocket socket, bool isApp, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var client = new Client(socket, isApp);
        _clients[id] = client;
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var message = await ReceiveAsync(socket, ct);
                if (message is null) break;
                _ = HandleAsync(client, message, ct);
            }
            if (socket.State == WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The tab closed or Revit is shutting down.
        }
        finally
        {
            _clients.TryRemove(id, out _);
            foreach (var pending in client.Pending.Values) pending.TrySetException(new ToolException("The app disconnected."));
            socket.Dispose();
        }
    }

    private static async Task<byte[]?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, part.Count);
            if (message.Length > MaxMessageBytes)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Too large", ct);
                return null;
            }
            if (part.EndOfMessage) return message.ToArray();
        }
    }

    private async Task HandleAsync(Client client, byte[] bytes, CancellationToken ct)
    {
        object reply;
        JsonElement id = default;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ToolException("A message must be a JSON object.");

            if (root.TryGetProperty("replyTo", out var replyTo))
            {
                if (client.Pending.TryRemove(replyTo.GetString() ?? "", out var pending))
                {
                    if (root.TryGetProperty("error", out var err)) pending.TrySetException(new ToolException(err.GetString() ?? "The app reported an error."));
                    else pending.TrySetResult(root.TryGetProperty("result", out var r) ? r.Clone() : default);
                }
                return;
            }

            if (root.TryGetProperty("id", out var idValue)) id = idValue.Clone();
            var name = root.TryGetProperty("tool", out var t) ? t.GetString() : null;
            var tool = name is null ? null : tools.Find(name);
            if (tool is null || tool.ProgramsOnly) throw new ToolException($"Unknown tool '{name}'.");
            var args = root.TryGetProperty("args", out var a) ? a.Clone() : default;
            reply = new { id, result = await tool.Run(args, ct) };
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            reply = new { id, error = e is ToolException or JsonException ? e.Message : $"{e.GetType().Name}: {e.Message}" };
        }
        await SendAsync(client, JsonSerializer.SerializeToUtf8Bytes(reply, Json), ct);
    }

    private static async Task SendAsync(Client client, byte[] bytes, CancellationToken ct)
    {
        await client.SendLock.WaitAsync(ct);
        try
        {
            if (client.Socket.State == WebSocketState.Open)
                await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException)
        {
            // Its receive loop will notice and remove it.
        }
        finally
        {
            client.SendLock.Release();
        }
    }
}
