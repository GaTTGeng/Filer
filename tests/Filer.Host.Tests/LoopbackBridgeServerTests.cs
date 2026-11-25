using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Server;

namespace Filer.Host.Tests;

public sealed class LoopbackBridgeServerTests
{
    [Fact]
    public async Task HealthAndAuthorizedHttpRpc_WorkEndToEnd()
    {
        using var dispatcher = new BridgeDispatcher();
        await using var server = new LoopbackBridgeServer(dispatcher);
        server.Start();

        using var http = new HttpClient { BaseAddress = server.BaseUri };

        var health = await http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var unauthorized = await http.PostAsync(
            "/rpc",
            new StringContent("""{"jsonrpc":"2.0","id":1,"method":"system.ping"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var rpcRequest = new HttpRequestMessage(HttpMethod.Post, "/rpc")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":"http-1","method":"system.ping"}""", Encoding.UTF8, "application/json"),
        };
        rpcRequest.Headers.Add("X-Filer-Token", server.AuthToken);

        var rpcResponse = await http.SendAsync(rpcRequest);
        Assert.Equal(HttpStatusCode.OK, rpcResponse.StatusCode);

        var json = await rpcResponse.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("http-1", doc.RootElement.GetProperty("id").GetString());
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("pong").GetBoolean());
    }

    [Fact]
    public async Task WebSocket_HandlesRpcAndPushesServerEvents()
    {
        using var dispatcher = new BridgeDispatcher();
        await using var server = new LoopbackBridgeServer(dispatcher);
        server.Start();

        using var ws = new ClientWebSocket();
        var wsUri = new Uri($"{server.WebSocketUri}?token={Uri.EscapeDataString(server.AuthToken)}");
        await ws.ConnectAsync(wsUri, CancellationToken.None);

        var pingPayload = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":"ws-1","method":"system.ping"}""");
        await ws.SendAsync(pingPayload, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        var pingReply = await ReceiveTextAsync(ws);
        using (var doc = JsonDocument.Parse(pingReply))
        {
            Assert.Equal("ws-1", doc.RootElement.GetProperty("id").GetString());
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("pong").GetBoolean());
        }

        dispatcher.PublishEvent("system.heartbeat", new { seq = 7 });
        var pushedEvent = await ReceiveTextAsync(ws);
        using (var doc = JsonDocument.Parse(pushedEvent))
        {
            Assert.Equal("system.heartbeat", doc.RootElement.GetProperty("event").GetString());
            Assert.Equal(7, doc.RootElement.GetProperty("payload").GetProperty("seq").GetInt32());
        }

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task StreamEndpoint_SupportsFullAndRangeRequests()
    {
        using var dispatcher = new BridgeDispatcher();
        var registry = new StreamContentRegistry();
        var content = Encoding.UTF8.GetBytes("0123456789");

        var streamId = registry.Register(new StreamContentDescriptor(
            ContentType: "text/plain",
            Length: content.Length,
            FileName: "sample.txt",
            OpenStreamAsync: _ => Task.FromResult<Stream>(new MemoryStream(content, writable: false))));

        await using var server = new LoopbackBridgeServer(dispatcher, registry);
        server.Start();

        using var http = new HttpClient { BaseAddress = server.BaseUri };
        http.DefaultRequestHeaders.Add("X-Filer-Token", server.AuthToken);

        var fullResponse = await http.GetAsync($"/stream/{streamId}");
        Assert.Equal(HttpStatusCode.OK, fullResponse.StatusCode);
        Assert.Equal("0123456789", await fullResponse.Content.ReadAsStringAsync());

        using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, $"/stream/{streamId}");
        rangeRequest.Headers.Range = new RangeHeaderValue(2, 5);

        var partialResponse = await http.SendAsync(rangeRequest);
        Assert.Equal(HttpStatusCode.PartialContent, partialResponse.StatusCode);
        Assert.Equal("bytes 2-5/10", partialResponse.Content.Headers.ContentRange?.ToString());
        Assert.Equal("2345", await partialResponse.Content.ReadAsStringAsync());

        using var invalidRangeRequest = new HttpRequestMessage(HttpMethod.Get, $"/stream/{streamId}");
        invalidRangeRequest.Headers.Range = new RangeHeaderValue(50, 60);
        var invalidRangeResponse = await http.SendAsync(invalidRangeRequest);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalidRangeResponse.StatusCode);
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, CancellationToken.None);
            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
