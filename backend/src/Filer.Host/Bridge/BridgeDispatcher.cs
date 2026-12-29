using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Filer.Host.Config;
using Filer.Host.Diagnostics;
using Filer.Host.Server;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;
using Filer.Host.Transfer;
using Filer.Host.Updates;
using Microsoft.Extensions.Logging;
using NfsSharp.Client;

namespace Filer.Host.Bridge;

public delegate Task<object?> RpcMethodHandler(JsonElement? parameters, CancellationToken cancellationToken);

public sealed class BridgeDispatcher : IDisposable
{
    private readonly ConcurrentDictionary<string, RpcMethodHandler> _handlers = new(StringComparer.Ordinal);
    internal IReadOnlySet<string> BuiltInMethods { get; }
    private readonly ConcurrentDictionary<string, long> _lastSample = new(StringComparer.Ordinal);
    private readonly IWindowController _windowController;
    private readonly StorageRegistry _storageRegistry;
    private readonly LocalVolumeManager? _localVolumeManager;
    private readonly NfsVolumeManager _nfsVolumeManager;
    private readonly CloudWebDavGatewayService _cloudGatewayService;
    private readonly CloudVolumeManager _cloudVolumeManager;
    private readonly ISystemFolderResolver? _systemFolderResolver;
    private readonly LocalDirectoryWatcherManager _directoryWatcherManager;
    private readonly ILocalShellFileOperations _shellFileOperations;
    private readonly IStreamContentRegistry _streamRegistry;
    private readonly FilePreviewService _filePreviewService;
    private readonly StorageSearchService _storageSearchService;
    private readonly TransferManager _transferManager;
    private readonly AppConfigStore _appConfigStore;
    private readonly PersistedPathResolver _persistedPathResolver;
    private readonly AppUpdateService _updateService;
    private readonly FilerLogHost _logHost;
    private readonly ILogger<BridgeDispatcher> _logger;
    private readonly ILogger _clientErrorLogger;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeSearches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activePreviews = new();
    private readonly bool _ownsDirectoryWatcherManager;
    private readonly bool _ownsNfsVolumeManager;
    private readonly bool _ownsCloudGatewayService;
    private readonly bool _ownsCloudVolumeManager;
    private readonly bool _ownsTransferManager;
    private readonly bool _ownsUpdateService;
    private bool _disposed;

    public event Action<string>? EventPublished;

    public StorageRegistry StorageRegistry => _storageRegistry;
    public NfsVolumeManager NfsVolumeManager => _nfsVolumeManager;
    public CloudWebDavGatewayService CloudGatewayService => _cloudGatewayService;
    public CloudVolumeManager CloudVolumeManager => _cloudVolumeManager;
    public LocalDirectoryWatcherManager DirectoryWatcherManager => _directoryWatcherManager;
    public IStreamContentRegistry StreamRegistry => _streamRegistry;
    public TransferManager TransferManager => _transferManager;
    public AppConfigStore AppConfigStore => _appConfigStore;
    public AppUpdateService UpdateService => _updateService;
    public FilerLogHost LogHost => _logHost;

    public BridgeDispatcher(
        IWindowController? windowController = null,
        StorageRegistry? storageRegistry = null,
        LocalVolumeManager? localVolumeManager = null,
        ISystemFolderResolver? systemFolderResolver = null,
        LocalDirectoryWatcherManager? directoryWatcherManager = null,
        ILocalShellFileOperations? shellFileOperations = null,
        IStreamContentRegistry? streamRegistry = null,
        NfsVolumeManager? nfsVolumeManager = null,
        TransferManager? transferManager = null,
        AppConfigStore? appConfigStore = null,
        FilerLogHost? logHost = null,
        AppUpdateService? updateService = null,
        CloudVolumeManager? cloudVolumeManager = null,
        IWebLoginBroker? webLoginBroker = null,
        CloudWebDavGatewayService? cloudGatewayService = null,
        IThumbnailEncoder? thumbnailEncoder = null)
    {
        _logHost = logHost ?? FilerLogHost.CreateNull();
        _logger = _logHost.CreateLogger<BridgeDispatcher>();
        _clientErrorLogger = _logHost.CreateLogger("Filer.Frontend");
        _windowController = windowController ?? new NoOpWindowController();
        _storageRegistry = storageRegistry ?? new StorageRegistry();
        _localVolumeManager = localVolumeManager;
        _ownsNfsVolumeManager = nfsVolumeManager is null;
        _nfsVolumeManager = nfsVolumeManager ?? new NfsVolumeManager(_storageRegistry, loggerFactory: _logHost.LoggerFactory);
        _systemFolderResolver = systemFolderResolver
            ?? (localVolumeManager is not null ? new SystemFolderResolver(localVolumeManager) : null);
        _ownsDirectoryWatcherManager = directoryWatcherManager is null;
        _directoryWatcherManager = directoryWatcherManager ?? new LocalDirectoryWatcherManager(_storageRegistry);
        _shellFileOperations = shellFileOperations ?? WindowsShellFileOperations.Instance;
        _streamRegistry = streamRegistry ?? new StreamContentRegistry();
        _filePreviewService = new FilePreviewService(_storageRegistry, _streamRegistry, thumbnailEncoder);
        _storageSearchService = new StorageSearchService(_storageRegistry);
        _ownsTransferManager = transferManager is null;
        _transferManager = transferManager ?? new TransferManager(_storageRegistry);
        _appConfigStore = appConfigStore ?? AppConfigStore.CreateInMemory();
        _ownsCloudGatewayService = cloudGatewayService is null;
        _cloudGatewayService = cloudGatewayService ?? new CloudWebDavGatewayService(
            _appConfigStore,
            logger: _logHost.CreateLogger<CloudWebDavGatewayService>());
        _ownsCloudVolumeManager = cloudVolumeManager is null;
        _cloudVolumeManager = cloudVolumeManager ?? new CloudVolumeManager(
            _storageRegistry,
            _appConfigStore,
            webLoginBroker: webLoginBroker,
            loggerFactory: _logHost.LoggerFactory,
            gatewayService: _cloudGatewayService);
        _persistedPathResolver = new PersistedPathResolver(_storageRegistry);
        _ownsUpdateService = updateService is null;
        _updateService = updateService ?? new AppUpdateService(
            _appConfigStore,
            new DefaultUpdateEnvironment(_windowController, logger: _logHost.CreateLogger<DefaultUpdateEnvironment>()),
            logger: _logHost.CreateLogger<AppUpdateService>(),
            transfers: _transferManager);
        _windowController.StateChanged += OnWindowStateChanged;
        _storageRegistry.VolumesChanged += OnStorageVolumesChanged;
        _nfsVolumeManager.ConnectionStateChanged += OnNfsConnectionStateChanged;
        _cloudGatewayService.StateChanged += OnCloudGatewayStateChanged;
        _cloudGatewayService.ProgressChanged += OnCloudGatewayProgressChanged;
        _cloudVolumeManager.ConnectionStateChanged += OnCloudConnectionStateChanged;
        _directoryWatcherManager.DirectoryChanged += OnDirectoryChanged;
        _transferManager.TaskUpdated += OnTransferTaskUpdated;
        _updateService.ProgressChanged += OnUpdateProgressChanged;

        RegisterBuiltInHandlers();
        // Register is public. Never log arbitrary caller-supplied method names, even if a plugin registered them.
        BuiltInMethods = _handlers.Keys.ToFrozenSet(StringComparer.Ordinal);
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
            OperationLog.Write(_logger, "rpc_failed", "unknown", "parse", "failure", errorType: "JsonException");
            return SerializeResponse(RpcResponse.Fail(null, RpcErrorCodes.ParseError, "Invalid JSON payload.", ex.Message));
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Method))
        {
            OperationLog.Write(_logger, "rpc_failed", "unknown", "parse", "failure", errorType: "invalid_request");
            return SerializeResponse(RpcResponse.Fail(request?.Id, RpcErrorCodes.InvalidRequest, "Missing JSON-RPC method."));
        }

        var response = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        return SerializeResponse(response);
    }

    public async Task<RpcResponse> DispatchAsync(RpcRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var trace = OperationLog.Begin();
        if (string.IsNullOrWhiteSpace(request.Method) || !_handlers.TryGetValue(request.Method, out var handler))
        {
            OperationLog.Write(_logger, "rpc_failed", "unknown", "dispatch", "failure", errorType: "not_found");
            return RpcResponse.Fail(
                request.Id,
                RpcErrorCodes.MethodNotFound,
                $"RPC method '{request.Method}' was not found.");
        }

        var operation = BuiltInMethods.Contains(request.Method) ? request.Method : "unknown";
        var stopwatch = Stopwatch.StartNew();
        string? provider = null;
        try { provider = GetProviderLabel(operation, request.Params); }
        catch (Exception) { /* Malformed metadata must not affect dispatch. */ }

        void Failed(string name, Exception ex)
        {
            var error = OperationLog.Failure(ex);
            var canceled = error is "canceled" or "Cancelled";
            OperationLog.Write(_logger, name, operation, "dispatch", canceled ? "canceled" : "failure",
                provider, error, (int?)(ex as HttpRequestException)?.StatusCode, stopwatch.ElapsedMilliseconds);
        }

        try
        {
            var result = await handler(request.Params, cancellationToken).ConfigureAwait(false);
            // Some operations deliberately return a failure as a result rather than throwing.
            var failed = result is UpdateCheckResult { Error.Length: > 0 } or CloudTestConnectionResult { Reachable: false };
            var slow = stopwatch.ElapsedMilliseconds >= 5_000;
            if (failed || slow || ShouldRecordSuccess(operation))
                OperationLog.Write(_logger, failed ? "rpc_failed" : slow ? "rpc_slow" : "rpc",
                    operation, "dispatch", failed ? "failure" : "success", provider,
                    failed ? "unknown" : null, elapsedMs: stopwatch.ElapsedMilliseconds);
            return RpcResponse.Ok(request.Id, result);
        }
        catch (BridgeException ex)
        {
            Failed("rpc_failed", ex);
            return RpcResponse.Fail(request.Id, ex.Code, ex.Message, ex.ErrorData);
        }
        catch (StorageException ex)
        {
            Failed("storage_failed", ex);
            return RpcResponse.Fail(request.Id, ex.RpcCode, ex.Message, ex.ToErrorPayload());
        }
        catch (OperationCanceledException ex)
        {
            Failed("rpc", ex);
            return RpcResponse.Fail(request.Id, RpcErrorCodes.Cancelled, "The RPC request was canceled.");
        }
        catch (Exception ex)
        {
            Failed("rpc_unhandled", ex);
            return RpcResponse.Fail(request.Id, RpcErrorCodes.InternalError, ex.Message);
        }
    }

    private bool ShouldRecordSuccess(string operation)
    {
        // Avoid evicting the useful failure window with identical background polls and thumbnail bursts.
        if (operation is not ("system.ping" or "window.getState" or "storage.getThumbnail" or "storage.releasePreview"
            or "storage.cancelPreview" or "storage.getNode" or "storage.listVolumes" or "transfer.list" or "transfer.get"
            or "config.updateWindowBounds" or "config.updateSession" or "cloud.gateway.status" or "app.getUpdateStatus"
            or "nfs.checkHealth" or "nfs.getVolumeStat" or "tray.syncConfig" or "tray.syncMenu")) return true;
        var now = Environment.TickCount64;
        if (!_lastSample.TryGetValue(operation, out var last)) return _lastSample.TryAdd(operation, now);
        return now - last >= 10_000 && _lastSample.TryUpdate(operation, now, last);
    }

    private string? GetProviderLabel(string operation, JsonElement? parameters)
    {
        if (operation.StartsWith("nfs.", StringComparison.Ordinal)) return "nfs";
        if (operation.StartsWith("shell.", StringComparison.Ordinal) || operation is "storage.refreshLocalVolumes"
            or "storage.listSystemFolders" or "storage.getRecycleBinInfo" or "storage.openRecycleBin"
            or "storage.emptyRecycleBin") return "local";
        if (operation.StartsWith("cloud.gateway.", StringComparison.Ordinal)) return "gateway";
        if (operation is "cloud.googleDriveStatus" or "cloud.signInAgain") return "google";
        if (operation.StartsWith("cloud.", StringComparison.Ordinal))
            return ReadString(parameters, "presetId") == GoogleDriveAuthorization.PresetId ? "google" : "cloud";
        if (!operation.StartsWith("storage.", StringComparison.Ordinal) &&
            !operation.StartsWith("transfer.", StringComparison.Ordinal)) return null;

        var volume = ReadString(parameters, "volumeId");
        if (volume is null && parameters is { ValueKind: JsonValueKind.Object } args &&
            args.TryGetProperty("source", out var source)) volume = ReadString(source, "volumeId");
        return ProviderOf(volume);

        static string? ReadString(JsonElement? args, string name) =>
            args is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private string? ProviderOf(string? volumeId)
    {
        if (volumeId is null || !_storageRegistry.TryGetProvider(volumeId, out var provider)) return null;
        return provider switch
        {
            WebDavStorageProvider { CredentialKey: CloudWebDavGatewayService.ManagedCredentialKey } => "gateway",
            WebDavStorageProvider => "webdav",
            NfsStorageProvider => "nfs",
            ICloudStorageProvider => "cloud",
            LocalStorageProvider => "local",
            _ => null,
        };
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
                    "storage.registry",
                    "storage.local.volumes",
                    "storage.systemFolders",
                    "storage.directoryWatch",
                    "storage.local.fileOps",
                    "storage.recycleBin",
                    "storage.preview",
                    "storage.local.shell",
                    "storage.nfs.discover",
                    "storage.nfs.mount",
                    "storage.nfs.browse",
                    "storage.nfs.posix",
                    "storage.nfs.fileOps",
                    "storage.nfs.preview",
                    "storage.nfs.health",
                    "storage.cloud",
                    "storage.cloud.webdav",
                    "storage.transfer",
                    "storage.search",
                    "app.config",
                    "app.credentials.dpapi",
                    "app.updater",
                    "diagnostics.logging",
                    "diagnostics.submitFeedback",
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

        Register("window.quit", (_, _) =>
        {
            _windowController.Close();
            return Task.FromResult<object?>(new { closing = true });
        });
        Register("window.hideToTray", (_, _) =>
        {
            var hidden = _windowController is ITrayController tray && tray.HideToTray();
            return Task.FromResult<object?>(new { hidden });
        });
        Register("window.showFromTray", (_, _) => Task.FromResult<object?>(
            _windowController is ITrayController tray ? tray.ShowFromTray() : _windowController.GetState()));
        Register("tray.syncConfig", (parameters, _) =>
        {
            var preferences = DeserializeRequiredParams<TrayPreferencesDto>(parameters, "tray.syncConfig");
            var tray = _windowController as ITrayController;
            tray?.SyncConfig(TrayPreferencesDto.Merge(preferences, null));
            return Task.FromResult<object?>(new { synced = tray is not null });
        });
        Register("tray.syncMenu", (parameters, _) =>
        {
            var snapshot = DeserializeRequiredParams<TrayMenuSnapshot>(parameters, "tray.syncMenu");
            var tray = _windowController as ITrayController;
            tray?.SyncMenu(snapshot);
            return Task.FromResult<object?>(new { synced = tray is not null });
        });
        Register("tray.showBalloon", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<TrayBalloonRequest>(parameters, "tray.showBalloon");
            var shown = _windowController is ITrayController tray && tray.ShowBalloon(request);
            return Task.FromResult<object?>(new { shown });
        });
        Register("tray.setAutoStart", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<TrayAutoStartRequest>(parameters, "tray.setAutoStart");
            var enabled = _windowController is ITrayController tray && tray.SetAutoStart(request.Enabled);
            return Task.FromResult<object?>(new { enabled });
        });

        Register("window.setModalBackdrop", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<ModalBackdropParams>(parameters, "window.setModalBackdrop");
            _windowController.SetModalBackdrop(request.Visible);
            return Task.FromResult<object?>(new { applied = true });
        });

        Register("window.startDrag", (_, _) =>
        {
            _windowController.StartDrag();
            return Task.FromResult<object?>(new { dragging = true });
        });

        RegisterStorageHandlers();
        RegisterConfigHandlers();
        RegisterDiagnosticsHandlers();
        RegisterUpdateHandlers();
    }

    private void RegisterStorageHandlers()
    {
        Register("storage.listVolumes", async (parameters, ct) =>
        {
            var request = DeserializeOptionalParams<ListVolumesParams>(parameters);
            // A listing can overlap the transition from a placeholder back to a live provider.
            // Include placeholders from both sides of the lookup, with live results taking priority.
            var before = _traySuspendedVolumes.Values.ToArray();
            var live = await _storageRegistry.ListVolumesAsync(request?.Category, ct).ConfigureAwait(false);
            var known = live.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            var restoredDuringList = before.Where(v => _storageRegistry.TryGetProvider(v.Id, out _));
            return live.Concat(_traySuspendedVolumes.Values.Concat(restoredDuringList)
                .Where(v => (request?.Category is null || v.Category == request.Category) && known.Add(v.Id)))
                .ToArray();
        });

        Register("storage.refreshLocalVolumes", async (_, ct) =>
        {
            _localVolumeManager?.RefreshVolumes();
            return await _storageRegistry.ListVolumesAsync(StorageCategory.Local, ct).ConfigureAwait(false);
        });

        Register("storage.listSystemFolders", (_, _) =>
        {
            var folders = _systemFolderResolver?.GetSystemFolders() ?? Array.Empty<SystemFolderDto>();
            return Task.FromResult<object?>(folders);
        });

        Register("storage.getVolume", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "storage.getVolume");
            return await _storageRegistry.GetVolumeInfoAsync(request.VolumeId, ct).ConfigureAwait(false);
        });

        Register("storage.listDirectory", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<ListDirectoryParams>(parameters, "storage.listDirectory");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            var options = new ListDirectoryOptions
            {
                IncludeHidden = request.IncludeHidden ?? true,
                ResolveSymlinks = request.ResolveSymlinks ?? true,
                BypassCache = request.BypassCache ?? false,
            };
            return await _storageRegistry.ListDirectoryAsync(address, options, ct).ConfigureAwait(false);
        });

        Register("storage.getNode", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<StorageAddressParams>(parameters, "storage.getNode");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            return await _storageRegistry.GetNodeAsync(address, ct).ConfigureAwait(false);
        });

        Register("storage.createDirectory", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<CreateDirectoryParams>(parameters, "storage.createDirectory");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            var options = new CreateDirectoryOptions
            {
                CreateParents = request.CreateParents ?? false,
                PosixMode = request.PosixMode,
            };
            return await _storageRegistry.CreateDirectoryAsync(address, options, ct).ConfigureAwait(false);
        });

        Register("storage.createFile", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<CreateFileParams>(parameters, "storage.createFile");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            var options = new CreateFileOptions
            {
                TemplateId = request.TemplateId,
                Overwrite = request.Overwrite ?? false,
                PosixMode = request.PosixMode,
            };
            return await _storageRegistry.CreateFileAsync(address, options, ct).ConfigureAwait(false);
        });

        Register("storage.move", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<MoveParams>(parameters, "storage.move");
            if (request.Source is null || request.Destination is null)
            {
                throw new BridgeException(
                    RpcErrorCodes.InvalidParams,
                    "Both 'source' and 'destination' addresses are required for 'storage.move'.");
            }

            var source = CreateAddressForVolume(request.Source.VolumeId, request.Source.Path);
            var destination = CreateAddressForVolume(request.Destination.VolumeId, request.Destination.Path);
            var conflict = request.ConflictResolution ?? ConflictResolution.Fail;
            return await _storageRegistry.MoveAsync(source, destination, conflict, ct).ConfigureAwait(false);
        });

        Register("storage.copy", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<MoveParams>(parameters, "storage.copy");
            if (request.Source is null || request.Destination is null)
            {
                throw new BridgeException(
                    RpcErrorCodes.InvalidParams,
                    "Both 'source' and 'destination' addresses are required for 'storage.copy'.");
            }

            var source = CreateAddressForVolume(request.Source.VolumeId, request.Source.Path);
            var destination = CreateAddressForVolume(request.Destination.VolumeId, request.Destination.Path);
            var conflict = request.ConflictResolution ?? ConflictResolution.Fail;
            return await _storageRegistry.CopyAsync(source, destination, conflict, ct).ConfigureAwait(false);
        });

        Register("storage.delete", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<DeleteParams>(parameters, "storage.delete");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            var options = new DeleteOptions
            {
                Recursive = request.Recursive ?? false,
                UseRecycleBin = request.UseRecycleBin ?? false,
            };
            await _storageRegistry.DeleteAsync(address, options, ct).ConfigureAwait(false);
            return new { deleted = true };
        });

        Register("storage.getRecycleBinInfo", (_, ct) =>
            Task.Run<object?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                return _shellFileOperations.GetRecycleBinInfo();
            }, ct));

        Register("shell.listRecycleBinItems", (_, ct) =>
            Task.Run<object?>(() => _shellFileOperations.ListRecycleBinItems(), ct));

        Register("shell.restoreRecycleBinItems", (parameters, ct) =>
            ChangeRecycleBinItemsAsync(parameters, restore: true, ct));
        Register("shell.deleteRecycleBinItems", (parameters, ct) =>
            ChangeRecycleBinItemsAsync(parameters, restore: false, ct));

        Register("storage.openRecycleBin", (_, ct) =>
            Task.Run<object?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                _shellFileOperations.OpenRecycleBin();
                return new { opened = true };
            }, ct));

        Register("storage.emptyRecycleBin", (_, ct) =>
            Task.Run<object?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                _shellFileOperations.EmptyRecycleBin();
                return new { emptied = true };
            }, ct));

        Register("storage.watchDirectory", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<WatchDirectoryParams>(parameters, "storage.watchDirectory");
            var address = StorageAddress.Create(request.VolumeId, request.Path);
            var result = _directoryWatcherManager.WatchDirectory(address, request.WatchKey);
            return Task.FromResult<object?>(result);
        });

        Register("storage.unwatchDirectory", (parameters, _) =>
        {
            var request = DeserializeOptionalParams<UnwatchDirectoryParams>(parameters);
            var key = string.IsNullOrWhiteSpace(request?.WatchKey)
                ? LocalDirectoryWatcherManager.DefaultWatchKey
                : request.WatchKey.Trim();
            var unwatched = _directoryWatcherManager.UnwatchDirectory(key);
            return Task.FromResult<object?>(new { unwatched, watchKey = key });
        });

        Register("storage.getPreview", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<GetPreviewParams>(parameters, "storage.getPreview");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            return await RunPreviewAsync(request.RequestId, ct, token =>
                _filePreviewService.GetPreviewAsync(address, request.MaxTextBytes, token, request.Inline)).ConfigureAwait(false);
        });

        Register("storage.getThumbnail", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<GetPreviewParams>(parameters, "storage.getThumbnail");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            return await RunPreviewAsync(request.RequestId, ct, token =>
                _filePreviewService.GetThumbnailAsync(address, token)).ConfigureAwait(false);
        });

        Register("storage.cancelPreview", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<CancelPreviewParams>(parameters, "storage.cancelPreview");
            var cancelled = CancelPreview(request.RequestId);
            return Task.FromResult<object?>(new { cancelled });
        });

        Register("storage.releasePreview", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<ReleasePreviewParams>(parameters, "storage.releasePreview");
            var released = _filePreviewService.ReleasePreview(request.StreamId);
            return Task.FromResult<object?>(new { released });
        });

        Register("storage.openWithDefaultApp", (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<StorageAddressParams>(parameters, "storage.openWithDefaultApp");
            var address = StorageAddress.Create(request.VolumeId, request.Path);
            var nativePath = ResolveLocalNativePath(address);
            return Task.Run<object?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                _shellFileOperations.OpenWithDefaultApp(nativePath);
                return new { opened = true, nativePath };
            }, ct);
        });

        Register("storage.revealInExplorer", (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<StorageAddressParams>(parameters, "storage.revealInExplorer");
            var address = StorageAddress.Create(request.VolumeId, request.Path);
            var nativePath = ResolveLocalNativePath(address);
            return Task.Run<object?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                _shellFileOperations.RevealInExplorer(nativePath);
                return new { revealed = true, nativePath };
            }, ct);
        });

        Register("storage.openDirectoryInExplorer", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<StorageAddressParams>(parameters, "storage.openDirectoryInExplorer");
            var address = CreateAddressForVolume(request.VolumeId, request.Path);
            var provider = _storageRegistry.GetProvider(address.VolumeId);
            string nativePath;
            CancellationToken mappingLifetime = default;
            if (provider is NfsStorageProvider nfs)
            {
                (nativePath, mappingLifetime) = await _nfsVolumeManager
                    .ResolveMappedDirectoryAsync(nfs, address.Path, ct).ConfigureAwait(false);
            }
            else if (provider is LocalStorageProvider local && local.CurrentSnapshot.IsReady)
            {
                nativePath = local.ToNativePath(address.Path);
            }
            else
            {
                throw new StorageException(StorageErrorCode.UnsupportedOperation,
                    "当前卷没有可用的 Windows 本地路径。", address.VolumeId, address.Path);
            }

            return await Task.Run(() =>
            {
                // I/O on a mapped drive may block. Recheck the lease and provider
                // after the probe; the same letter may now belong to another volume.
                if (provider is NfsStorageProvider &&
                    (!OperatingSystem.IsWindows() || mappingLifetime.IsCancellationRequested ||
                     !string.Equals(new DriveInfo(nativePath[..3]).DriveFormat,
                         ReadOnlyNfsDrive.FileSystemName, StringComparison.OrdinalIgnoreCase)))
                    throw new StorageException(StorageErrorCode.VolumeNotMounted,
                        "当前 Windows 盘符映射已失效。", address.VolumeId, address.Path);
                if (!Directory.Exists(WindowsLongPath.ToIoPath(nativePath)))
                    throw new StorageException(StorageErrorCode.PathNotFound,
                        "目录不存在或无法访问。", address.VolumeId, address.Path);
                ct.ThrowIfCancellationRequested();
                if (mappingLifetime.IsCancellationRequested || _storageRegistry.GetProvider(address.VolumeId) != provider)
                    throw new StorageException(StorageErrorCode.VolumeNotMounted,
                        "挂载已变化，请刷新后重试。", address.VolumeId, address.Path);

                _shellFileOperations.OpenDirectory(nativePath);
                return new { opened = true };
            }, ct).ConfigureAwait(false);
        });

        Register("storage.resolveNativePath", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<StorageAddressParams>(parameters, "storage.resolveNativePath");
            var address = StorageAddress.Create(request.VolumeId, request.Path);
            var nativePath = ResolveLocalNativePath(address);
            return Task.FromResult<object?>(new { nativePath });
        });

        Register("nfs.discoverExports", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<NfsDiscoverExportsRequest>(parameters, "nfs.discoverExports");
            return await _nfsVolumeManager.DiscoverExportsAsync(request, ct).ConfigureAwait(false);
        });

        Register("nfs.mount", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<NfsMountRequest>(parameters, "nfs.mount");
            if (request.Config is null)
            {
                throw new BridgeException(
                    RpcErrorCodes.InvalidParams,
                    "Missing required 'config' parameter for RPC method 'nfs.mount'.");
            }

            var mounted = await _nfsVolumeManager.MountAsync(request, ct).ConfigureAwait(false);
            if (mounted.NfsConfig is not null)
            {
                try
                {
                    _appConfigStore.UpsertSavedNfsMount(new SavedNfsMountDto
                    {
                        VolumeId = mounted.Id,
                        DisplayName = mounted.Name,
                        Config = mounted.NfsConfig,
                        AutoMount = true,
                        LastMountedAtUtc = DateTimeOffset.UtcNow,
                    });
                }
                catch
                {
                    // Best-effort persistence: never fail an already-completed NFS mount if config storage is unavailable.
                }
            }

            return mounted;
        });

        Register("nfs.unmount", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "nfs.unmount");
            return await EndTrayMountAsync(StoragePath.ValidateVolumeId(request.VolumeId), async suspended =>
            {
                var unmounted = suspended || await _nfsVolumeManager.UnmountAsync(request.VolumeId, ct).ConfigureAwait(false);
                if (unmounted)
                {
                    try
                    {
                        _appConfigStore.SetSavedNfsAutoMount(request.VolumeId, autoMount: false);
                    }
                    catch
                    {
                        // Best-effort persistence: never fail an already-completed NFS unmount if config storage is unavailable.
                    }
                }

                return new { unmounted, volumeId = request.VolumeId };
            }, ct).ConfigureAwait(false);
        });

        Register("nfs.mapDrive", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<NfsDriveParams>(parameters, "nfs.mapDrive");
            return await _nfsVolumeManager.SetDriveAsync(request.VolumeId, request.DriveLetter, true, ct, request.AllowWrite).ConfigureAwait(false);
        });

        Register("nfs.unmapDrive", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<NfsDriveParams>(parameters, "nfs.unmapDrive");
            return await _nfsVolumeManager.SetDriveAsync(request.VolumeId, request.DriveLetter, false, ct).ConfigureAwait(false);
        });

        Register("nfs.getVolumeStat", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "nfs.getVolumeStat");
            return await _nfsVolumeManager.GetVolumeStatAsync(request.VolumeId, ct).ConfigureAwait(false);
        });

        Register("nfs.getAcl", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<StorageAddressParams>(parameters, "nfs.getAcl");
            var address = StorageAddress.CreatePosix(request.VolumeId, request.Path);
            if (!_nfsVolumeManager.TryGetProvider(address.VolumeId, out var provider) || provider is null)
                throw new StorageException(StorageErrorCode.VolumeNotFound, "未找到已挂载的 NFS 卷。", address.VolumeId);
            return await provider.GetAclAsync(address.Path, ct).ConfigureAwait(false);
        });

        Register("nfs.setPosixMode", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<NfsSetPosixModeRequest>(parameters, "nfs.setPosixMode");
            return await _nfsVolumeManager.SetPosixModeAsync(request, ct).ConfigureAwait(false);
        });

        Register("nfs.resolveSymlink", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<StorageAddressParams>(parameters, "nfs.resolveSymlink");
            var address = StorageAddress.CreatePosix(request.VolumeId, request.Path);
            return await _nfsVolumeManager.ResolveSymlinkAsync(address.VolumeId, address.Path, ct).ConfigureAwait(false);
        });

        Register("nfs.reconnect", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "nfs.reconnect");
            StorageVolumeDto reconnected;
            if (_nfsVolumeManager.TryGetProvider(request.VolumeId, out _))
            {
                reconnected = await _nfsVolumeManager.ReconnectAsync(request.VolumeId, ct).ConfigureAwait(false);
            }
            else
            {
                // Fallback: remount directly from persisted SavedNfsMounts without losing saved configuration.
                var saved = _appConfigStore
                    .GetSnapshot()
                    .SavedNfsMounts
                    .FirstOrDefault(m => string.Equals(m.VolumeId, request.VolumeId, StringComparison.Ordinal));

                if (saved is null)
                {
                    throw new StorageException(
                        StorageErrorCode.VolumeNotFound,
                        $"未找到可重连的 NFS 存储卷 '{request.VolumeId}'。",
                        volumeId: request.VolumeId);
                }

                reconnected = await _nfsVolumeManager.MountAsync(new NfsMountRequest
                {
                    VolumeId = saved.VolumeId,
                    DisplayName = saved.DisplayName,
                    Config = saved.Config,
                }, ct).ConfigureAwait(false);
            }

            if (reconnected.NfsConfig is not null)
            {
                try
                {
                    _appConfigStore.UpsertSavedNfsMount(new SavedNfsMountDto
                    {
                        VolumeId = reconnected.Id,
                        DisplayName = reconnected.Name,
                        Config = reconnected.NfsConfig,
                        AutoMount = true,
                        LastMountedAtUtc = DateTimeOffset.UtcNow,
                    }, preserveSavedConfig: true);
                }
                catch
                {
                    // Best-effort persistence after successful reconnect.
                }
            }

            return reconnected;
        });

        Register("nfs.checkHealth", async (parameters, ct) =>
        {
            var request = DeserializeOptionalParams<OptionalVolumeIdParams>(parameters);
            return await _nfsVolumeManager.CheckHealthAsync(request?.VolumeId, ct).ConfigureAwait(false);
        });

        Register("cloud.getProviders", (_, _) =>
            Task.FromResult<object?>(_cloudVolumeManager.GetSupportedProviders()));

        Register("cloud.getPresets", (_, _) =>
            Task.FromResult<object?>(new
            {
                presets = _cloudVolumeManager.GetPresets(),
                webLoginSupported = _cloudVolumeManager.IsWebLoginSupported,
            }));

        Register("cloud.webLogin.start", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<CloudWebLoginRequest>(parameters, "cloud.webLogin.start");
            return await _cloudVolumeManager.StartWebLoginAsync(request, ct).ConfigureAwait(false);
        });

        Register("cloud.signInAndMount", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<CloudSignInParams>(parameters, "cloud.signInAndMount");
            var volume = await _cloudVolumeManager.SignInAndMountAsync(request.PresetId, ct).ConfigureAwait(false);
            return new { volume };
        });

        Register("cloud.googleDriveStatus", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<GoogleDriveStatusParams>(parameters, "cloud.googleDriveStatus");
            var status = await _cloudVolumeManager.GoogleDriveStatusAsync(request.VolumeId, request.Probe, ct)
                .ConfigureAwait(false);
            return new { status };
        });

        Register("cloud.signInAgain", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "cloud.signInAgain");
            var updated = await _cloudVolumeManager.SignInAgainAsync(request.VolumeId, ct).ConfigureAwait(false);
            return new { updated };
        });

        Register("cloud.testConnection", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<CloudTestConnectionRequest>(parameters, "cloud.testConnection");
            return await _cloudVolumeManager.TestConnectionAsync(request, ct).ConfigureAwait(false);
        });

        Register("cloud.mount", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<CloudMountRequest>(parameters, "cloud.mount");
            return await _cloudVolumeManager.MountAsync(request, ct).ConfigureAwait(false);
        });

        Register("cloud.unmount", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<CloudUnmountParams>(parameters, "cloud.unmount");
            return await EndTrayMountAsync(StoragePath.ValidateVolumeId(request.VolumeId), async suspended =>
            {
                var unmounted = await _cloudVolumeManager
                    .UnmountAsync(request.VolumeId, request.RemoveSaved ?? false, ct)
                    .ConfigureAwait(false);
                return new { unmounted = unmounted || suspended, volumeId = request.VolumeId };
            }, ct).ConfigureAwait(false);
        });

        Register("cloud.reconnect", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "cloud.reconnect");
            return await _cloudVolumeManager.ReconnectAsync(request.VolumeId, ct).ConfigureAwait(false);
        });

        Register("cloud.refreshQuota", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "cloud.refreshQuota");
            return await _cloudVolumeManager.RefreshQuotaAsync(request.VolumeId, ct).ConfigureAwait(false);
        });

        Register("cloud.gateway.status", (_, _) =>
            Task.FromResult<object?>(_cloudGatewayService.GetStatus()));

        Register("cloud.gateway.install", async (_, ct) =>
            await _cloudGatewayService.InstallAsync(ct).ConfigureAwait(false));

        Register("cloud.gateway.start", async (_, ct) =>
            await _cloudGatewayService.StartAsync(ct).ConfigureAwait(false));

        Register("cloud.gateway.stop", async (_, ct) =>
            await _cloudGatewayService.StopAsync(ct).ConfigureAwait(false));

        Register("cloud.gateway.ensureRunning", async (parameters, ct) =>
        {
            var request = DeserializeOptionalParams<CloudGatewayEnsureRequest>(parameters);
            return await _cloudGatewayService
                .EnsureRunningAsync(request?.AutoInstall ?? true, ct)
                .ConfigureAwait(false);
        });

        Register("cloud.gateway.updatePreferences", (parameters, _) =>
        {
            var patch = DeserializeRequiredParams<CloudGatewayPreferencesPatchDto>(parameters, "cloud.gateway.updatePreferences");
            return Task.FromResult<object?>(_cloudGatewayService.UpdatePreferences(patch));
        });

        Register("transfer.beginSubmission", (_, ct) => BeginTransferSubmissionAsync(ct));

        Register("transfer.endSubmission", (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<TransferSubmissionParams>(parameters, "transfer.endSubmission");
            bool removed;
            lock (_transferSubmissionLock) removed = _transferSubmissions.Remove(request.SubmissionId);
            if (removed && _suspendTrayMounts) _ = Task.Run(ReconcileTrayMountsAsync);
            return Task.FromResult<object?>(new { released = removed });
        });

        Register("transfer.enqueue", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<TransferEnqueueRequest>(parameters, "transfer.enqueue");
            if (request.Source is null || request.Destination is null)
            {
                throw new BridgeException(
                    RpcErrorCodes.InvalidParams,
                    "Both 'source' and 'destination' addresses are required for 'transfer.enqueue'.");
            }

            return await WithTrayMountGateAsync(() => _transferManager.EnqueueAsync(request, ct), ct).ConfigureAwait(false);
        });

        Register("transfer.list", (_, _) =>
            Task.FromResult<object?>(_transferManager.ListTasks()));

        Register("transfer.get", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<TransferTaskIdParams>(parameters, "transfer.get");
            return Task.FromResult<object?>(_transferManager.GetTask(request.TaskId));
        });

        Register("transfer.cancel", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<TransferTaskIdParams>(parameters, "transfer.cancel");
            return Task.FromResult<object?>(_transferManager.Cancel(request.TaskId));
        });

        Register("transfer.retry", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<TransferRetryParams>(parameters, "transfer.retry");
            return await WithTrayMountGateAsync(
                () => _transferManager.RetryAsync(request.TaskId, request.ConflictResolution, ct), ct).ConfigureAwait(false);
        });

        Register("transfer.clearCompleted", (parameters, _) =>
        {
            var request = DeserializeOptionalParams<TransferClearParams>(parameters);
            var cleared = _transferManager.ClearCompleted(request?.IncludeFailedAndCancelled ?? false);
            return Task.FromResult<object?>(new { cleared });
        });

        Register("storage.search", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<StorageSearchRequest>(parameters, "storage.search");
            var searchId = string.IsNullOrWhiteSpace(request.SearchId)
                ? null
                : request.SearchId.Trim();

            if (searchId is null)
            {
                return await _storageSearchService.SearchAsync(request, ct).ConfigureAwait(false);
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (_activeSearches.TryRemove(searchId, out var existingCts))
            {
                try
                {
                    existingCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            _activeSearches[searchId] = linkedCts;
            try
            {
                return await _storageSearchService.SearchAsync(request, linkedCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _activeSearches.TryRemove(new KeyValuePair<string, CancellationTokenSource>(searchId, linkedCts));
            }
        });

        Register("storage.cancelSearch", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<CancelSearchParams>(parameters, "storage.cancelSearch");
            var searchId = request.SearchId?.Trim();
            var cancelled = false;
            if (!string.IsNullOrEmpty(searchId) &&
                _activeSearches.TryRemove(searchId, out var cts))
            {
                try
                {
                    cts.Cancel();
                    cancelled = true;
                }
                catch (ObjectDisposedException)
                {
                }
            }

            return Task.FromResult<object?>(new { cancelled, searchId = searchId ?? string.Empty });
        });
    }

    private void RegisterConfigHandlers()
    {
        Register("config.get", (_, _) =>
            Task.FromResult<object?>(_appConfigStore.GetSnapshot()));

        Register("config.updateUi", (parameters, _) =>
        {
            var patch = DeserializeRequiredParams<UiPreferencesPatchDto>(parameters, "config.updateUi");
            return Task.FromResult<object?>(_appConfigStore.UpdateUiPreferences(patch));
        });

        Register("config.updateUpdates", (parameters, _) =>
        {
            var patch = DeserializeRequiredParams<UpdatePreferencesPatchDto>(parameters, "config.updateUpdates");
            return Task.FromResult<object?>(_updateService.UpdatePreferences(patch));
        });

        Register("config.saveNfsMount", (parameters, _) =>
        {
            var mount = DeserializeRequiredParams<SavedNfsMountDto>(parameters, "config.saveNfsMount");
            try
            {
                // Validate offline edits like a mount, without opening a network session.
                var config = NfsConfigValidator.NormalizeAndValidate(
                    mount.Config, requireExportPath: true, volumeId: mount.VolumeId);
                return Task.FromResult<object?>(_appConfigStore.UpsertSavedNfsMount(mount with { Config = config }));
            }
            catch (ArgumentException ex)
            {
                throw new BridgeException(RpcErrorCodes.InvalidParams, ex.Message);
            }
        });

        Register("config.removeNfsMount", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "config.removeNfsMount");
            return await EndTrayMountAsync(StoragePath.ValidateVolumeId(request.VolumeId), _ =>
                Task.FromResult<object?>(new { removed = _appConfigStore.RemoveSavedNfsMount(request.VolumeId), volumeId = request.VolumeId }),
                ct).ConfigureAwait(false);
        });

        Register("config.saveCloudMount", (parameters, _) =>
        {
            var mount = DeserializeRequiredParams<SavedCloudMountDto>(parameters, "config.saveCloudMount");
            try
            {
                return Task.FromResult<object?>(_appConfigStore.UpsertSavedCloudMount(mount));
            }
            catch (ArgumentException ex)
            {
                throw new BridgeException(RpcErrorCodes.InvalidParams, ex.Message);
            }
        });

        Register("config.removeCloudMount", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<VolumeIdParams>(parameters, "config.removeCloudMount");
            return await EndTrayMountAsync(StoragePath.ValidateVolumeId(request.VolumeId), async _ =>
            {
                var removed = await _cloudVolumeManager.UnmountAsync(request.VolumeId, removeSaved: true, ct).ConfigureAwait(false);
                return new { removed, volumeId = request.VolumeId };
            }, ct).ConfigureAwait(false);
        });

        Register("config.setFavorites", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<PersistedEntriesParams>(parameters, "config.setFavorites");
            return Task.FromResult<object?>(_appConfigStore.SetFavorites(request.Entries ?? Array.Empty<PersistedPathEntryDto>()));
        });

        Register("config.setRecents", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<PersistedEntriesParams>(parameters, "config.setRecents");
            return Task.FromResult<object?>(_appConfigStore.SetRecents(request.Entries ?? Array.Empty<PersistedPathEntryDto>()));
        });

        Register("config.updateSession", (parameters, _) =>
        {
            var session = DeserializeRequiredParams<SessionStateDto>(parameters, "config.updateSession");
            return Task.FromResult<object?>(_appConfigStore.UpdateSession(session));
        });

        Register("config.updateWindowBounds", (parameters, _) =>
        {
            var bounds = DeserializeOptionalParams<WindowBoundsDto>(parameters);
            return Task.FromResult<object?>(_appConfigStore.UpdateWindowBounds(bounds));
        });

        Register("config.resolvePaths", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<PersistedEntriesParams>(parameters, "config.resolvePaths");
            return await _persistedPathResolver
                .ResolveAsync(request.Entries ?? Array.Empty<PersistedPathEntryDto>(), ct)
                .ConfigureAwait(false);
        });

        Register("config.setCredential", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<SetCredentialParams>(parameters, "config.setCredential");
            if (string.IsNullOrWhiteSpace(request.Key) || request.Secret is null)
            {
                throw new BridgeException(
                    RpcErrorCodes.InvalidParams,
                    "Both 'key' and 'secret' are required for RPC method 'config.setCredential'.");
            }

            if (request.Key.Trim().StartsWith(CloudVolumeManager.GoogleSubjectPrefix, StringComparison.Ordinal))
                throw new BridgeException(RpcErrorCodes.InvalidParams, "此凭据由云盘连接管理。");
            return Task.FromResult<object?>(_appConfigStore.SetCredential(request.Key, request.Secret, request.Label));
        });

        Register("config.hasCredential", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<CredentialKeyParams>(parameters, "config.hasCredential");
            var key = request.Key?.Trim() ?? string.Empty;
            return Task.FromResult<object?>(new { key, exists = _appConfigStore.HasCredential(key) });
        });

        Register("config.deleteCredential", (parameters, _) =>
        {
            var request = DeserializeRequiredParams<CredentialKeyParams>(parameters, "config.deleteCredential");
            var key = request.Key?.Trim() ?? string.Empty;
            if (key.StartsWith(CloudVolumeManager.GoogleSubjectPrefix, StringComparison.Ordinal))
                throw new BridgeException(RpcErrorCodes.InvalidParams, "此凭据由云盘连接管理。");
            var deleted = _appConfigStore.DeleteCredential(key);
            return Task.FromResult<object?>(new { key, deleted });
        });
    }

    private void RegisterDiagnosticsHandlers()
    {
        FeedbackSubmission.Register(this);

        Register("diagnostics.getLogInfo", (_, _) =>
            Task.FromResult<object?>(_logHost.GetDiagnostics()));

        Register("diagnostics.openLogDirectory", (_, ct) =>
            Task.Run<object?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                var logDirectory = _logHost.LogDirectory;
                Directory.CreateDirectory(logDirectory);
                _shellFileOperations.OpenDirectory(logDirectory);
                _logger.LogInformation("Opened local log directory: {LogDirectory}", logDirectory);
                return new { opened = true, logDirectory };
            }, ct));

        Register("diagnostics.reportClientError", (parameters, _) =>
        {
            var report = DeserializeRequiredParams<ClientErrorReportDto>(parameters, "diagnostics.reportClientError");
            var source = string.IsNullOrWhiteSpace(report.Source) ? "frontend" : report.Source.Trim();
            var message = string.IsNullOrWhiteSpace(report.Message) ? "(empty client error message)" : report.Message.Trim();
            var level = string.Equals(report.Severity, "critical", StringComparison.OrdinalIgnoreCase)
                ? LogLevel.Critical
                : string.Equals(report.Severity, "warning", StringComparison.OrdinalIgnoreCase)
                    ? LogLevel.Warning
                    : LogLevel.Error;

            _clientErrorLogger.Log(
                level,
                "Client error [{Source}] url={Url}: {Message}\nStack: {Stack}\nComponentStack: {ComponentStack}\nExtra: {Extra}",
                source,
                report.Url ?? "-",
                message,
                string.IsNullOrWhiteSpace(report.Stack) ? "-" : report.Stack,
                string.IsNullOrWhiteSpace(report.ComponentStack) ? "-" : report.ComponentStack,
                string.IsNullOrWhiteSpace(report.Extra) ? "-" : report.Extra);

            var target = source switch
            {
                "window.onerror" => "window",
                "window.unhandledrejection" => "promise",
                "react.ErrorBoundary" => "react",
                _ => "frontend",
            };
            var kind = report.ErrorKind is "TypeError" or "SyntaxError" or "RangeError" or "ReferenceError" or "AbortError"
                ? report.ErrorKind : "Other";
            OperationLog.Write(_clientErrorLogger, "frontend_failure", "diagnostics.reportClientError", "frontend_runtime",
                "failure", errorType: kind, target: target);
            _logHost.Flush();
            return Task.FromResult<object?>(new { logged = true });
        });
    }

    private void RegisterUpdateHandlers()
    {
        Register("app.confirmUpdateStartup", (_, _) =>
            Task.FromResult<object?>(_updateService.ConfirmStartup()));

        Register("app.getUpdateStatus", (_, _) =>
            Task.FromResult<object?>(_updateService.GetStatus()));

        Register("app.checkForUpdates", async (parameters, ct) =>
        {
            var request = DeserializeOptionalParams<CheckForUpdatesParams>(parameters);
            return await _updateService
                .CheckForUpdatesAsync(includeSkipped: request?.IncludeSkipped ?? false, ct)
                .ConfigureAwait(false);
        });

        Register("app.downloadUpdate", async (parameters, ct) =>
        {
            var request = DeserializeOptionalParams<UpdateVersionParams>(parameters);
            try
            {
                return await _updateService.DownloadUpdateAsync(request?.Version, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new BridgeException(RpcErrorCodes.InternalError, ex.Message);
            }
        });

        Register("app.cancelUpdateDownload", (_, _) =>
            Task.FromResult<object?>(new { cancelled = _updateService.CancelDownload() }));

        Register("app.installUpdate", async (parameters, ct) =>
        {
            var request = DeserializeOptionalParams<UpdateVersionParams>(parameters);
            try
            {
                return await _updateService.InstallUpdateAsync(request?.Version, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new BridgeException(RpcErrorCodes.InternalError, ex.Message);
            }
        });

        Register("app.revealDownloadedUpdate", async (parameters, ct) =>
        {
            var request = DeserializeRequiredParams<UpdateVersionParams>(parameters, "app.revealDownloadedUpdate");
            try
            {
                await _updateService.RevealDownloadedUpdateAsync(
                    request.Version, _shellFileOperations.RevealInExplorer, ct).ConfigureAwait(false);
                return new { revealed = true };
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                throw new BridgeException(RpcErrorCodes.InternalError, ex.Message);
            }
        });

        Register("app.openReleasePage", (parameters, _) =>
        {
            var request = DeserializeOptionalParams<OpenReleasePageParams>(parameters);
            var openedUrl = _updateService.OpenReleasePage(request?.Url);
            return Task.FromResult<object?>(new { opened = true, url = openedUrl });
        });
    }

    private StorageAddress CreateAddressForVolume(string volumeId, string? path)
    {
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        if (_storageRegistry.TryGetProvider(validVolumeId, out var provider) &&
            provider?.Category == StorageCategory.Nfs)
        {
            return StorageAddress.CreatePosix(validVolumeId, path);
        }

        return StorageAddress.Create(validVolumeId, path);
    }

    private string ResolveLocalNativePath(StorageAddress address)
    {
        var normalized = address.Normalize();
        var provider = _storageRegistry.GetProvider(normalized.VolumeId);
        if (provider is not LocalStorageProvider localProvider)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"存储卷 '{normalized.VolumeId}' 不是本地磁盘，不支持 Windows Shell 操作。",
                normalized.VolumeId,
                normalized.Path);
        }

        return localProvider.ToNativePath(normalized.Path);
    }

    private static T? DeserializeOptionalParams<T>(JsonElement? parameters) where T : class
    {
        if (!parameters.HasValue || parameters.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        try
        {
            return parameters.Value.Deserialize<T>(BridgeJsonOptions.Default);
        }
        catch (JsonException ex)
        {
            throw new BridgeException(RpcErrorCodes.InvalidParams, $"Invalid RPC parameters: {ex.Message}");
        }
    }

    private static T DeserializeRequiredParams<T>(JsonElement? parameters, string method) where T : class
    {
        var value = DeserializeOptionalParams<T>(parameters);
        if (value is null)
        {
            throw new BridgeException(
                RpcErrorCodes.InvalidParams,
                $"Missing required parameters for RPC method '{method}'.");
        }

        return value;
    }

    private readonly SemaphoreSlim _trayMountGate = new(1, 1);
    private readonly ConcurrentDictionary<string, StorageVolumeDto> _traySuspendedVolumes = new(StringComparer.Ordinal);
    private volatile bool _suspendTrayMounts;
    private readonly object _transferSubmissionLock = new();
    private readonly HashSet<Guid> _transferSubmissions = [];
    private long _transferSubmissionGeneration;

    private async Task<T> WithTrayMountGateAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _trayMountGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally
        {
            _trayMountGate.Release();
            if (_suspendTrayMounts) _ = Task.Run(ReconcileTrayMountsAsync);
        }
    }

    private async Task<object?> BeginTransferSubmissionAsync(CancellationToken ct)
    {
        long generation;
        lock (_transferSubmissionLock) generation = _transferSubmissionGeneration;
        await _trayMountGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_transferSubmissionLock)
            {
                if (generation != _transferSubmissionGeneration)
                    throw new OperationCanceledException("The transfer submission document was replaced.");
                var submissionId = Guid.NewGuid();
                _transferSubmissions.Add(submissionId);
                return new { submissionId };
            }
        }
        finally { _trayMountGate.Release(); }
    }

    // A renderer replacement cannot run the old document's finally block.
    public void ResetTransferSubmissions()
    {
        bool hadSubmissions;
        lock (_transferSubmissionLock)
        {
            _transferSubmissionGeneration++;
            hadSubmissions = _transferSubmissions.Count > 0;
            _transferSubmissions.Clear();
        }
        if (hadSubmissions && _suspendTrayMounts) _ = Task.Run(ReconcileTrayMountsAsync);
    }

    private bool HasTransferSubmissions
    {
        get { lock (_transferSubmissionLock) return _transferSubmissions.Count != 0; }
    }

    public void SetTrayMountPolicy(bool suspend)
    {
        if (_suspendTrayMounts == suspend) return;
        _suspendTrayMounts = suspend;
        _ = Task.Run(ReconcileTrayMountsAsync);
    }

    internal async Task ReconcileTrayMountsAsync()
    {
        await _trayMountGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            if (_suspendTrayMounts)
            {
                if (HasTransferSubmissions) return;
                var savedCloud = _appConfigStore.GetSnapshot().SavedCloudMounts.Select(v => v.VolumeId).ToHashSet(StringComparer.Ordinal);
                var volumes = await _storageRegistry.ListVolumesAsync(null, CancellationToken.None).ConfigureAwait(false);
                foreach (var volume in volumes)
                {
                    // Do not interrupt a queued, running, or conflict-paused transfer.
                    if (_disposed || !_suspendTrayMounts || _transferManager.ListTasks().Any(
                        task => task.Status is TransferTaskStatus.Pending or TransferTaskStatus.Running)) return;
                    if (!volume.Mounted) continue;
                    var isNfs = volume.Category == StorageCategory.Nfs && volume.NfsConfig is not null;
                    var isCloud = volume.Category == StorageCategory.Cloud && savedCloud.Contains(volume.Id);
                    if ((!isNfs && !isCloud) || (isNfs && volume.DriveLetter is not null)) continue;

                    // Publish the placeholder before the registry emits its unregistered event.
                    _traySuspendedVolumes[volume.Id] = volume with
                    {
                        Mounted = false, TraySuspended = true,
                        ConnectionState = VolumeConnectionState.Disconnected, ConnectionError = null,
                    };
                    try
                    {
                        var suspended = isNfs
                            ? await _nfsVolumeManager.SuspendForTrayAsync(volume.Id).ConfigureAwait(false)
                            : await _cloudVolumeManager.UnmountAsync(volume.Id, preserveAutoMount: true).ConfigureAwait(false);
                        if (!suspended) _traySuspendedVolumes.TryRemove(volume.Id, out _);
                    }
                    catch (Exception ex)
                    {
                        if (_storageRegistry.TryGetProvider(volume.Id, out _))
                            _traySuspendedVolumes.TryRemove(volume.Id, out _);
                        LogTrayMountFailure(ex);
                    }
                }
                return;
            }

            foreach (var (id, volume) in _traySuspendedVolumes.ToArray())
            {
                if (_disposed || _suspendTrayMounts) return;
                try
                {
                    if (!_storageRegistry.TryGetProvider(id, out _))
                    {
                        if (volume.NfsConfig is { } config && volume.Category == StorageCategory.Nfs)
                        {
                            await _nfsVolumeManager.MountAsync(new NfsMountRequest
                            {
                                VolumeId = id, DisplayName = volume.Name, Config = config,
                            }).ConfigureAwait(false);
                        }
                        else
                        {
                            await _cloudVolumeManager.RestoreTrayMountAsync(id).ConfigureAwait(false);
                        }
                    }
                    _traySuspendedVolumes.TryRemove(id, out _);
                }
                catch (Exception ex)
                {
                    // Keep the volume identity when the network is unavailable; a later reconnect
                    // must reopen the original tab, not replace it with a local root.
                    _traySuspendedVolumes.TryUpdate(id, volume with
                    {
                        ConnectionError = "无法恢复远程卷，请重新连接。",
                    }, volume);
                    PublishEvent("storage.volumesChanged", new { volumeId = id, action = "updated" });
                    LogTrayMountFailure(ex);
                }
            }
        }
        catch (Exception ex) { LogTrayMountFailure(ex); }
        finally { _trayMountGate.Release(); }
    }

    private async Task<object?> EndTrayMountAsync(string id, Func<bool, Task<object?>> action, CancellationToken ct)
    {
        // An explicit disconnect/delete must win over the background reconnect.
        await _trayMountGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var suspended = _traySuspendedVolumes.ContainsKey(id);
            var result = await action(suspended && !_storageRegistry.TryGetProvider(id, out _)).ConfigureAwait(false);
            if (_traySuspendedVolumes.TryRemove(id, out _) && !_storageRegistry.TryGetProvider(id, out _))
                PublishEvent("storage.volumesChanged", new { volumeId = id, action = "unregistered" });
            return result;
        }
        finally { _trayMountGate.Release(); }
    }

    private void LogTrayMountFailure(Exception ex) =>
        _logger.LogWarning("Could not change tray remote-mount availability. Error={ErrorType}", ex.GetType().Name);

    private void OnWindowStateChanged(object? sender, WindowStateSnapshot state)
    {
        PublishEvent("window.stateChanged", state);
    }

    private void OnStorageVolumesChanged(object? sender, StorageVolumesChangedEventArgs e)
    {
        if (e.Action == "registered") _traySuspendedVolumes.TryRemove(e.VolumeId, out _);
        PublishEvent("storage.volumesChanged", new { volumeId = e.VolumeId, action = e.Action });
        if (_suspendTrayMounts && e.Action == "registered") _ = Task.Run(ReconcileTrayMountsAsync);
    }

    private void OnNfsConnectionStateChanged(object? sender, NfsConnectionStateChangedEventDto e)
    {
        LogConnection("nfs.connectionStateChanged", "nfs", e.State, e.ErrorCode);
        PublishEvent("nfs.connectionStateChanged", e);
    }

    private void OnCloudConnectionStateChanged(object? sender, CloudConnectionStateChangedEventDto e)
    {
        LogConnection("cloud.connectionStateChanged", "cloud", e.State, e.ErrorCode);
        PublishEvent("cloud.connectionStateChanged", e);
    }

    private void LogConnection(string operation, string provider, VolumeConnectionState state, string? code)
    {
        if (state == VolumeConnectionState.Reconnecting) return;
        var failed = state == VolumeConnectionState.Disconnected;
        var error = Enum.TryParse<StorageErrorCode>(code, out var known) && Enum.GetName(known) == code ? code : "unknown";
        OperationLog.Write(_logger, "connection", operation, "connection",
            failed ? "failure" : "success", provider, failed ? error : null);
    }

    private void OnCloudGatewayStateChanged(object? sender, CloudGatewayStatusDto e)
    {
        if (e.State is "running" or "error")
            OperationLog.Write(_logger, "connection", "cloud.gateway.stateChanged", "connection",
                e.Running ? "success" : "failure", "gateway", e.Running ? null : "unknown");
        PublishEvent("cloud.gateway.stateChanged", e);
    }

    private void OnCloudGatewayProgressChanged(object? sender, CloudGatewayProgressEventDto e)
    {
        PublishEvent("cloud.gateway.progress", e);
    }

    private void OnDirectoryChanged(object? sender, DirectoryChangedEventDto e)
    {
        PublishEvent("storage.directoryChanged", e);
    }

    private void OnTransferTaskUpdated(object? sender, TransferTaskDto e)
    {
        if (e.Status is TransferTaskStatus.Completed or TransferTaskStatus.Failed or TransferTaskStatus.Cancelled)
        {
            if (_suspendTrayMounts) _ = Task.Run(ReconcileTrayMountsAsync);
            var outcome = e.Status switch
            {
                TransferTaskStatus.Failed => "failure",
                TransferTaskStatus.Cancelled => "canceled",
                _ => "success",
            };
            OperationLog.Write(_logger, "transfer", "transfer.updated", "transfer", outcome,
                ProviderOf(e.Error?.VolumeId ?? e.Source?.VolumeId),
                e.Error is null ? null : Enum.GetName(e.Error.ErrorCode),
                elapsedMs: (long?)(e.CompletedAtUtc - e.CreatedAtUtc)?.TotalMilliseconds);
        }
        PublishEvent("transfer.updated", e);
    }

    private void OnUpdateProgressChanged(object? sender, UpdateDownloadProgressEvent e)
    {
        var outcome = e.Phase switch
        {
            UpdateProgressPhases.Ready => "success",
            UpdateProgressPhases.Error => "failure",
            UpdateProgressPhases.Cancelled => "canceled",
            _ => null,
        };
        if (outcome is not null)
            OperationLog.Write(_logger, "update", "app.updateProgress", e.Sha256Verified ? "verify" : "download",
                outcome, errorType: outcome == "failure" ? "unknown" : null);
        PublishEvent("app.updateProgress", e);
    }

    private static string SerializeResponse(RpcResponse response) =>
        JsonSerializer.Serialize(response, BridgeJsonOptions.Default);

    private async Task<T> RunPreviewAsync<T>(Guid? requestId, CancellationToken ct, Func<CancellationToken, Task<T>> action)
    {
        if (requestId is not { } id) return await action(ct).ConfigureAwait(false);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_activePreviews.TryAdd(id, source))
            throw new BridgeException(RpcErrorCodes.InvalidParams, "Duplicate preview request id.");
        try
        {
            return await action(source.Token).ConfigureAwait(false);
        }
        finally
        {
            _activePreviews.TryRemove(id, out _);
        }
    }

    private bool CancelPreview(Guid id)
    {
        if (!_activePreviews.TryGetValue(id, out var source)) return false;
        try
        {
            source.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var id in _activePreviews.Keys) CancelPreview(id);
        foreach (var pair in _activeSearches)
        {
            if (_activeSearches.TryRemove(pair.Key, out var cts))
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
        _windowController.StateChanged -= OnWindowStateChanged;
        _storageRegistry.VolumesChanged -= OnStorageVolumesChanged;
        _nfsVolumeManager.ConnectionStateChanged -= OnNfsConnectionStateChanged;
        _cloudGatewayService.StateChanged -= OnCloudGatewayStateChanged;
        _cloudGatewayService.ProgressChanged -= OnCloudGatewayProgressChanged;
        _cloudVolumeManager.ConnectionStateChanged -= OnCloudConnectionStateChanged;
        _directoryWatcherManager.DirectoryChanged -= OnDirectoryChanged;
        _transferManager.TaskUpdated -= OnTransferTaskUpdated;
        _updateService.ProgressChanged -= OnUpdateProgressChanged;
        if (_ownsUpdateService)
        {
            _updateService.Dispose();
        }
        if (_ownsTransferManager)
        {
            _transferManager.Dispose();
        }
        if (_ownsDirectoryWatcherManager)
        {
            _directoryWatcherManager.Dispose();
        }
        if (_ownsCloudVolumeManager)
        {
            _cloudVolumeManager.Dispose();
        }
        if (_ownsCloudGatewayService)
        {
            _cloudGatewayService.Dispose();
        }
        if (_ownsNfsVolumeManager)
        {
            _nfsVolumeManager.Dispose();
        }
    }

    private sealed record ListVolumesParams(StorageCategory? Category);
    private sealed record VolumeIdParams(string VolumeId);
    private sealed record NfsDriveParams(string VolumeId, string DriveLetter, bool AllowWrite = false);
    private sealed record CloudSignInParams(string PresetId);
    private sealed record GoogleDriveStatusParams(string VolumeId, bool Probe);
    private sealed record CloudUnmountParams(string VolumeId, bool? RemoveSaved);
    private sealed record OptionalVolumeIdParams(string? VolumeId);
    private sealed record StorageAddressParams(string VolumeId, string? Path);
    private sealed record ListDirectoryParams(
        string VolumeId, string? Path, bool? IncludeHidden, bool? ResolveSymlinks, bool? BypassCache);
    private sealed record CreateDirectoryParams(string VolumeId, string? Path, bool? CreateParents, int? PosixMode);
    private sealed record CreateFileParams(string VolumeId, string? Path, bool? Overwrite, int? PosixMode, string? TemplateId);
    private sealed record MoveParams(StorageAddress? Source, StorageAddress? Destination, ConflictResolution? ConflictResolution);
    private sealed record RecycleBinSelectionParams(string[]? Ids, bool Confirmed);

    private Task<object?> ChangeRecycleBinItemsAsync(JsonElement? parameters, bool restore, CancellationToken ct)
    {
        var method = restore ? "shell.restoreRecycleBinItems" : "shell.deleteRecycleBinItems";
        var request = DeserializeRequiredParams<RecycleBinSelectionParams>(parameters, method);
        if (!request.Confirmed)
        {
            throw new BridgeException(RpcErrorCodes.InvalidParams, "请先确认回收站操作。");
        }

        var ids = RecycleBinSelection.Validate(request.Ids).ToArray();
        return Task.Run<object?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (restore) _shellFileOperations.RestoreRecycleBinItems(ids);
            else _shellFileOperations.DeleteRecycleBinItemsPermanently(ids);
            return new { count = ids.Length };
        }, ct);
    }

    private sealed record DeleteParams(string VolumeId, string? Path, bool? Recursive, bool? UseRecycleBin);
    private sealed record WatchDirectoryParams(string VolumeId, string? Path, string? WatchKey);
    private sealed record UnwatchDirectoryParams(string? WatchKey);
    private sealed record GetPreviewParams(string VolumeId, string? Path, int? MaxTextBytes, Guid? RequestId, bool Inline = false);
    private sealed record CancelPreviewParams(Guid RequestId);
    private sealed record ReleasePreviewParams(string StreamId);
    private sealed record TransferTaskIdParams(string TaskId);
    private sealed record TransferSubmissionParams(Guid SubmissionId);
    private sealed record TransferRetryParams(string TaskId, ConflictResolution? ConflictResolution);
    private sealed record TransferClearParams(bool? IncludeFailedAndCancelled);
    private sealed record CancelSearchParams(string? SearchId);
    private sealed record PersistedEntriesParams(IReadOnlyList<PersistedPathEntryDto>? Entries);
    private sealed record SetCredentialParams(string? Key, string? Secret, string? Label);
    private sealed record CredentialKeyParams(string? Key);
    private sealed record CheckForUpdatesParams(bool? IncludeSkipped);
    private sealed record ModalBackdropParams(bool Visible);
    private sealed record UpdateVersionParams(string? Version);
    private sealed record OpenReleasePageParams(string? Url);
}
