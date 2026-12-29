using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Config;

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
    public async Task ModalBackdrop_FollowsOpenAndCloseWithoutChangingWindowState()
    {
        var controller = new FakeWindowController();
        using var dispatcher = new BridgeDispatcher(controller);
        var initial = controller.GetState();
        foreach (var visible in new[] { true, false })
        {
            var request = new { jsonrpc = "2.0", id = 1, method = "window.setModalBackdrop", @params = new { visible } };
            using var result = JsonDocument.Parse(await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(request)));
            Assert.True(result.RootElement.GetProperty("result").GetProperty("applied").GetBoolean());
            Assert.Equal(visible, controller.BackdropVisible);
            Assert.Equal(initial, controller.GetState());
        }
    }

    [Fact]
    public async Task TrayCommands_UseFrontendContractAndDoNotClaimUnsupportedNativeActions()
    {
        var controller = new FakeWindowController();
        using var dispatcher = new BridgeDispatcher(controller);
        async Task<JsonElement> Call(string method, string? parameters = null)
        {
            using var response = JsonDocument.Parse(await dispatcher.DispatchJsonAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\"" +
                (parameters is null ? "" : ",\"params\":" + parameters) + "}"));
            return response.RootElement.GetProperty("result").Clone();
        }

        var config = await Call("tray.syncConfig", """{"showTrayIcon":true,"closeAction":"exit","trayClickAction":"new_tab"}""");
        Assert.True(config.GetProperty("synced").GetBoolean());
        Assert.Equal("exit", controller.TrayConfig?.CloseAction);
        Assert.Equal("new_tab", controller.TrayConfig?.TrayClickAction);

        await Call("tray.syncMenu", """
            {"windowVisible":true,"activeTransferCount":2,"mountedRemoteVolumes":[{"id":"docs","name":"Docs","category":"cloud","mounted":true}]}
            """);
        Assert.Equal("docs", Assert.Single(controller.TrayMenu!.MountedRemoteVolumes!).Id);
        Assert.True((await Call("tray.showBalloon", """{"title":"Filer","message":"Updated","tone":"info"}"""))
            .GetProperty("shown").GetBoolean());
        Assert.True((await Call("tray.setAutoStart", """{"enabled":true}""")).GetProperty("enabled").GetBoolean());
        Assert.True((await Call("window.hideToTray")).GetProperty("hidden").GetBoolean());
        Assert.True((await Call("window.showFromTray")).GetProperty("isFocused").GetBoolean());
        Assert.True((await Call("window.quit")).GetProperty("closing").GetBoolean());
        Assert.Equal(1, controller.CloseCalls);

        using var headless = new BridgeDispatcher();
        using var result = JsonDocument.Parse(await headless.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"window.hideToTray"}"""));
        Assert.False(result.RootElement.GetProperty("result").GetProperty("hidden").GetBoolean());
    }

    [Fact]
    public async Task TrayPreferences_PartialRpcPatchesPersistAndExplicitNullResetsPrompt()
    {
        var store = AppConfigStore.CreateInMemory();
        using var dispatcher = new BridgeDispatcher(appConfigStore: store);
        await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":1,"method":"config.updateUi","params":{"tray":{"closeAction":"exit","startMinimizedToTray":true,"lastPromptedVersion":"1.4.0"}}}
            """);
        await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":2,"method":"config.updateUi","params":{"tray":{"showTrayBalloonNotifications":false}}}
            """);
        Assert.Equal("1.4.0", store.GetSnapshot().Ui.Tray.LastPromptedVersion);
        await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":3,"method":"config.updateUi","params":{"tray":{"lastPromptedVersion":null}}}
            """);
        var tray = store.GetSnapshot().Ui.Tray;
        Assert.Null(tray.LastPromptedVersion);
        Assert.True(tray.StartMinimizedToTray);
        Assert.False(tray.ShowTrayBalloonNotifications);
        Assert.Equal("exit", tray.CloseAction);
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

    private sealed class FakeWindowController : IWindowController, ITrayController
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

        public bool BackdropVisible { get; private set; }
        public void SetModalBackdrop(bool visible) => BackdropVisible = visible;

        public void StartDrag() => StartDragCalls++;
        public TrayPreferencesDto? TrayConfig { get; private set; }
        public TrayMenuSnapshot? TrayMenu { get; private set; }
        public bool HideToTray() => true;
        public WindowStateSnapshot ShowFromTray() => GetState();
        public void SyncConfig(TrayPreferencesDto preferences) => TrayConfig = preferences;
        public void SyncMenu(TrayMenuSnapshot snapshot) => TrayMenu = snapshot;
        public bool ShowBalloon(TrayBalloonRequest request) => request.Message is "Updated";
        public bool SetAutoStart(bool enabled) => enabled;
    }
}
