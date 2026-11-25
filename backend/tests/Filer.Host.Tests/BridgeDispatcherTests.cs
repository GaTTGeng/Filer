using System.Text.Json;
using Filer.Host.Bridge;

namespace Filer.Host.Tests;

public sealed class BridgeDispatcherTests
{
    [Fact]
    public async Task SystemPing_ReturnsPongAndNfsClientMetadata()
    {
        using var dispatcher = new BridgeDispatcher();

        var responseJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":"req-1","method":"system.ping"}
            """);

        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;
        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal("req-1", root.GetProperty("id").GetString());

        var result = root.GetProperty("result");
        Assert.True(result.GetProperty("pong").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("nfsClientVersion").GetString()));
        Assert.Contains(
            result.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()),
            cap => cap == "nfs.client.inproc");
    }

    [Fact]
    public async Task SystemEchoEvent_PublishesServerPushEvent()
    {
        using var dispatcher = new BridgeDispatcher();
        var receivedEvents = new List<string>();
        dispatcher.EventPublished += receivedEvents.Add;

        var responseJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":42,"method":"system.echoEvent","params":{"text":"hello-bridge"}}
            """);

        using var responseDoc = JsonDocument.Parse(responseJson);
        Assert.True(responseDoc.RootElement.GetProperty("result").GetProperty("published").GetBoolean());

        var evtJson = Assert.Single(receivedEvents);
        using var evtDoc = JsonDocument.Parse(evtJson);
        Assert.Equal("system.echo", evtDoc.RootElement.GetProperty("event").GetString());
        Assert.Equal("hello-bridge", evtDoc.RootElement.GetProperty("payload").GetProperty("text").GetString());
    }

    [Fact]
    public async Task WindowCommands_DelegateToControllerAndEmitStateChangedEvents()
    {
        var controller = new FakeWindowController();
        using var dispatcher = new BridgeDispatcher(controller);
        var publishedEvents = new List<string>();
        dispatcher.EventPublished += publishedEvents.Add;

        var maxJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":1,"method":"window.toggleMaximize"}
            """);
        using (var doc = JsonDocument.Parse(maxJson))
        {
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("isMaximized").GetBoolean());
        }

        await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":2,"method":"window.minimize"}""");
        await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":3,"method":"window.startDrag"}""");
        await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":4,"method":"window.close"}""");

        Assert.Equal(1, controller.MinimizeCalls);
        Assert.Equal(1, controller.ToggleMaximizeCalls);
        Assert.Equal(1, controller.StartDragCalls);
        Assert.Equal(1, controller.CloseCalls);
        Assert.Equal(2, publishedEvents.Count);

        using var firstEvent = JsonDocument.Parse(publishedEvents[0]);
        Assert.Equal("window.stateChanged", firstEvent.RootElement.GetProperty("event").GetString());
        Assert.True(firstEvent.RootElement.GetProperty("payload").GetProperty("isMaximized").GetBoolean());
    }

    [Fact]
    public async Task InvalidJsonAndUnknownMethod_ReturnStandardJsonRpcErrors()
    {
        using var dispatcher = new BridgeDispatcher();

        var parseErr = await dispatcher.DispatchJsonAsync("{not-json");
        using (var doc = JsonDocument.Parse(parseErr))
        {
            Assert.Equal(RpcErrorCodes.ParseError, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        var missingMethod = await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":"m1"}""");
        using (var doc = JsonDocument.Parse(missingMethod))
        {
            Assert.Equal(RpcErrorCodes.InvalidRequest, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        var notFound = await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":"m2","method":"does.not.exist"}""");
        using (var doc = JsonDocument.Parse(notFound))
        {
            Assert.Equal(RpcErrorCodes.MethodNotFound, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public async Task CustomHandler_BridgeExceptionPropagatesCodeAndData()
    {
        using var dispatcher = new BridgeDispatcher();
        dispatcher.Register("custom.fail", (_, _) =>
            throw new BridgeException(-32050, "Volume not found", new { volumeId = "nfs-1" }));

        var responseJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":"err-1","method":"custom.fail"}
            """);

        using var doc = JsonDocument.Parse(responseJson);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(-32050, error.GetProperty("code").GetInt32());
        Assert.Equal("Volume not found", error.GetProperty("message").GetString());
        Assert.Equal("nfs-1", error.GetProperty("data").GetProperty("volumeId").GetString());
    }

    private sealed class FakeWindowController : IWindowController
    {
        private WindowStateSnapshot _state = new(IsMaximized: false, IsMinimized: false, IsFocused: true);

        public int MinimizeCalls { get; private set; }
        public int ToggleMaximizeCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public int StartDragCalls { get; private set; }

        public event EventHandler<WindowStateSnapshot>? StateChanged;

        public WindowStateSnapshot GetState() => _state;

        public void Minimize()
        {
            MinimizeCalls++;
            _state = _state with { IsMinimized = true, IsFocused = false };
            StateChanged?.Invoke(this, _state);
        }

        public WindowStateSnapshot ToggleMaximize()
        {
            ToggleMaximizeCalls++;
            _state = _state with { IsMaximized = !_state.IsMaximized, IsMinimized = false };
            StateChanged?.Invoke(this, _state);
            return _state;
        }

        public void Close() => CloseCalls++;

        public void StartDrag() => StartDragCalls++;
    }
}
