using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using NfsSharp.Client;

namespace Filer.Host.Bridge;

public delegate Task<object?> RpcMethodHandler(JsonElement? parameters, CancellationToken cancellationToken);

public sealed class BridgeDispatcher : IDisposable
{
    private readonly ConcurrentDictionary<string, RpcMethodHandler> _handlers = new(StringComparer.Ordinal);
    private readonly IWindowController _windowController;
    private bool _disposed;

    public event Action<string>? EventPublished;

    public BridgeDispatcher(IWindowController? windowController = null)
    {
        _windowController = windowController ?? new NoOpWindowController();
        _windowController.StateChanged += OnWindowStateChanged;

        RegisterBuiltInHandlers();
    }

    public void Register(string method, RpcMethodHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[method] = handler;
    }

    public void PublishEvent(string eventName, object? payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        var envelope = new RpcEvent
        {
            Event = eventName,
            Payload = payload,
            TimestampUtc = DateTimeOffset.UtcNow,
        };

        var json = JsonSerializer.Serialize(envelope, BridgeJsonOptions.Default);
        EventPublished?.Invoke(json);
    }

    public async Task<string> DispatchJsonAsync(string rawJson, CancellationToken cancellationToken = default)
    {
        RpcRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<RpcRequest>(rawJson, BridgeJsonOptions.Default);
        }
        catch (JsonException ex)
        {
            return SerializeResponse(RpcResponse.Fail(null, RpcErrorCodes.ParseError, "Invalid JSON payload.", ex.Message));
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Method))
        {
            return SerializeResponse(RpcResponse.Fail(request?.Id, RpcErrorCodes.InvalidRequest, "Missing JSON-RPC method."));
        }

        var response = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        return SerializeResponse(response);
    }

    public async Task<RpcResponse> DispatchAsync(RpcRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_handlers.TryGetValue(request.Method, out var handler))
        {
            return RpcResponse.Fail(
                request.Id,
                RpcErrorCodes.MethodNotFound,
                $"RPC method '{request.Method}' was not found.");
        }

        try
        {
            var result = await handler(request.Params, cancellationToken).ConfigureAwait(false);
            return RpcResponse.Ok(request.Id, result);
        }
        catch (BridgeException ex)
        {
            return RpcResponse.Fail(request.Id, ex.Code, ex.Message, ex.ErrorData);
        }
        catch (OperationCanceledException)
        {
            return RpcResponse.Fail(request.Id, RpcErrorCodes.InternalError, "The RPC request was canceled.");
        }
        catch (Exception ex)
        {
            return RpcResponse.Fail(request.Id, RpcErrorCodes.InternalError, ex.Message);
        }
    }

    private void RegisterBuiltInHandlers()
    {
        Register("system.ping", (_, _) =>
        {
            var nfsVersion = typeof(NfsClient).Assembly.GetName().Version?.ToString() ?? "0.0.0";
            var bridgeVersion = typeof(BridgeDispatcher).Assembly.GetName().Version?.ToString() ?? "0.0.0";

            var result = new PingResult(
                Pong: true,
                ServerTimeUtc: DateTimeOffset.UtcNow,
                Runtime: RuntimeInformation.FrameworkDescription,
                HostPlatform: RuntimeInformation.OSDescription,
                NfsClientVersion: nfsVersion,
                BridgeVersion: bridgeVersion,
                Capabilities:
                [
                    "rpc.webmessage",
                    "rpc.http",
                    "events.push",
                    "stream.range",
                    "window.controls",
                    "nfs.client.inproc",
                ]);

            return Task.FromResult<object?>(result);
        });

        Register("system.echoEvent", (parameters, _) =>
        {
            object? payload = parameters.HasValue
                ? parameters.Value.Clone()
                : new { message = "pong-event" };

            PublishEvent("system.echo", payload);
            return Task.FromResult<object?>(new { published = true, @event = "system.echo" });
        });

        Register("window.getState", (_, _) =>
            Task.FromResult<object?>(_windowController.GetState()));

        Register("window.minimize", (_, _) =>
        {
            _windowController.Minimize();
            return Task.FromResult<object?>(_windowController.GetState());
        });

        Register("window.toggleMaximize", (_, _) =>
        {
            var state = _windowController.ToggleMaximize();
            return Task.FromResult<object?>(state);
        });

        Register("window.close", (_, _) =>
        {
            _windowController.Close();
            return Task.FromResult<object?>(new { closing = true });
        });

        Register("window.startDrag", (_, _) =>
        {
            _windowController.StartDrag();
            return Task.FromResult<object?>(new { dragging = true });
        });
    }

    private void OnWindowStateChanged(object? sender, WindowStateSnapshot state)
    {
        PublishEvent("window.stateChanged", state);
    }

    private static string SerializeResponse(RpcResponse response) =>
        JsonSerializer.Serialize(response, BridgeJsonOptions.Default);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _windowController.StateChanged -= OnWindowStateChanged;
    }
}
