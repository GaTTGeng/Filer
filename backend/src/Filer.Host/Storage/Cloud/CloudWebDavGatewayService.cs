using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Filer.Host.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Storage.Cloud;

/// <summary>
/// Manages Filer's built-in local OpenList WebDAV gateway process so users can mount
/// Baidu Netdisk, AliyunDrive, OneDrive, and other cloud drives directly inside Filer
/// without deploying an external WebDAV server.
/// </summary>
public sealed class CloudWebDavGatewayService : IAsyncDisposable, IDisposable
{
    public const string EngineName = "OpenList";
    public const string ManagedCredentialKey = "cloud:gateway:admin";
    public const string ManagedAdminUsername = "admin";
    public const int DefaultPort = 15244;
    public const string DefaultReleaseApiUrl = "https://api.github.com/repos/OpenListTeam/OpenList/releases/latest";

    private static readonly TimeSpan StartupHealthTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StartupHealthPollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly AppConfigStore _configStore;
    private readonly ICloudGatewayEnvironment _environment;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _releaseApiUrl;
    private readonly ILogger<CloudWebDavGatewayService> _logger;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly Queue<string> _recentErrorLines = new();

    private IManagedGatewayProcess? _process;
    private CloudGatewayState _state = CloudGatewayState.NotInstalled;
    private int _activePort;
    private string? _activeBinaryPath;
    private string? _installedVersion;
    private string? _errorMessage;
    private bool _disposed;

    public event EventHandler<CloudGatewayStatusDto>? StateChanged;
    public event EventHandler<CloudGatewayProgressEventDto>? ProgressChanged;

    public CloudWebDavGatewayService(
        AppConfigStore configStore,
        ICloudGatewayEnvironment? environment = null,
        HttpClient? httpClient = null,
        string? releaseApiUrl = null,
        ILogger<CloudWebDavGatewayService>? logger = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _environment = environment ?? new DefaultCloudGatewayEnvironment();
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _releaseApiUrl = string.IsNullOrWhiteSpace(releaseApiUrl) ? DefaultReleaseApiUrl : releaseApiUrl.Trim();
        _logger = logger ?? NullLogger<CloudWebDavGatewayService>.Instance;

        var prefs = _configStore.GetSnapshot().CloudGateway;
        _activePort = prefs.Port is >= 1024 and <= 65535 ? prefs.Port : DefaultPort;
        RefreshInstalledStateUnsafe();
    }

    public string ManagedBinDirectory => Path.Combine(_environment.ManagedGatewayDirectory, "bin");
    public string DataDirectory => Path.Combine(_environment.ManagedGatewayDirectory, "data");
    public string ManagedBinaryPath => Path.Combine(ManagedBinDirectory, _environment.BinaryFileName);
    public string VersionFilePath => Path.Combine(ManagedBinDirectory, "openlist.version");

    public CloudGatewayStatusDto GetStatus()
    {
        lock (_stateGate)
        {
            if (_state is not CloudGatewayState.Installing and not CloudGatewayState.Starting and not CloudGatewayState.Stopping)
            {
                if (_process is not null && _process.HasExited)
                {
                    _process.Dispose();
                    _process = null;
                    if (_state == CloudGatewayState.Running)
                    {
                        _state = CloudGatewayState.Stopped;
                    }
                }

                if (_process is null && _state != CloudGatewayState.Error)
                {
                    RefreshInstalledStateUnsafe();
                }
            }

            return BuildStatusUnsafe();
        }
    }

    public bool IsGatewayEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) ||
            !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var isLoopback = string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        if (!isLoopback)
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return string.Equals(path, "/dav", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/dav/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Updates the loopback port of a gateway-managed endpoint if the built-in gateway restarted
    /// on a different local port.
    /// </summary>
    public string RewriteEndpointToActivePort(string endpoint)
    {
        var status = GetStatus();
        if (!status.Running || status.Port <= 0 || !IsGatewayEndpoint(endpoint))
        {
            return endpoint;
        }

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
        {
            return endpoint;
        }

        var builder = new UriBuilder(uri)
        {
            Scheme = Uri.UriSchemeHttp,
            Host = "127.0.0.1",
            Port = status.Port,
        };
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    public CloudGatewayPreferencesDto UpdatePreferences(CloudGatewayPreferencesPatchDto patch)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(patch);
        var updated = _configStore.UpdateCloudGatewayPreferences(patch);
        CloudGatewayStatusDto snapshot;
        lock (_stateGate)
        {
            if (_process is null)
            {
                _activePort = updated.Port;
                RefreshInstalledStateUnsafe();
            }

            snapshot = BuildStatusUnsafe();
        }

        StateChanged?.Invoke(this, snapshot);
        return updated;
    }

    public async Task<CloudGatewayStatusDto> InstallAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = ResolveBinaryPath();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                CloudGatewayStatusDto alreadyInstalled;
                lock (_stateGate)
                {
                    _activeBinaryPath = existing;
                    _installedVersion = ReadVersionFileSafe();
                    if (_process is null)
                    {
                        _state = CloudGatewayState.Stopped;
                    }

                    _errorMessage = null;
                    alreadyInstalled = BuildStatusUnsafe();
                }

                StateChanged?.Invoke(this, alreadyInstalled);
                return alreadyInstalled;
            }

            SetStateAndNotify(CloudGatewayState.Installing, null);
            EmitProgress("checking", 5, 0, null, "正在获取内置 WebDAV 服务（OpenList）最新版本...");

            var release = await FetchLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
            var targetAssetName = _environment.ReleaseAssetName;
            var asset = release.Assets.FirstOrDefault(a =>
                            string.Equals(a.Name, targetAssetName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new StorageException(
                            StorageErrorCode.NetworkUnreachable,
                            $"未在 OpenList 发布包中找到适用于当前系统的安装包（{targetAssetName}）。");

            if (string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl) ||
                !Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var downloadUri) ||
                downloadUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    "OpenList 发布包下载地址无效。");
            }

            Directory.CreateDirectory(ManagedBinDirectory);
            var tempArchivePath = Path.Combine(
                ManagedBinDirectory,
                $".download-{Guid.NewGuid():N}-{Path.GetFileName(targetAssetName)}");

            try
            {
                EmitProgress("downloading", 10, 0, asset.Size, $"正在下载 {EngineName} {release.TagName}...");
                var actualSha256 = await DownloadWithProgressAsync(downloadUri, tempArchivePath, asset.Size, cancellationToken)
                    .ConfigureAwait(false);

                var expectedSha256 = ParseSha256Digest(asset.Digest);
                if (!string.IsNullOrWhiteSpace(expectedSha256))
                {
                    EmitProgress("verifying", 88, asset.Size ?? 0, asset.Size, "正在校验安装包 SHA256 完整性...");
                    if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new StorageException(
                            StorageErrorCode.IoError,
                            $"内置 WebDAV 服务安装包校验失败（期望 {expectedSha256[..12]}...，实际 {actualSha256[..12]}...）。");
                    }
                }

                EmitProgress("extracting", 92, asset.Size ?? 0, asset.Size, "正在解压并初始化内置 WebDAV 服务...");
                var extractedBinaryPath = ExtractBinaryArchive(tempArchivePath, ManagedBinaryPath, _environment.BinaryFileName);
                _environment.MarkExecutable(extractedBinaryPath);

                if (!string.IsNullOrWhiteSpace(release.TagName))
                {
                    await File.WriteAllTextAsync(VersionFilePath, release.TagName.Trim(), cancellationToken)
                        .ConfigureAwait(false);
                }

                CloudGatewayStatusDto installedStatus;
                lock (_stateGate)
                {
                    _activeBinaryPath = extractedBinaryPath;
                    _installedVersion = release.TagName?.Trim();
                    _state = CloudGatewayState.Stopped;
                    _errorMessage = null;
                    installedStatus = BuildStatusUnsafe();
                }

                EmitProgress("completed", 100, asset.Size ?? 0, asset.Size, $"已安装内置 WebDAV 服务 {release.TagName}");
                StateChanged?.Invoke(this, installedStatus);
                return installedStatus;
            }
            finally
            {
                TryDeleteFile(tempArchivePath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to install built-in cloud WebDAV gateway.");
            var message = ex is StorageException ? ex.Message : $"安装内置 WebDAV 服务失败: {ex.Message}";
            EmitProgress("error", null, 0, null, message);
            SetStateAndNotify(CloudGatewayState.Error, message);
            throw ex is StorageException ? ex : new StorageException(StorageErrorCode.NetworkUnreachable, message, innerException: ex);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<CloudGatewayStatusDto> StartAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsProcessRunningUnsafe())
            {
                return BuildStatusUnsafe();
            }

            var binaryPath = ResolveBinaryPath();
            if (string.IsNullOrWhiteSpace(binaryPath))
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    "尚未安装内置 WebDAV 服务，请先点击「启动并连接」完成初始化。");
            }

            SetStateAndNotify(CloudGatewayState.Starting, null);
            Directory.CreateDirectory(DataDirectory);

            var prefs = _configStore.GetSnapshot().CloudGateway;
            int preferredPort;
            lock (_stateGate)
            {
                preferredPort = _activePort is >= 1024 and <= 65535 ? _activePort : prefs.Port;
            }

            var port = _environment.ResolveAvailableLoopbackPort(preferredPort);
            await EnsureGatewayConfigFileAsync(port, cancellationToken).ConfigureAwait(false);

            var (password, createdNewCredential) = EnsureManagedAdminPassword();
            var dbFilePath = Path.Combine(DataDirectory, "data.db");
            if (createdNewCredential || !File.Exists(dbFilePath))
            {
                var setPwdResult = await _environment.RunCommandAsync(
                    binaryPath,
                    ["admin", "set", password, "--data", DataDirectory],
                    DataDirectory,
                    cancellationToken).ConfigureAwait(false);

                if (setPwdResult.ExitCode != 0)
                {
                    var detail = !string.IsNullOrWhiteSpace(setPwdResult.StandardError)
                        ? setPwdResult.StandardError.Trim()
                        : setPwdResult.StandardOutput.Trim();
                    throw new StorageException(
                        StorageErrorCode.IoError,
                        $"初始化内置 WebDAV 服务凭据失败: {(string.IsNullOrWhiteSpace(detail) ? $"退出码 {setPwdResult.ExitCode}" : detail)}");
                }
            }

            lock (_stateGate)
            {
                _recentErrorLines.Clear();
                _activePort = port;
                _activeBinaryPath = binaryPath;
            }

            var process = _environment.StartServerProcess(
                binaryPath,
                ["server", "--data", DataDirectory],
                DataDirectory,
                line => _logger.LogDebug("[OpenList] {Line}", line),
                line =>
                {
                    _logger.LogWarning("[OpenList stderr] {Line}", line);
                    lock (_stateGate)
                    {
                        if (_recentErrorLines.Count >= 16)
                        {
                            _recentErrorLines.Dequeue();
                        }

                        _recentErrorLines.Enqueue(line);
                    }
                });

            process.Exited += OnGatewayProcessExited;
            lock (_stateGate)
            {
                _process = process;
            }

            var ready = await WaitForHealthAsync(port, process, cancellationToken).ConfigureAwait(false);
            if (!ready)
            {
                string? stderrTail;
                lock (_stateGate)
                {
                    stderrTail = _recentErrorLines.Count > 0 ? string.Join(" | ", _recentErrorLines.TakeLast(3)) : null;
                }

                await StopProcessInternalAsync().ConfigureAwait(false);
                var message = string.IsNullOrWhiteSpace(stderrTail)
                    ? "内置 WebDAV 服务启动超时，请稍后重试。"
                    : $"内置 WebDAV 服务启动失败: {stderrTail}";
                SetStateAndNotify(CloudGatewayState.Error, message);
                throw new StorageException(StorageErrorCode.NetworkTimeout, message);
            }

            CloudGatewayStatusDto runningStatus;
            lock (_stateGate)
            {
                _state = CloudGatewayState.Running;
                _errorMessage = null;
                runningStatus = BuildStatusUnsafe();
            }

            _logger.LogInformation("Built-in OpenList WebDAV gateway started on http://127.0.0.1:{Port}/dav (PID={Pid}).", port, process.ProcessId);
            StateChanged?.Invoke(this, runningStatus);
            return runningStatus;
        }
        catch (OperationCanceledException)
        {
            await StopProcessInternalAsync().ConfigureAwait(false);
            CloudGatewayStatusDto cancelledStatus;
            lock (_stateGate)
            {
                RefreshInstalledStateUnsafe();
                _errorMessage = null;
                cancelledStatus = BuildStatusUnsafe();
            }

            StateChanged?.Invoke(this, cancelledStatus);
            throw;
        }
        catch (Exception ex)
        {
            await StopProcessInternalAsync().ConfigureAwait(false);
            if (ex is not StorageException)
            {
                SetStateAndNotify(CloudGatewayState.Error, ex.Message);
                throw new StorageException(StorageErrorCode.IoError, $"启动内置 WebDAV 服务失败: {ex.Message}", innerException: ex);
            }

            SetStateAndNotify(CloudGatewayState.Error, ex.Message);
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<CloudGatewayStatusDto> EnsureRunningAsync(
        bool autoInstall = true,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var current = GetStatus();
        if (current.Running)
        {
            return current;
        }

        if (!current.Installed)
        {
            if (!autoInstall)
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    "尚未安装内置 WebDAV 服务。");
            }

            await InstallAsync(cancellationToken).ConfigureAwait(false);
        }

        return await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CloudGatewayStatusDto> StopAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetStateAndNotify(CloudGatewayState.Stopping, null);
            await StopProcessInternalAsync().ConfigureAwait(false);

            CloudGatewayStatusDto stoppedStatus;
            lock (_stateGate)
            {
                RefreshInstalledStateUnsafe();
                _errorMessage = null;
                stoppedStatus = BuildStatusUnsafe();
            }

            StateChanged?.Invoke(this, stoppedStatus);
            return stoppedStatus;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<CloudGatewayOpenAdminResult> OpenAdminUiAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var status = await EnsureRunningAsync(autoInstall: true, cancellationToken).ConfigureAwait(false);
        var (password, _) = EnsureManagedAdminPassword();
        _environment.OpenUrl(status.WebUiUrl);
        return new CloudGatewayOpenAdminResult
        {
            Opened = true,
            Url = status.WebUiUrl,
            AdminUsername = ManagedAdminUsername,
            AdminPassword = password,
            Status = status,
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopProcessSynchronously();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _lifecycleGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopProcessInternalAsync().ConfigureAwait(false);
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _lifecycleGate.Dispose();
    }

    private void OnGatewayProcessExited(object? sender, EventArgs e)
    {
        CloudGatewayStatusDto? notifyStatus = null;
        lock (_stateGate)
        {
            if (!ReferenceEquals(sender, _process))
            {
                return;
            }

            var exitCode = _process?.ExitCode ?? 0;
            _process?.Dispose();
            _process = null;

            if (_state == CloudGatewayState.Running)
            {
                _state = exitCode == 0 ? CloudGatewayState.Stopped : CloudGatewayState.Error;
                _errorMessage = exitCode == 0 ? null : $"内置 WebDAV 服务意外退出（退出码 {exitCode}）。";
                notifyStatus = BuildStatusUnsafe();
            }
        }

        if (notifyStatus is not null)
        {
            StateChanged?.Invoke(this, notifyStatus);
        }
    }

    private async Task StopProcessInternalAsync()
    {
        IManagedGatewayProcess? process;
        lock (_stateGate)
        {
            process = _process;
            _process = null;
        }

        if (process is null)
        {
            return;
        }

        process.Exited -= OnGatewayProcessExited;
        try
        {
            if (!process.HasExited)
            {
                process.KillTree();
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore shutdown races.
        }
        finally
        {
            process.Dispose();
        }
    }

    private void StopProcessSynchronously()
    {
        IManagedGatewayProcess? process;
        lock (_stateGate)
        {
            process = _process;
            _process = null;
        }

        if (process is null)
        {
            return;
        }

        process.Exited -= OnGatewayProcessExited;
        try
        {
            if (!process.HasExited)
            {
                process.KillTree();
            }
        }
        catch
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private async Task<bool> WaitForHealthAsync(
        int port,
        IManagedGatewayProcess process,
        CancellationToken cancellationToken)
    {
        var pingUri = new Uri($"http://127.0.0.1:{port}/ping");
        var deadline = DateTimeOffset.UtcNow + StartupHealthTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                return false;
            }

            try
            {
                using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestCts.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await _httpClient.GetAsync(pingUri, requestCts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Still booting; retry until deadline.
            }

            await Task.Delay(StartupHealthPollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private async Task EnsureGatewayConfigFileAsync(int port, CancellationToken cancellationToken)
    {
        var configPath = Path.Combine(DataDirectory, "config.json");
        JsonObject root;

        if (File.Exists(configPath))
        {
            try
            {
                var raw = await File.ReadAllTextAsync(configPath, cancellationToken).ConfigureAwait(false);
                root = JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
            }
            catch
            {
                root = new JsonObject();
            }
        }
        else
        {
            root = new JsonObject();
        }

        var scheme = root["scheme"] as JsonObject ?? new JsonObject();
        scheme["address"] = "127.0.0.1";
        scheme["http_port"] = port;
        scheme["https_port"] = -1;
        scheme["force_https"] = false;
        root["scheme"] = scheme;

        var serialized = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(
            configPath,
            serialized,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken).ConfigureAwait(false);
    }

    private (string Password, bool CreatedNew) EnsureManagedAdminPassword()
    {
        if (_configStore.TryGetCredential(ManagedCredentialKey, out var rawJson) &&
            !string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<CloudCredentialPayload>(rawJson, JsonOptions);
                if (existing is not null && !string.IsNullOrWhiteSpace(existing.Password))
                {
                    return (existing.Password, false);
                }
            }
            catch
            {
                // Re-generate below if corrupt.
            }
        }

        var password = GenerateStrongPassword(24);
        var payload = new CloudCredentialPayload
        {
            Provider = CloudProviderIds.WebDAV,
            PresetId = "builtin-gateway",
            Username = ManagedAdminUsername,
            Password = password,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        _configStore.SetCredential(ManagedCredentialKey, json, "内置 WebDAV 网关凭据");
        return (password, true);
    }

    private static string GenerateStrongPassword(int length)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[bytes[i] % alphabet.Length];
        }

        return new string(chars);
    }

    private string? ResolveBinaryPath()
    {
        var prefs = _configStore.GetSnapshot().CloudGateway;
        if (!string.IsNullOrWhiteSpace(prefs.CustomBinaryPath) && File.Exists(prefs.CustomBinaryPath))
        {
            return prefs.CustomBinaryPath;
        }

        var bundledSubdir = Path.Combine(_environment.AppBaseDirectory, "gateway", _environment.BinaryFileName);
        if (File.Exists(bundledSubdir))
        {
            return bundledSubdir;
        }

        var bundledRoot = Path.Combine(_environment.AppBaseDirectory, _environment.BinaryFileName);
        if (File.Exists(bundledRoot))
        {
            return bundledRoot;
        }

        if (File.Exists(ManagedBinaryPath))
        {
            return ManagedBinaryPath;
        }

        return null;
    }

    private void RefreshInstalledStateUnsafe()
    {
        var binaryPath = ResolveBinaryPath();
        _activeBinaryPath = binaryPath;
        _installedVersion = ReadVersionFileSafe();
        _state = string.IsNullOrWhiteSpace(binaryPath)
            ? CloudGatewayState.NotInstalled
            : CloudGatewayState.Stopped;
    }

    private string? ReadVersionFileSafe()
    {
        try
        {
            if (File.Exists(VersionFilePath))
            {
                var content = File.ReadAllText(VersionFilePath).Trim();
                return string.IsNullOrWhiteSpace(content) ? null : content;
            }
        }
        catch
        {
        }

        return null;
    }

    private bool IsProcessRunningUnsafe() => _process is not null && !_process.HasExited && _state == CloudGatewayState.Running;

    private CloudGatewayStatusDto BuildStatusUnsafe()
    {
        var running = _process is not null && !_process.HasExited && _state == CloudGatewayState.Running;
        var installed = !string.IsNullOrWhiteSpace(_activeBinaryPath) && File.Exists(_activeBinaryPath);
        var port = _activePort > 0 ? _activePort : DefaultPort;
        var prefs = _configStore.GetSnapshot().CloudGateway;

        return new CloudGatewayStatusDto
        {
            State = CloudGatewayStateNames.ToWireString(_state),
            Installed = installed,
            Running = running,
            EngineName = EngineName,
            Version = _installedVersion,
            BinaryPath = installed ? _activeBinaryPath : null,
            DataDirectory = DataDirectory,
            Port = port,
            Endpoint = $"http://127.0.0.1:{port}/dav",
            WebUiUrl = $"http://127.0.0.1:{port}/@manage/storages",
            ManagedCredentialKey = ManagedCredentialKey,
            AutoStart = prefs.AutoStart,
            ProcessId = running ? _process?.ProcessId : null,
            ErrorMessage = _errorMessage,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    private void SetStateAndNotify(CloudGatewayState state, string? errorMessage)
    {
        CloudGatewayStatusDto snapshot;
        lock (_stateGate)
        {
            _state = state;
            _errorMessage = errorMessage;
            snapshot = BuildStatusUnsafe();
        }

        StateChanged?.Invoke(this, snapshot);
    }

    private void EmitProgress(string stage, double? percent, long downloadedBytes, long? totalBytes, string message)
    {
        ProgressChanged?.Invoke(this, new CloudGatewayProgressEventDto
        {
            Stage = stage,
            Percent = percent,
            DownloadedBytes = downloadedBytes,
            TotalBytes = totalBytes,
            Message = message,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
    }

    private async Task<GitHubReleasePayload> FetchLatestReleaseAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _releaseApiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new StorageException(
                StorageErrorCode.NetworkUnreachable,
                $"获取 OpenList 最新版本失败（HTTP {(int)response.StatusCode}）。");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var payload = await JsonSerializer.DeserializeAsync<GitHubReleasePayload>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
        if (payload is null || payload.Assets is null || payload.Assets.Count == 0)
        {
            throw new StorageException(
                StorageErrorCode.NetworkUnreachable,
                "OpenList 发布信息为空，请稍后重试。");
        }

        return payload;
    }

    private async Task<string> DownloadWithProgressAsync(
        Uri downloadUri,
        string destinationPath,
        long? expectedSize,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new StorageException(
                StorageErrorCode.NetworkUnreachable,
                $"下载内置 WebDAV 服务失败（HTTP {(int)response.StatusCode}）。");
        }

        var totalBytes = response.Content.Headers.ContentLength ?? expectedSize;
        await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var targetStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[81920];
        long downloaded = 0;
        var lastReportUtc = DateTimeOffset.MinValue;
        while (true)
        {
            var read = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await targetStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            sha256.AppendData(buffer, 0, read);
            downloaded += read;

            var now = DateTimeOffset.UtcNow;
            if ((now - lastReportUtc).TotalMilliseconds >= 200)
            {
                lastReportUtc = now;
                var pct = totalBytes is > 0
                    ? Math.Clamp(10.0 + (downloaded / (double)totalBytes.Value) * 75.0, 10.0, 85.0)
                    : (double?)null;
                EmitProgress("downloading", pct, downloaded, totalBytes, $"正在下载 {EngineName}...");
            }
        }

        await targetStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
    }

    private static string ExtractBinaryArchive(string archivePath, string destinationBinaryPath, string targetFileName)
    {
        var tempOutput = $"{destinationBinaryPath}.tmp-{Guid.NewGuid():N}";
        try
        {
            if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(archivePath);
                var entry = zip.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), targetFileName, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    throw new StorageException(
                        StorageErrorCode.IoError,
                        $"下载的压缩包中未找到 {targetFileName}。");
                }

                entry.ExtractToFile(tempOutput, overwrite: true);
            }
            else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            {
                using var fileStream = File.OpenRead(archivePath);
                using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
                using var tarReader = new TarReader(gzipStream);
                var found = false;
                while (tarReader.GetNextEntry() is { } entry)
                {
                    if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile &&
                        string.Equals(Path.GetFileName(entry.Name), targetFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.ExtractToFile(tempOutput, overwrite: true);
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    throw new StorageException(
                        StorageErrorCode.IoError,
                        $"下载的归档包中未找到 {targetFileName}。");
                }
            }
            else
            {
                File.Copy(archivePath, tempOutput, overwrite: true);
            }

            File.Move(tempOutput, destinationBinaryPath, overwrite: true);
            return destinationBinaryPath;
        }
        finally
        {
            TryDeleteFile(tempOutput);
        }
    }

    private static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var trimmed = digest.Trim();
        const string prefix = "sha256:";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[prefix.Length..].Trim();
        }

        return trimmed.Length == 64 ? trimmed.ToLowerInvariant() : null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Filer", "1.1"));
        return client;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(CloudWebDavGatewayService));
        }
    }

    private sealed class GitHubReleasePayload
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubReleaseAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubReleaseAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public long? Size { get; set; }

        [JsonPropertyName("digest")]
        public string? Digest { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = string.Empty;
    }
}
