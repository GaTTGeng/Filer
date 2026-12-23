using System.Net;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Diagnostics;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Filer.Host.Storage.Local;

namespace Filer.Host.Tests;

public sealed class OperationDiagnosticsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("filer-operation-log-").FullName;
    private FilerLogHost Logger() => FilerLogHost.CreateRollingFile(new RollingFileLoggerOptions { LogDirectory = _directory });

    [Fact]
    public void EveryBuiltInCommandIsRepresentableInTheFeedbackTimeline()
    {
        using var dispatcher = new BridgeDispatcher();
        dispatcher.Register("private-name", (_, _) => Task.FromResult<object?>(null));
        Assert.DoesNotContain("private-name", dispatcher.BuiltInMethods);
        Assert.Contains("diagnostics.submitFeedback", dispatcher.BuiltInMethods);
        Assert.All(dispatcher.BuiltInMethods, method => Assert.Equal(method, FeedbackFields.Safe("operation", method)));
    }

    [Fact]
    public void FeedbackPreservesManagedCloudStageAndDropsUnexpectedValues()
    {
        using var host = Logger();
        var logger = host.CreateLogger<CloudVolumeManager>();
        OperationLog.Write(logger, "cloud_authorization", "cloud.signInAndMount", "authorization_start",
            "start", provider: "quark", target: "managed_gateway");
        OperationLog.Write(logger, "cloud_authorization", "quarkyun", "callback_validation",
            "failure", provider: "quarkyun", errorType: "nonce_mismatch", route: "quarkyun");
        OperationLog.Write(logger, "cloud_authorization", "cloud.signInAndMount", "token_exchange",
            "failure", provider: "private@example.invalid", errorType: "Bearer test-secret",
            route: "https://private.invalid/?nonce=test-secret", target: "/private-folder");

        var entries = host.GetFeedbackContext();
        Assert.Collection(entries,
            start =>
            {
                Assert.Equal("cloud_authorization", start.Event);
                Assert.Equal("authorization_start", start.Stage);
                Assert.Equal("start", start.Outcome);
                Assert.Equal("quark", start.Provider);
                Assert.Equal("managed_gateway", start.Target);
            },
            callback =>
            {
                Assert.Equal("quarkyun", callback.Operation);
                Assert.Equal("quarkyun", callback.Provider);
                Assert.Equal("quarkyun", callback.Route);
                Assert.Equal("callback_validation", callback.Stage);
                Assert.Equal("nonce_mismatch", callback.Error);
            },
            unexpected =>
            {
                Assert.Null(unexpected.Provider);
                Assert.Null(unexpected.Error);
                Assert.Null(unexpected.Route);
                Assert.Null(unexpected.Target);
            });
    }

    [Theory]
    [InlineData("status", "response", "http", 502, "IoError")]
    [InlineData("tls", "tls", "tls", null, "NetworkUnreachable")]
    [InlineData("timeout", "request", "timeout", null, "NetworkTimeout")]
    [InlineData("xml", "decode", "decode", 207, "InvalidOperation")]
    public async Task DirectoryFailurePreservesWebDavStageAndTraceWithoutRequestData(
        string scenario, string stage, string error, int? status, string storageError)
    {
        using var host = Logger();
        using var dispatcher = new BridgeDispatcher(logHost: host);
        using var http = new HttpClient(new DavFailure(scenario));
        var config = new CloudMountConfigDto { Endpoint = "https://private.invalid/dav/" };
        using var client = new WebDavClient("private-volume", config,
            new CloudCredentialPayload { BearerToken = "private-bearer", PresetId = "builtin-gateway" },
            http, host.CreateLogger<WebDavClient>());
        using var provider = new WebDavStorageProvider("private-volume", "private-account",
            CloudWebDavGatewayService.ManagedCredentialKey, config, client, 0, 0);
        dispatcher.StorageRegistry.Register(provider);

        var response = await dispatcher.DispatchJsonAsync("""
            {"method":"storage.listDirectory","id":"private-id","params":{"volumeId":"private-volume","path":"/private-folder"}}
            """);
        using var json = JsonDocument.Parse(response);
        Assert.True(json.RootElement.TryGetProperty("error", out _));
        var entries = host.GetFeedbackContext();
        var network = Assert.Single(entries, e => e.Event == "webdav" && e.Outcome == "failure");
        var bridge = Assert.Single(entries, e => e.Event == "storage_failed");
        Assert.Equal("propfind", network.Operation);
        Assert.Equal("gateway", network.Provider);
        Assert.Equal(stage, network.Stage);
        Assert.Equal(error, network.Error);
        Assert.Equal(status, network.HttpStatus);
        Assert.InRange(network.ElapsedMs!.Value, 0, 600000);
        Assert.Equal("storage.listDirectory", bridge.Operation);
        Assert.Equal("gateway", bridge.Provider);
        Assert.Equal(storageError, bridge.Error);
        Assert.NotNull(network.Trace);
        Assert.Equal(network.Trace, bridge.Trace);
        Assert.Null(OperationLog.CurrentId);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(entries));
        Assert.DoesNotContain("private-", File.ReadAllText(host.GetDiagnostics().CurrentLogFilePath!));
    }

    [Fact]
    public async Task DispatcherCoversFeaturesAndSamplesOnlySuccessfulPolls()
    {
        using var host = Logger();
        using var dispatcher = new BridgeDispatcher(logHost: host);
        dispatcher.StorageRegistry.Register(new LocalStorageProvider(new LocalDriveSnapshot
        {
            VolumeId = "private-drive", RootNativePath = _directory, IsReady = true,
        }));
        var request = new RpcRequest
        {
            Method = "storage.search",
            Params = JsonSerializer.SerializeToElement(new { query = "private-query", volumeId = "private-drive" }),
        };
        Assert.Null((await dispatcher.DispatchAsync(request)).Error);
        foreach (var method in new[] { "config.get", "transfer.list", "window.getState", "app.getUpdateStatus", "cloud.getProviders" })
            Assert.Null((await dispatcher.DispatchAsync(new RpcRequest { Method = method })).Error);
        for (var i = 0; i < 10; i++)
            await dispatcher.DispatchJsonAsync("""{"method":"system.ping"}""");

        dispatcher.Register("private-method", (_, _) => throw new InvalidOperationException("private-detail"));
        await dispatcher.DispatchJsonAsync("""{"method":"private-method"}""");
        await dispatcher.DispatchJsonAsync("""{"method":"private-unknown"}""");
        await dispatcher.DispatchJsonAsync("""{"method":"nfs.reconnect"}""");
        await dispatcher.DispatchJsonAsync("""{"method":"transfer.get"}""");
        await dispatcher.DispatchJsonAsync("""{"method":"transfer.get"}""");
        await dispatcher.DispatchJsonAsync("""{"method":{{""");

        var events = host.GetFeedbackContext();
        Assert.Single(events, e => e.Operation == "system.ping");
        Assert.Equal(2, events.Count(e => e.Operation == "transfer.get" && e.Outcome == "failure"));
        Assert.Contains(events, e => e.Operation == "storage.search" && e.Provider == "local" && e.Outcome == "success");
        Assert.Contains(events, e => e.Operation == "nfs.reconnect" && e.Provider == "nfs" && e.Error == "invalid_params");
        Assert.Contains(events, e => e.Stage == "parse" && e.Error == "JsonException");
        Assert.Contains(events, e => e.Operation == "unknown" && e.Error == "InvalidOperationException");
        Assert.Contains(events, e => e.Operation == "unknown" && e.Error == "not_found");
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(events));
        Assert.DoesNotContain("private-", File.ReadAllText(host.GetDiagnostics().CurrentLogFilePath!));
    }

    [Theory]
    [InlineData("react.ErrorBoundary", "TypeError", "react", "TypeError")]
    [InlineData("window.onerror", "SyntaxError", "window", "SyntaxError")]
    [InlineData("window.unhandledrejection", "AbortError", "promise", "AbortError")]
    [InlineData("private-source", "private-error", "frontend", "Other")]
    public async Task FrontendDiagnosticAcceptsOnlyKnownSourcesAndErrorKinds(
        string source, string errorKind, string target, string expected)
    {
        using var host = Logger();
        using var dispatcher = new BridgeDispatcher(logHost: host);
        await dispatcher.DispatchAsync(new RpcRequest
        {
            Method = "diagnostics.reportClientError",
            Params = JsonSerializer.SerializeToElement(new { source, errorKind, message = "private-message", stack = "private-stack" }),
        });
        var events = host.GetFeedbackContext();
        var entry = Assert.Single(events, e => e.Event == "frontend_failure");
        Assert.Equal(expected, entry.Error);
        Assert.Equal(target, entry.Target);
        Assert.Equal("frontend_runtime", entry.Stage);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(events));
    }

    [Fact]
    public async Task BrokerRejectsUnknownCredentialsWithoutEchoingTheHandle()
    {
        using var host = Logger();
        using var broker = new GoogleDriveTokenBroker(Config.AppConfigStore.CreateInMemory(),
            "https://private-relay.invalid", logger: host.CreateLogger<GoogleDriveTokenBroker>());
        using var local = new HttpClient(new HttpClientHandler { UseProxy = false });
        Assert.Contains("invalid_grant", await local.GetStringAsync($"{broker.RenewUrl}?refresh_ui=filer-gd:private-handle"));
        var entry = Assert.Single(host.GetFeedbackContext(), e => e.Event == "token_refresh");
        Assert.Equal("auth", entry.Error);
        Assert.Equal("refresh", entry.Operation);
        Assert.Equal("broker", entry.Target);
        Assert.DoesNotContain("private-", File.ReadAllText(host.GetDiagnostics().CurrentLogFilePath!));
    }

    [Fact]
    public void GatewayAcceptsOnlyClosedRecordsAndIsolatesChildTraceNumbers()
    {
        using var host = Logger();
        var logger = host.CreateLogger<CloudWebDavGatewayService>();
        var first = new GatewayDiagnostics(logger);
        const string response = "FILER_GATEWAY_V1 response list api proxy http 403 115 1";
        foreach (var bad in new[]
        {
            response + " private-header", "private-message " + response,
            response.Replace("api", "private-url"), response.Replace("list", "private-file"),
            response.Replace("proxy", "private-proxy"), response.Replace("http", "private-token"),
            response.Replace("403", "700"), response.Replace("115", "600001"), response + "x",
            response[..^1] + "0", response[..^1] + "2147483648", response + new string('x', 300),
        }) first.Observe(bad);
        first.Observe(response);
        first.Observe("FILER_GATEWAY_V1 driver list api proxy permission 403 116 1");
        new GatewayDiagnostics(logger).Observe("FILER_GATEWAY_V1 tls refresh broker unknown certificate 0 600000 1");
        var events = host.GetFeedbackContext();
        Assert.Equal(3, events.Count);
        Assert.Equal("gateway_request", events[0].Event);
        Assert.Equal("proxy", events[0].Route);
        Assert.Equal("api", events[0].Target);
        Assert.Equal(403, events[0].HttpStatus);
        Assert.Equal("permission", events[1].Error);
        Assert.Equal("driver", events[1].Stage);
        Assert.NotNull(events[0].Trace);
        Assert.Equal(events[0].Trace, events[1].Trace);
        Assert.NotEqual(events[1].Trace, events[2].Trace);
        Assert.Null(events[2].HttpStatus);
        Assert.Equal("certificate", events[2].Error);
        Assert.DoesNotContain("private-", File.ReadAllText(host.GetDiagnostics().CurrentLogFilePath!));
    }

    private sealed class DavFailure(string scenario) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            scenario switch
            {
                "tls" => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "private-tls"),
                "timeout" => throw new TaskCanceledException("private-timeout"),
                "xml" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent("private-xml") }),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("private-status") }),
            };
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
