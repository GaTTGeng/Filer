using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Host.Config;
using Filer.Host.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Storage.Cloud;

/// <summary>
/// Manages WebDAV cloud drive mounts, curated cloud presets, in-app WebView2 login capture
/// (automatically encrypting captured cookies/tokens via DPAPI in <see cref="AppConfigStore"/>),
/// connection testing, mount/unmount/reconnect lifecycle, and quota refresh.
/// </summary>
public sealed partial class CloudVolumeManager : IAsyncDisposable, IDisposable
{
    private const string ManagedVolumePrefix = "cloud-managed-";
    private static readonly JsonSerializerOptions CredentialJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly StorageRegistry _registry;
    private readonly AppConfigStore _configStore;
    private readonly IWebLoginBroker _webLoginBroker;
    private readonly CloudWebDavGatewayService? _gatewayService;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<CloudVolumeManager> _logger;
    private readonly Func<HttpClient>? _httpClientFactory;
    private readonly Dictionary<string, ICloudProviderFactory> _factories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ICloudStorageProvider> _providers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public event EventHandler<CloudConnectionStateChangedEventDto>? ConnectionStateChanged;

    public CloudVolumeManager(
        StorageRegistry registry,
        AppConfigStore configStore,
        IEnumerable<ICloudProviderFactory>? factories = null,
        Func<HttpClient>? httpClientFactory = null,
        IWebLoginBroker? webLoginBroker = null,
        ILoggerFactory? loggerFactory = null,
        CloudWebDavGatewayService? gatewayService = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _httpClientFactory = httpClientFactory;
        _webLoginBroker = webLoginBroker ?? NoOpWebLoginBroker.Instance;
        _gatewayService = gatewayService;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<CloudVolumeManager>();

        var effectiveFactories = factories?.ToList() ?? [new WebDavProviderFactory(_loggerFactory)];
        foreach (var factory in effectiveFactories)
        {
            RegisterFactory(factory);
        }

        if (_gatewayService is not null)
        {
            _gatewayService.StateChanged += OnGatewayStateChanged;
            _gatewayService.PrepareGoogleBrokerForStartup = PrepareGoogleBrokerForStartup;
        }
    }

    public int ActiveCount => _providers.Count;
    public bool IsWebLoginSupported => _webLoginBroker.IsSupported;

    public void RegisterFactory(ICloudProviderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factories[CloudProviderIds.Normalize(factory.ProviderId)] = factory;
    }

    public IReadOnlyList<CloudProviderDescriptorDto> GetSupportedProviders() =>
        _factories.Values
            .Select(f => f.Descriptor)
            .OrderBy(p => p.Priority)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .ToArray();

    private GoogleDriveAuthorization? GoogleClient =>
        _gatewayService is not null && _webLoginBroker.IsSupported ? GoogleDriveDeployment.Load(_configStore) : null;

    public IReadOnlyList<WebDavPresetDto> GetPresets() => GoogleClient is null
        ? WebDavPresetCatalog.All
        : WebDavPresetCatalog.All.Select(p => p.Id == GoogleDriveAuthorization.PresetId
            ? p with { UnavailableReason = null } : p).ToArray();

    public async Task<StorageVolumeDto?> SignInAndMountAsync(string presetId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var preset = WebDavPresetCatalog.FindById(presetId);
        // Google availability is deployment-specific and checked below.
        if (preset is { UnavailableReason: { } reason } && preset.Id != GoogleDriveAuthorization.PresetId)
        {
            throw new StorageException(StorageErrorCode.UnsupportedOperation, reason);
        }

        if (_gatewayService is null || !_webLoginBroker.IsSupported)
        {
            throw new StorageException(StorageErrorCode.UnsupportedOperation, "请在 Filer 桌面客户端中登录云盘。");
        }

        if (preset is not { UsesBuiltInGateway: true })
        {
            throw new StorageException(StorageErrorCode.InvalidOperation, "请选择要登录的云盘。");
        }

        var googleDrive = preset.Id == GoogleDriveAuthorization.PresetId;
        string driver;
        string? fingerprint = null;
        string? googleHandleId = null;
        Dictionary<string, object>? addition;
        try
        {
            if (googleDrive)
            {
                var google = GoogleClient ?? throw new StorageException(
                    StorageErrorCode.UnsupportedOperation, GoogleDriveAuthorization.Unavailable);
                driver = GoogleDriveAuthorization.Driver;
                await _gatewayService.EnsureRunningAsync(autoInstall: true, cancellationToken).ConfigureAwait(false);
                GoogleDriveDeployment.CheckStorage(_gatewayService.DataDirectory, repairInheritedPermissions: true);
                var grant = await google.SignInAsync(cancellationToken).ConfigureAwait(false);
                if (grant is null)
                {
                    addition = null;
                }
                else
                {
                    var broker = EnsureGoogleTokenBroker(google.RelayOrigin);
                    googleHandleId = Guid.NewGuid().ToString("N");
                    GoogleDriveTokenBroker.SaveCredential(_configStore, new GoogleDriveRelayCredential(
                        googleHandleId, grant.Fingerprint, grant.DeviceId, grant.DevicePrivateKeyPkcs8Base64,
                        grant.RefreshToken, grant.Email));
                    addition = GoogleDriveGrant.BuildGatewayAddition(googleHandleId, broker.RenewUrl);
                    fingerprint = grant.Fingerprint;
                    _logger.LogInformation("Google Drive authorization completed.");
                }
            }
            else
            {
                OperationLog.Write(_logger, "cloud_authorization", "cloud.signInAndMount", "authorization_start",
                    "start", provider: preset.Id, target: "managed_gateway");
                var authorization = ManagedCloudAuthorization.ForPreset(preset.Id);
                driver = authorization.Driver;
                var refreshToken = await authorization.SignInAsync(
                        _webLoginBroker, preset.Name, cancellationToken, _logger)
                    .ConfigureAwait(false);
                if (refreshToken is null)
                {
                    return null;
                }

                addition = CloudWebDavGatewayService.RelayAddition(authorization, refreshToken);
                OperationLog.Write(_logger, "cloud_authorization", "cloud.signInAndMount", "authorization_complete",
                    "success", provider: preset.Id, target: "managed_gateway");
            }
        }
        catch (StorageException ex) when (googleDrive && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Google Drive authorization failed ({ErrorType}).", SafeGoogleFailureType(ex));
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            if (googleDrive) _logger.LogWarning("Google Drive authorization failed ({ErrorType}).", SafeGoogleFailureType(ex));
            throw new StorageException(StorageErrorCode.NetworkUnreachable, "无法完成云盘授权，请检查网络后重试。");
        }
        if (addition is null)
        {
            return null;
        }

        var root = $"/filer-{Guid.NewGuid():N}";
        long id = 0;
        try
        {
            OperationLog.Write(_logger, "cloud_authorization", "cloud.signInAndMount", "gateway_register_start",
                "start", provider: preset.Id, target: "managed_gateway");
            var added = await _gatewayService.AddCloudDriveAsync(driver, root, addition, cancellationToken)
                .ConfigureAwait(false);
            OperationLog.Write(_logger, "cloud_authorization", "cloud.signInAndMount", "gateway_register_complete",
                "success", provider: preset.Id, target: "managed_gateway");
            id = added.StorageId;
            if (googleDrive) _logger.LogInformation("Google Drive storage registration completed.");
            if (fingerprint is not null)
            {
                _configStore.SetCredential(SubjectKey(id, root), fingerprint);
            }
            if (googleHandleId is not null)
            {
                _configStore.SetCredential(HandleKey(id, root), googleHandleId);
            }
            cancellationToken.ThrowIfCancellationRequested();
            OperationLog.Write(_logger, "cloud_authorization", "cloud.signInAndMount", "mount_start",
                "start", provider: preset.Id, target: "managed_gateway");
            return await MountAsync(new CloudMountRequest
            {
                VolumeId = $"{ManagedVolumePrefix}{id}",
                DisplayName = preset.DefaultDisplayName,
                CredentialKey = CloudWebDavGatewayService.ManagedCredentialKey,
                AutoMount = true,
                Config = new CloudMountConfigDto
                {
                    Endpoint = added.Status.Endpoint,
                    BucketOrRoot = root,
                },
            }, verifyDirectory: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (id > 0)
            {
                await _gatewayService.TryRemoveCloudDriveAsync(id, root).ConfigureAwait(false);
                DeleteGoogleDriveCredentials(id, root);
            }
            else if (googleHandleId is not null)
            {
                GoogleDriveTokenBroker.DeleteCredential(_configStore, googleHandleId);
            }
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            if (googleDrive)
            {
                if (id > 0) _logger.LogWarning("Google Drive mount verification failed ({ErrorType}).", SafeGoogleFailureType(ex));
                else _logger.LogWarning("Google Drive storage registration failed ({ErrorType}).", SafeGoogleFailureType(ex));
            }
            else
            {
                _logger.LogWarning("Could not mount authorized drive {PresetId}: {ErrorType}.", preset.Id, ex.GetType().Name);
            }
            OperationLog.Write(_logger, "cloud_authorization", "cloud.signInAndMount", "mount_or_register",
                "failure", provider: preset.Id, errorType: OperationLog.Failure(ex), target: "managed_gateway");
            throw CreateManagedMountError(preset.Name, googleDrive && id > 0, ex);
        }
    }

    internal static StorageException CreateManagedMountError(string presetName, bool verifyingGoogleDirectory, Exception error)
    {
        if (verifyingGoogleDirectory && error is StorageException
            { ErrorCode: StorageErrorCode.NetworkTimeout or StorageErrorCode.NetworkUnreachable } connectivity)
        {
            return new StorageException(connectivity.ErrorCode,
                "Google Drive 已授权，但内置网关未能读取目录。请先确认当前网络或系统代理可访问 Google Drive API，然后重试挂载。");
        }

        return new StorageException(StorageErrorCode.IoError, $"无法挂载{presetName}，请检查网络和账号授权后重试。");
    }

    private static string SafeGoogleFailureType(Exception ex) =>
        ex is StorageException storage ? storage.ErrorCode.ToString() : ex.GetType().Name;

    /// <summary>
    /// Launches an in-app browser login window (WebView2 on desktop) for the selected WebDAV preset/URL,
    /// automatically captures session cookies and/or JWT/Bearer tokens, encrypts them via DPAPI,
    /// and returns a sanitized summary containing only the credential key (no plaintext secrets).
    /// </summary>
    public async Task<CloudWebLoginResult> StartWebLoginAsync(
        CloudWebLoginRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var preset = WebDavPresetCatalog.FindById(request.PresetId);
        if (preset?.Id == GoogleDriveAuthorization.PresetId)
        {
            throw new StorageException(StorageErrorCode.InvalidOperation, "请通过内置网关连接 Google Drive。");
        }

        var effectiveTargetEndpoint = !string.IsNullOrWhiteSpace(request.TargetEndpoint)
            ? request.TargetEndpoint.Trim()
            : preset?.DefaultEndpoint ?? string.Empty;

        if (preset?.RequiresEndpointConfiguration == true && string.IsNullOrWhiteSpace(effectiveTargetEndpoint))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                $"连接「{preset.Name}」前请先填写有效的 WebDAV 服务地址。");
        }

        if (!string.IsNullOrWhiteSpace(effectiveTargetEndpoint))
        {
            _ = WebDavClient.ValidateAndNormalizeEndpoint(effectiveTargetEndpoint);
        }

        var loginUrl = !string.IsNullOrWhiteSpace(request.LoginUrl)
            ? request.LoginUrl.Trim()
            : !string.IsNullOrWhiteSpace(preset?.DefaultLoginUrl)
                ? preset!.DefaultLoginUrl
                : DeriveLoginUrl(preset?.Id ?? request.PresetId, effectiveTargetEndpoint);

        if (string.IsNullOrWhiteSpace(loginUrl) ||
            !Uri.TryCreate(loginUrl, UriKind.Absolute, out var parsedLoginUri) ||
            (parsedLoginUri.Scheme != Uri.UriSchemeHttp && parsedLoginUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "请提供有效的登录网页地址（以 http:// 或 https:// 开头）。");
        }

        var effectiveRequest = request with
        {
            LoginUrl = parsedLoginUri.AbsoluteUri,
            Title = string.IsNullOrWhiteSpace(request.Title)
                ? (preset is not null ? $"登录 {preset.Name}" : $"WebDAV 网页登录 - {parsedLoginUri.Host}")
                : request.Title.Trim(),
            CaptureCookieNames = request.CaptureCookieNames is { Count: > 0 }
                ? request.CaptureCookieNames
                : preset?.CaptureCookieNames ?? Array.Empty<string>(),
            CaptureTokenKeys = request.CaptureTokenKeys is { Count: > 0 }
                ? request.CaptureTokenKeys
                : preset?.CaptureTokenKeys ?? ["token", "access_token", "auth_token", "jwt"],
        };

        var capture = await _webLoginBroker.CaptureAsync(effectiveRequest, cancellationToken).ConfigureAwait(false);
        if (capture.Cancelled)
        {
            return new CloudWebLoginResult
            {
                Captured = false,
                Cancelled = true,
                Message = capture.Message ?? "已取消网页登录。",
            };
        }

        var hasBearer = !string.IsNullOrWhiteSpace(capture.BearerToken);
        var hasCookie = !string.IsNullOrWhiteSpace(capture.CookieHeader);
        if (!hasBearer && !hasCookie)
        {
            return new CloudWebLoginResult
            {
                Captured = false,
                Cancelled = false,
                FinalUrl = capture.FinalUrl,
                Message = capture.Message ?? "未检测到有效的登录 Cookie 或 Token，请确认已在网页中完成登录后重试。",
            };
        }

        var credentialKey = string.IsNullOrWhiteSpace(request.CredentialKey)
            ? $"cloud:weblogin:{Guid.NewGuid():N}"[..30]
            : request.CredentialKey.Trim();

        var payload = new CloudCredentialPayload
        {
            Provider = CloudProviderIds.WebDAV,
            PresetId = preset?.Id ?? request.PresetId,
            Username = string.IsNullOrWhiteSpace(capture.AccountHint) ? null : capture.AccountHint.Trim(),
            BearerToken = hasBearer ? capture.BearerToken!.Trim() : null,
            CookieHeader = hasCookie ? capture.CookieHeader!.Trim() : null,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        var label = !string.IsNullOrWhiteSpace(request.Label)
            ? request.Label.Trim()
            : $"{preset?.DefaultDisplayName ?? parsedLoginUri.Host} (网页登录凭据)";
        SaveEncryptedCredential(credentialKey, payload, label);

        var kindSummary = (hasBearer, hasCookie) switch
        {
            (true, true) => $"Token 与 {Math.Max(1, capture.CookieCount)} 项 Cookie",
            (true, false) => "访问 Token",
            (false, true) => $"{Math.Max(1, capture.CookieCount)} 项会话 Cookie",
            _ => "凭据",
        };

        return new CloudWebLoginResult
        {
            Captured = true,
            Cancelled = false,
            CredentialKey = credentialKey,
            AccountHint = capture.AccountHint,
            HasBearerToken = hasBearer,
            HasCookie = hasCookie,
            CookieCount = capture.CookieCount,
            FinalUrl = capture.FinalUrl,
            Message = $"已自动捕获 {kindSummary} 并通过 DPAPI 加密保存，可直接点击挂载。",
        };
    }

    public async Task<CloudTestConnectionResult> TestConnectionAsync(
        CloudTestConnectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var providerId = CloudProviderIds.Normalize(request.Config?.Provider);
        if (!_factories.TryGetValue(providerId, out var factory))
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"暂不支持云存储协议「{CloudProviderIds.GetDisplayName(providerId)}」，当前使用标准 WebDAV 协议挂载。");
        }

        var credentials = ResolveCredentials(providerId, request.Credentials, request.CredentialKey);
        var context = new CloudProviderMountContext
        {
            VolumeId = "cloud-test",
            DisplayName = CloudProviderIds.GetDisplayName(providerId),
            CredentialKey = request.CredentialKey ?? string.Empty,
            Config = (request.Config ?? new CloudMountConfigDto()) with { Provider = providerId },
            Credentials = credentials,
            HttpClient = _httpClientFactory?.Invoke(),
        };

        return await factory.TestConnectionAsync(context, cancellationToken).ConfigureAwait(false);
    }

    public Task<StorageVolumeDto> MountAsync(
        CloudMountRequest request,
        CancellationToken cancellationToken = default) =>
        MountAsync(request, verifyDirectory: false, cancellationToken);

    private async Task<StorageVolumeDto> MountAsync(
        CloudMountRequest request, bool verifyDirectory, CancellationToken cancellationToken, bool restoring = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var providerId = CloudProviderIds.Normalize(request.Config?.Provider);
        if (!_factories.TryGetValue(providerId, out var factory))
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"暂不支持云存储协议「{CloudProviderIds.GetDisplayName(providerId)}」，当前使用标准 WebDAV 协议挂载。");
        }

        var rawConfig = request.Config ?? new CloudMountConfigDto { Provider = providerId };
        var effectiveEndpoint = (rawConfig.Endpoint ?? string.Empty).Trim().TrimEnd('/');
        var isBuiltInGatewayMount = string.Equals(
            request.CredentialKey?.Trim(),
            CloudWebDavGatewayService.ManagedCredentialKey,
            StringComparison.Ordinal);

        if (isBuiltInGatewayMount && _gatewayService is not null)
        {
            if (effectiveEndpoint.Length > 0 && !_gatewayService.IsGatewayEndpoint(effectiveEndpoint))
            {
                throw new StorageException(StorageErrorCode.InvalidOperation, "云盘连接地址无效。");
            }
            var gatewayStatus = await _gatewayService.EnsureRunningAsync(autoInstall: true, cancellationToken).ConfigureAwait(false);
            effectiveEndpoint = string.IsNullOrWhiteSpace(effectiveEndpoint)
                ? gatewayStatus.Endpoint
                : _gatewayService.RewriteEndpointToActivePort(effectiveEndpoint);
        }

        var normalizedRoot = string.IsNullOrWhiteSpace(rawConfig.BucketOrRoot)
            ? StoragePath.Root
            : StoragePath.Normalize(rawConfig.BucketOrRoot);
        var normalizedConfig = rawConfig with
        {
            Provider = providerId,
            Endpoint = effectiveEndpoint,
            BucketOrRoot = normalizedRoot,
            SyncMode = string.IsNullOrWhiteSpace(rawConfig.SyncMode) ? "直连挂载" : rawConfig.SyncMode.Trim(),
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var credentialPayload = ResolveCredentials(providerId, request.Credentials, request.CredentialKey);
            var accountForId = normalizedConfig.Account?.Trim();
            if (string.IsNullOrWhiteSpace(accountForId) &&
                !(isBuiltInGatewayMount && request.VolumeId?.StartsWith(ManagedVolumePrefix, StringComparison.Ordinal) == true))
            {
                accountForId = credentialPayload.Username?.Trim();
            }
            var configWithAccount = string.IsNullOrWhiteSpace(normalizedConfig.Account) && !string.IsNullOrWhiteSpace(accountForId)
                ? normalizedConfig with { Account = accountForId }
                : normalizedConfig;

            var credentialDiscriminator = string.IsNullOrWhiteSpace(accountForId)
                ? BuildCredentialDiscriminator(request.CredentialKey, credentialPayload)
                : null;

            var volumeId = string.IsNullOrWhiteSpace(request.VolumeId)
                ? BuildDeterministicVolumeId(providerId, configWithAccount, credentialDiscriminator)
                : StoragePath.ValidateVolumeId(request.VolumeId);

            if (_providers.ContainsKey(volumeId) || _registry.TryGetProvider(volumeId, out _))
            {
                throw new StorageException(
                    StorageErrorCode.VolumeAlreadyRegistered,
                    $"云盘存储卷 '{volumeId}' 已挂载。",
                    volumeId: volumeId);
            }

            var hasSecret = HasSensitiveMaterial(credentialPayload);
            var credentialKey = string.IsNullOrWhiteSpace(request.CredentialKey)
                ? (hasSecret ? $"cloud:{providerId.ToLowerInvariant()}:{volumeId}" : string.Empty)
                : request.CredentialKey.Trim();

            var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
                ? BuildDefaultDisplayName(providerId, configWithAccount)
                : request.DisplayName.Trim();

            if (isBuiltInGatewayMount)
            {
                await EnsureGoogleDriveBrokerReadyAsync(volumeId, cancellationToken).ConfigureAwait(false);
            }

            var mountContext = new CloudProviderMountContext
            {
                VolumeId = volumeId,
                DisplayName = displayName,
                CredentialKey = credentialKey,
                Config = configWithAccount,
                VerifyManagedRootListing = restoring && isBuiltInGatewayMount,
                Credentials = credentialPayload,
                GoogleUploadGrant = _gatewayService?.GoogleUploadGrant(volumeId, configWithAccount, credentialKey),
                PersistCredentialsAsync = !string.IsNullOrWhiteSpace(credentialKey)
                    ? updated =>
                    {
                        SaveEncryptedCredential(credentialKey, updated, $"{displayName} ({providerId})");
                        return Task.CompletedTask;
                    }
                    : null,
                HttpClient = _httpClientFactory?.Invoke(),
            };

            if (mountContext.CredentialKey == CloudWebDavGatewayService.ManagedCredentialKey && _gatewayService is not null)
                mountContext = mountContext with { ManagedDavAccess = await _gatewayService.GetDavWriteAccessAsync(mountContext, cancellationToken).ConfigureAwait(false) };
            var provider = await factory.CreateAndVerifyAsync(mountContext, cancellationToken).ConfigureAwait(false);

            if (verifyDirectory)
            {
                try
                {
                    await provider.ListDirectoryAsync(StoragePath.Root, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await provider.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            if (hasSecret && !isBuiltInGatewayMount && !string.IsNullOrWhiteSpace(credentialKey))
            {
                SaveEncryptedCredential(credentialKey, credentialPayload, $"{displayName} ({providerId})");
            }

            provider.ConnectionStateChanged += OnProviderConnectionStateChanged;
            _registry.Register(provider, replaceExisting: false);
            _providers[volumeId] = provider;

            var snapshot = provider.ToVolumeDtoSnapshot();
            if (snapshot.CloudConfig is not null)
            {
                _configStore.UpsertSavedCloudMount(new SavedCloudMountDto
                {
                    VolumeId = volumeId,
                    DisplayName = displayName,
                    Config = snapshot.CloudConfig,
                    AutoMount = request.AutoMount,
                    CredentialKey = string.IsNullOrWhiteSpace(credentialKey) ? null : credentialKey,
                    LastMountedAtUtc = DateTimeOffset.UtcNow,
                });
            }

            _logger.LogInformation(
                "Mounted cloud volume {VolumeId} ({Provider}, endpoint={Endpoint}, root={Root})",
                volumeId,
                providerId,
                snapshot.CloudConfig?.Endpoint ?? "-",
                normalizedRoot);

            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> UnmountAsync(
        string volumeId,
        bool removeSaved = false,
        CancellationToken cancellationToken = default,
        bool preserveAutoMount = false)
    {
        ThrowIfDisposed();
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = _configStore.GetSnapshot().SavedCloudMounts
                .FirstOrDefault(m => string.Equals(m.VolumeId, validVolumeId, StringComparison.Ordinal));
            if (removeSaved && _gatewayService is not null &&
                saved?.CredentialKey == CloudWebDavGatewayService.ManagedCredentialKey &&
                validVolumeId.StartsWith(ManagedVolumePrefix, StringComparison.Ordinal) &&
                long.TryParse(validVolumeId.AsSpan(ManagedVolumePrefix.Length), out var storageId))
            {
                await _gatewayService.RemoveCloudDriveAsync(storageId, saved.Config.BucketOrRoot, cancellationToken)
                    .ConfigureAwait(false);
                DeleteGoogleDriveCredentials(storageId, saved.Config.BucketOrRoot);
            }

            ICloudStorageProvider? removedProvider = null;
            if (_providers.TryRemove(validVolumeId, out var existing))
            {
                removedProvider = existing;
                existing.ConnectionStateChanged -= OnProviderConnectionStateChanged;
                _registry.Unregister(validVolumeId);
            }

            var removedSaved = false;
            if (removeSaved)
            {
                removedSaved = _configStore.RemoveSavedCloudMount(validVolumeId);
                var credKey = !string.IsNullOrWhiteSpace(removedProvider?.CredentialKey)
                    ? removedProvider!.CredentialKey
                    : saved?.CredentialKey;
                if (!string.IsNullOrWhiteSpace(credKey) &&
                    !string.Equals(credKey, CloudWebDavGatewayService.ManagedCredentialKey, StringComparison.Ordinal))
                {
                    _configStore.DeleteCredential(credKey);
                }
            }
            else if (saved is not null && !preserveAutoMount)
            {
                _configStore.SetSavedCloudAutoMount(validVolumeId, autoMount: false);
            }

            if (removedProvider is not null)
            {
                await removedProvider.DisposeAsync().ConfigureAwait(false);
                return true;
            }

            return removedSaved;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<StorageVolumeDto> ReconnectAsync(
        string volumeId,
        CancellationToken cancellationToken = default) =>
        ReconnectCoreAsync(volumeId, preserveAutoMount: false, cancellationToken);

    internal Task<StorageVolumeDto> RestoreTrayMountAsync(string volumeId) =>
        ReconnectCoreAsync(volumeId, preserveAutoMount: true, CancellationToken.None);

    private async Task<StorageVolumeDto> ReconnectCoreAsync(
        string volumeId, bool preserveAutoMount, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);

        if (_providers.TryGetValue(validVolumeId, out var active))
        {
            if (_gatewayService is not null &&
                string.Equals(active.CredentialKey, CloudWebDavGatewayService.ManagedCredentialKey, StringComparison.Ordinal))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var gatewayStatus = _gatewayService.GetStatus();
                    if (!gatewayStatus.Running && gatewayStatus.Installed)
                    {
                        gatewayStatus = await _gatewayService.StartAsync(cancellationToken).ConfigureAwait(false);
                    }

                    if (!gatewayStatus.Running)
                        throw new StorageException(StorageErrorCode.NetworkUnreachable, "本机云盘网关未运行，无法验证已挂载的目录。", validVolumeId, retryable: true);

                    await EnsureGoogleDriveBrokerReadyAsync(validVolumeId, cancellationToken).ConfigureAwait(false);
                    var expectedEndpoint = _gatewayService.RewriteEndpointToActivePort(active.Config.Endpoint);
                    if (!string.Equals(active.Config.Endpoint, expectedEndpoint, StringComparison.OrdinalIgnoreCase))
                    {
                        return await RebindGatewayProviderAsync(active, expectedEndpoint, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (StorageException ex)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReportManagedReconnectFailure(active, ex);
                    throw;
                }
            }

            return await VerifyReconnectedRootAsync(active, cancellationToken).ConfigureAwait(false);
        }

        var saved = _configStore.GetSnapshot().SavedCloudMounts
            .FirstOrDefault(m => string.Equals(m.VolumeId, validVolumeId, StringComparison.Ordinal));

        if (saved is null)
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotFound,
                $"未找到可重连的云盘存储卷 '{validVolumeId}'。",
                volumeId: validVolumeId);
        }

        return await MountAsync(new CloudMountRequest
        {
            VolumeId = saved.VolumeId,
            DisplayName = saved.DisplayName,
            Config = saved.Config,
            CredentialKey = saved.CredentialKey,
            AutoMount = !preserveAutoMount || saved.AutoMount,
        }, verifyDirectory: false, cancellationToken, restoring: true).ConfigureAwait(false);
    }

    private void ReportManagedReconnectFailure(ICloudStorageProvider provider, StorageException error)
    {
        if (provider is WebDavStorageProvider dav && _providers.TryGetValue(provider.VolumeId, out var registered) &&
            ReferenceEquals(provider, registered))
            dav.ReportConnectionFailure(error);
    }

    private static Task<StorageVolumeDto> VerifyReconnectedRootAsync(ICloudStorageProvider provider, CancellationToken cancellationToken) =>
        provider is WebDavStorageProvider dav && dav.CredentialKey == CloudWebDavGatewayService.ManagedCredentialKey
            ? dav.VerifyRootListingAsync(cancellationToken)
            : provider.RefreshQuotaAsync(cancellationToken);

    private void OnGatewayStateChanged(object? sender, CloudGatewayStatusDto status)
    {
        if (_disposed || !status.Running || _gatewayService is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RebindActiveGatewayProvidersAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to rebind active managed cloud volumes after gateway restart.");
            }
        });
    }

    private async Task RebindActiveGatewayProvidersAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _gatewayService is null)
        {
            return;
        }

        var managedProviders = _providers.Values
            .Where(p => string.Equals(p.CredentialKey, CloudWebDavGatewayService.ManagedCredentialKey, StringComparison.Ordinal))
            .ToArray();

        foreach (var provider in managedProviders)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                await EnsureGoogleDriveBrokerReadyAsync(provider.VolumeId, cancellationToken).ConfigureAwait(false);
                var expectedEndpoint = _gatewayService.RewriteEndpointToActivePort(provider.Config.Endpoint);
                if (string.Equals(provider.Config.Endpoint, expectedEndpoint, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await RebindGatewayProviderAsync(provider, expectedEndpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ex is StorageException storageError) ReportManagedReconnectFailure(provider, storageError);
                _logger.LogWarning(
                    ex,
                    "Failed to reconnect managed cloud volume {VolumeId} after gateway restart.",
                    provider.VolumeId);
            }
        }
    }

    private async Task<StorageVolumeDto> RebindGatewayProviderAsync(
        ICloudStorageProvider existingProvider,
        string newEndpoint,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (!_providers.TryGetValue(existingProvider.VolumeId, out var current))
            {
                throw new StorageException(
                    StorageErrorCode.VolumeNotFound,
                    $"云盘存储卷 '{existingProvider.VolumeId}' 已卸载。",
                    volumeId: existingProvider.VolumeId);
            }

            if (string.Equals(current.Config.Endpoint, newEndpoint, StringComparison.OrdinalIgnoreCase))
            {
                return await VerifyReconnectedRootAsync(current, cancellationToken).ConfigureAwait(false);
            }

            var providerId = CloudProviderIds.Normalize(current.ProviderId);
            if (!_factories.TryGetValue(providerId, out var factory))
            {
                throw new StorageException(
                    StorageErrorCode.UnsupportedOperation,
                    $"未找到云存储提供程序 '{providerId}'。");
            }

            var credentialPayload = ResolveCredentials(providerId, null, current.CredentialKey);
            var updatedConfig = current.Config with { Endpoint = newEndpoint };
            var mountContext = new CloudProviderMountContext
            {
                VolumeId = current.VolumeId,
                DisplayName = current.DisplayName,
                CredentialKey = current.CredentialKey,
                Config = updatedConfig,
                VerifyManagedRootListing = true,
                Credentials = credentialPayload,
                GoogleUploadGrant = _gatewayService?.GoogleUploadGrant(current.VolumeId, updatedConfig, current.CredentialKey),
                PersistCredentialsAsync = !string.IsNullOrWhiteSpace(current.CredentialKey)
                    ? updated =>
                    {
                        SaveEncryptedCredential(current.CredentialKey, updated, $"{current.DisplayName} ({providerId})");
                        return Task.CompletedTask;
                    }
                    : null,
                HttpClient = _httpClientFactory?.Invoke(),
            };

            if (mountContext.CredentialKey == CloudWebDavGatewayService.ManagedCredentialKey && _gatewayService is not null)
                mountContext = mountContext with { ManagedDavAccess = await _gatewayService.GetDavWriteAccessAsync(mountContext, cancellationToken).ConfigureAwait(false) };
            var replacement = await factory.CreateAndVerifyAsync(mountContext, cancellationToken).ConfigureAwait(false);

            current.ConnectionStateChanged -= OnProviderConnectionStateChanged;
            replacement.ConnectionStateChanged += OnProviderConnectionStateChanged;
            _registry.Register(replacement, replaceExisting: true);
            _providers[current.VolumeId] = replacement;

            var snapshot = replacement.ToVolumeDtoSnapshot();
            if (snapshot.CloudConfig is not null)
            {
                var existingSaved = _configStore.GetSnapshot().SavedCloudMounts
                    .FirstOrDefault(m => string.Equals(m.VolumeId, current.VolumeId, StringComparison.Ordinal));
                _configStore.UpsertSavedCloudMount(new SavedCloudMountDto
                {
                    VolumeId = current.VolumeId,
                    DisplayName = current.DisplayName,
                    Config = snapshot.CloudConfig,
                    AutoMount = existingSaved?.AutoMount ?? true,
                    CredentialKey = string.IsNullOrWhiteSpace(current.CredentialKey) ? null : current.CredentialKey,
                    LastMountedAtUtc = DateTimeOffset.UtcNow,
                });
            }

            await current.DisposeAsync().ConfigureAwait(false);
            _logger.LogInformation(
                "Rebound managed cloud volume {VolumeId} to updated built-in gateway endpoint {Endpoint}.",
                current.VolumeId,
                newEndpoint);

            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StorageVolumeDto> RefreshQuotaAsync(
        string volumeId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        if (!_providers.TryGetValue(validVolumeId, out var provider))
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotFound,
                $"云盘存储卷 '{validVolumeId}' 未挂载。",
                volumeId: validVolumeId);
        }

        return await provider.RefreshQuotaAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StorageVolumeDto>> AutoMountSavedAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var savedMounts = _configStore.GetSnapshot().SavedCloudMounts
            .Where(m => m.AutoMount)
            .ToArray();

        var mounted = new List<StorageVolumeDto>();
        foreach (var saved in savedMounts)
        {
            if (_providers.ContainsKey(saved.VolumeId))
            {
                continue;
            }

            try
            {
                var vol = await MountAsync(new CloudMountRequest
                {
                    VolumeId = saved.VolumeId,
                    DisplayName = saved.DisplayName,
                    Config = saved.Config,
                    CredentialKey = saved.CredentialKey,
                    AutoMount = true,
                }, verifyDirectory: false, cancellationToken, restoring: true).ConfigureAwait(false);
                mounted.Add(vol);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to auto-mount saved cloud volume {VolumeId} ({Provider}).",
                    saved.VolumeId,
                    saved.Config.Provider);
            }
        }

        return mounted;
    }

    private CloudCredentialPayload ResolveCredentials(
        string providerId,
        CloudCredentialsInputDto? input,
        string? existingCredentialKey)
    {
        if (input is not null && HasInputMaterial(input))
        {
            return new CloudCredentialPayload
            {
                Provider = providerId,
                Username = string.IsNullOrWhiteSpace(input.Username) ? null : input.Username.Trim(),
                Password = input.Password,
                BearerToken = string.IsNullOrWhiteSpace(input.BearerToken) ? null : input.BearerToken.Trim(),
                CookieHeader = string.IsNullOrWhiteSpace(input.CookieHeader) ? null : input.CookieHeader.Trim(),
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
        }

        if (!string.IsNullOrWhiteSpace(existingCredentialKey) &&
            _configStore.TryGetCredential(existingCredentialKey, out var rawJson) &&
            !string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<CloudCredentialPayload>(rawJson, CredentialJsonOptions);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch (JsonException)
            {
            }
        }

        return new CloudCredentialPayload
        {
            Provider = providerId,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    private static bool HasInputMaterial(CloudCredentialsInputDto input) =>
        !string.IsNullOrWhiteSpace(input.Username) ||
        !string.IsNullOrEmpty(input.Password) ||
        !string.IsNullOrWhiteSpace(input.BearerToken) ||
        !string.IsNullOrWhiteSpace(input.CookieHeader);

    private static bool HasSensitiveMaterial(CloudCredentialPayload payload) =>
        !string.IsNullOrWhiteSpace(payload.Username) ||
        !string.IsNullOrEmpty(payload.Password) ||
        !string.IsNullOrWhiteSpace(payload.BearerToken) ||
        !string.IsNullOrWhiteSpace(payload.CookieHeader);

    private void SaveEncryptedCredential(string credentialKey, CloudCredentialPayload payload, string label)
    {
        var json = JsonSerializer.Serialize(payload, CredentialJsonOptions);
        _configStore.SetCredential(credentialKey, json, label);
    }

    private static string BuildDefaultDisplayName(string providerId, CloudMountConfigDto config)
    {
        if (Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var uri))
        {
            return $"{CloudProviderIds.GetDisplayName(providerId)} · {uri.Host}";
        }

        return CloudProviderIds.GetDisplayName(providerId);
    }

    internal static string DeriveLoginUrl(string? presetId, string targetEndpoint)
    {
        if (string.IsNullOrWhiteSpace(targetEndpoint) ||
            !Uri.TryCreate(targetEndpoint.Trim(), UriKind.Absolute, out var uri))
        {
            return targetEndpoint;
        }

        if (string.Equals(presetId, "nextcloud", StringComparison.OrdinalIgnoreCase))
        {
            var path = uri.AbsolutePath;
            var davIdx = path.IndexOf("/remote.php/", StringComparison.OrdinalIgnoreCase);
            var basePrefix = davIdx >= 0 ? path[..davIdx] : string.Empty;
            var builder = new UriBuilder(uri)
            {
                Path = $"{basePrefix.TrimEnd('/')}/login",
                Query = string.Empty,
                Fragment = string.Empty,
            };
            return builder.Uri.AbsoluteUri;
        }

        return uri.AbsoluteUri;
    }

    internal static string NormalizeEndpointForVolumeId(string endpoint)
    {
        var trimmed = (endpoint ?? string.Empty).Trim().TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var scheme = uri.Scheme.ToLowerInvariant();
            var host = uri.Host.ToLowerInvariant();
            var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
            var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
            return $"{scheme}://{host}{portPart}{path}";
        }

        return trimmed;
    }

    private static string? BuildCredentialDiscriminator(string? credentialKey, CloudCredentialPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(credentialKey))
        {
            return $"credkey:{credentialKey.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(payload.BearerToken) || !string.IsNullOrWhiteSpace(payload.CookieHeader))
        {
            var raw = $"{payload.BearerToken ?? string.Empty}|{payload.CookieHeader ?? string.Empty}";
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
            return $"secret:{digest[..16]}";
        }

        return null;
    }

    private static string BuildDeterministicVolumeId(
        string providerId,
        CloudMountConfigDto config,
        string? credentialDiscriminator = null)
    {
        var normalizedEndpoint = NormalizeEndpointForVolumeId(config.Endpoint);
        var identity = !string.IsNullOrWhiteSpace(config.Account)
            ? config.Account.Trim()
            : (credentialDiscriminator ?? string.Empty);
        var seed = $"{providerId}|{normalizedEndpoint}|{config.BucketOrRoot}|{identity}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var shortHex = Convert.ToHexString(hash[..6]).ToLowerInvariant();
        return $"vol-cloud-{providerId.ToLowerInvariant()}-{shortHex}";
    }

    private void OnProviderConnectionStateChanged(object? sender, CloudConnectionStateChangedEventDto e)
    {
        ConnectionStateChanged?.Invoke(this, e);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_gatewayService is not null)
        {
            _gatewayService.StateChanged -= OnGatewayStateChanged;
            if (_gatewayService.PrepareGoogleBrokerForStartup == PrepareGoogleBrokerForStartup)
                _gatewayService.PrepareGoogleBrokerForStartup = null;
        }
        foreach (var provider in _providers.Values)
        {
            provider.ConnectionStateChanged -= OnProviderConnectionStateChanged;
            provider.Dispose();
        }

        _providers.Clear();
        DisposeGoogleTokenBroker();
        _gate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_gatewayService is not null)
        {
            _gatewayService.StateChanged -= OnGatewayStateChanged;
            if (_gatewayService.PrepareGoogleBrokerForStartup == PrepareGoogleBrokerForStartup)
                _gatewayService.PrepareGoogleBrokerForStartup = null;
        }
        foreach (var provider in _providers.Values)
        {
            provider.ConnectionStateChanged -= OnProviderConnectionStateChanged;
            await provider.DisposeAsync().ConfigureAwait(false);
        }

        _providers.Clear();
        DisposeGoogleTokenBroker();
        _gate.Dispose();
    }
}
