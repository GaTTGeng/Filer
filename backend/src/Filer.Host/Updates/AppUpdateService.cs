using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Filer.Host.Config;
using Filer.Host.Diagnostics;
using Filer.Host.Host;
using Filer.Host.Transfer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Updates;

/// <summary>
/// Checks configured HTTPS update endpoints (Tencent Cloud domestic mirror with
/// pinned SPKI first, then GitHub Releases fallback) for newer Filer versions,
/// downloads installers with progress reporting, verifies SHA256 against
/// SHA256SUMS.txt, and prepares isolated restarts without changing install scope.
/// </summary>
public sealed partial class AppUpdateService : IDisposable
{
    public const string DefaultRepositoryOwner = "GaTTGeng";
    public const string DefaultRepositoryName = "Filer";
    public const string DefaultDomesticMirrorHost = "124.222.25.118";
    public const string DefaultDomesticMirrorSpkiSha256 =
        "a199d804f898f405e6eeb61177cccb61b39f345bb81997fcdd9107aeb98b09c3";
    public const string DefaultDomesticLatestReleaseUrl = "https://124.222.25.118:8443/filer/updates/releases/latest";
    public const string DefaultDomesticReleasesPageUrl = "https://124.222.25.118:8443/filer/updates/releases";
    public const string DefaultGitHubLatestReleaseUrl = "https://api.github.com/repos/GaTTGeng/Filer/releases/latest";
    public const string DefaultLatestReleaseUrl = DefaultGitHubLatestReleaseUrl;
    public const string DefaultReleasesPageUrl = "https://github.com/GaTTGeng/Filer/releases";

    public static IReadOnlyList<string> DefaultLatestReleaseUrls { get; } =
    [
        DefaultDomesticLatestReleaseUrl,
        DefaultGitHubLatestReleaseUrl,
    ];

    private static readonly TimeSpan PerEndpointCheckTimeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions GitHubJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly AppConfigStore _configStore;
    private readonly IUpdateEnvironment _environment;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IReadOnlyList<string> _latestReleaseUrls;
    private readonly IReadOnlyList<Uri> _trustedReleasePagePrefixes;
    private readonly ILogger<AppUpdateService> _logger;
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _downloadLock = new(1, 1);

    private UpdateCheckResult? _lastCheck;
    private string? _lastCheckEndpointUrl;
    private UpdateDownloadProgressEvent _progress = new();
    private string? _verifiedInstallerPath;
    private string? _verifiedInstallerSha256;
    private string? _verifiedInstallerVersion;
    private CancellationTokenSource? _activeDownloadCts;
    private bool _disposed;

    public event EventHandler<UpdateDownloadProgressEvent>? ProgressChanged;
    public event EventHandler? StartupTrialConfirmed;

    public AppUpdateService(
        AppConfigStore configStore,
        IUpdateEnvironment? environment = null,
        HttpClient? httpClient = null,
        string? latestReleaseUrl = null,
        ILogger<AppUpdateService>? logger = null,
        IReadOnlyList<string>? latestReleaseUrls = null,
        TransferManager? transfers = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _environment = environment ?? new DefaultUpdateEnvironment();
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? CreateDefaultHttpClient(_environment.CurrentVersion);
        _latestReleaseUrls = ResolveEndpointUrls(latestReleaseUrl, latestReleaseUrls);
        _trustedReleasePagePrefixes = BuildTrustedReleasePagePrefixes(_latestReleaseUrls);
        _logger = logger ?? NullLogger<AppUpdateService>.Instance;
        _transfers = transfers;
        if (_environment is DefaultUpdateEnvironment { HasMachineUpdater: true } &&
            SemanticVersion.TryParse(_environment.CurrentVersion, out var installed))
        {
            var pendingStable = _configStore.GetSnapshot().Updates.StableReturnAfterUtc is not null;
            if (!pendingStable && _configStore.GetSnapshot().Updates.PreviewEnabled != installed.IsPrerelease)
                _configStore.UpdateUpdatePreferences(new() { PreviewEnabled = installed.IsPrerelease });
        }
        if (!_environment.IsTrial) ConfirmStableInstall();
    }

    public UpdatePreferencesDto ConfirmStartup()
    {
        var wasTrial = _environment.IsTrial;
        _environment.ConfirmStartup();
        ConfirmStableInstall();
        if (wasTrial) StartupTrialConfirmed?.Invoke(this, EventArgs.Empty);
        return _configStore.GetSnapshot().Updates;
    }

    private void ConfirmStableInstall()
    {
        if (SemanticVersion.TryParse(_environment.CurrentVersion, out var running) && !running.IsPrerelease &&
            _configStore.GetSnapshot().Updates.StableInstallTarget == running.ToString())
        {
            _configStore.ConfirmStableInstall(running.ToString());
        }
    }

    public UpdateStatusSnapshot GetStatus()
    {
        var installation = _environment.DetectInstallation();
        var config = _configStore.GetSnapshot();

        lock (_stateGate)
        {
            return new UpdateStatusSnapshot
            {
                CurrentVersion = _environment.CurrentVersion,
                InstallKind = installation.InstallKind,
                InstallScope = installation.InstallScope,
                Preferences = config.Updates,
                LastCheck = _lastCheck,
                Progress = _progress,
            };
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        bool includeSkipped = false,
        CancellationToken cancellationToken = default)
    {
        var installation = _environment.DetectInstallation();
        using var operation = BeginOperation(cancellationToken, out var channel);
        cancellationToken = operation.Token;
        var currentVersionRaw = _environment.CurrentVersion;
        var checkedAt = DateTimeOffset.UtcNow;

        if (!SemanticVersion.TryParse(currentVersionRaw, out var currentVersion))
        {
            currentVersion = new SemanticVersion(0, 0, 0);
        }

        var preferences = _configStore.GetSnapshot().Updates;
        string? machineCandidate = null;
        if (_environment is DefaultUpdateEnvironment { HasMachineUpdater: true } machine)
        {
            var signed = await machine.MachineStatusAsync(preferences.PreviewEnabled, cancellationToken).ConfigureAwait(false);
            if (signed.Result != "ready" || signed.Version is null)
            {
                return StoreCheckResult(channel, new UpdateCheckResult
                {
                    CurrentVersion = currentVersion.ToString(),
                    InstallKind = installation.InstallKind,
                    InstallScope = installation.InstallScope,
                    CheckedAtUtc = checkedAt,
                    Error = signed.Result switch
                    {
                        "unenrolled" => "首装版本尚未从签名源完成登记，请先同步当前版本的签名清单。",
                        "ready" => null,
                        _ => "暂时无法连接系统级签名更新服务。",
                    },
                });
            }
            machineCandidate = signed.Version;
        }
        if (preferences.PreviewEnabled || preferences.StableReturnAfterUtc is not null)
        {
            var result = await CheckChannelAsync(preferences, currentVersion, installation, includeSkipped,
                channel, cancellationToken, machineCandidate).ConfigureAwait(false);
            return result;
        }

        string? lastError = null;
        var sawDraftOrPrerelease = false;

        foreach (var endpointUrl in _latestReleaseUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var probe = machineCandidate is null
                ? await ProbeEndpointReleaseAsync(endpointUrl, currentVersion, cancellationToken).ConfigureAwait(false)
                : await ProbeMachineReleaseAsync(endpointUrl, machineCandidate, currentVersion, cancellationToken)
                    .ConfigureAwait(false);

            if (probe.IsDraftOrPrerelease)
            {
                sawDraftOrPrerelease = true;
                continue;
            }

            if (probe.Release is null)
            {
                lastError = probe.Error;
                continue;
            }

            RecordLastChecked(checkedAt);

            var releaseInfo = probe.Release;
            var latestVersion = probe.ParsedVersion;
            var isNewer = latestVersion > currentVersion;
            var skippedVersion = _configStore.GetSnapshot().Updates.SkippedVersion;
            var isSkipped = !string.IsNullOrWhiteSpace(skippedVersion) &&
                            SemanticVersion.TryParse(skippedVersion, out var parsedSkipped) &&
                            parsedSkipped == latestVersion;

            var updateAvailable = isNewer && (includeSkipped || !isSkipped);

            string? cachedFilePath = null;
            lock (_stateGate)
            {
                if (_verifiedInstallerVersion == releaseInfo.Version &&
                    !string.IsNullOrWhiteSpace(_verifiedInstallerPath) &&
                    File.Exists(_verifiedInstallerPath))
                {
                    cachedFilePath = _verifiedInstallerPath;
                }
            }

            return StoreCheckResult(channel,
                new UpdateCheckResult
                {
                    CurrentVersion = currentVersion.ToString(),
                    InstallKind = installation.InstallKind,
                    InstallScope = installation.InstallScope,
                    UpdateAvailable = updateAvailable,
                    IsSkipped = isSkipped,
                    CheckedAtUtc = checkedAt,
                    Release = releaseInfo,
                    DownloadedFilePath = cachedFilePath,
                },
                endpointUrl);
        }

        if (sawDraftOrPrerelease)
        {
            RecordLastChecked(checkedAt);
            return StoreCheckResult(channel, new UpdateCheckResult
            {
                CurrentVersion = currentVersion.ToString(),
                InstallKind = installation.InstallKind,
                InstallScope = installation.InstallScope,
                UpdateAvailable = false,
                CheckedAtUtc = checkedAt,
            });
        }

        var errorMessage = _latestReleaseUrls.Count > 1
            ? $"无法连接到更新服务器（已尝试国内端点与 GitHub Releases）：{lastError ?? "请检查网络连接后重试。"}"
            : (lastError ?? "无法连接到更新服务器，请检查网络连接后重试。");

        return StoreCheckResult(channel, new UpdateCheckResult
        {
            CurrentVersion = currentVersion.ToString(),
            InstallKind = installation.InstallKind,
            InstallScope = installation.InstallScope,
            UpdateAvailable = false,
            CheckedAtUtc = checkedAt,
            Error = errorMessage,
        });
    }

    public async Task<UpdateDownloadResult> DownloadUpdateAsync(
        string? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = BeginOperation(cancellationToken, out var channel);
        cancellationToken = operation.Token;
        await _downloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (checkResult, checkedEndpointUrl) = GetLastCheckWithEndpoint();
            if (checkResult?.Release is null)
            {
                checkResult = await CheckForUpdatesAsync(includeSkipped: true, cancellationToken).ConfigureAwait(false);
                (_, checkedEndpointUrl) = GetLastCheckWithEndpoint();
            }

            var release = checkResult.Release
                ?? throw new InvalidOperationException(checkResult.Error ?? "未找到可用的更新版本信息。");

            if (!checkResult.UpdateAvailable)
            {
                throw new InvalidOperationException("当前通道没有可用更新。");
            }

            if (!string.IsNullOrWhiteSpace(expectedVersion) &&
                (!SemanticVersion.TryParse(expectedVersion, out var reqVer) || reqVer.ToString() != release.Version))
            {
                throw new InvalidOperationException(
                    $"请求下载的版本（{expectedVersion}）与最新检测到的版本（{release.Version}）不一致，请先重新检查更新。");
            }

            _ = release.InstallerAsset
                ?? throw new InvalidOperationException($"版本 v{release.Version} 未提供 Windows 安装包资产。");
            _ = release.ChecksumsAsset
                ?? throw new InvalidOperationException($"版本 v{release.Version} 缺少 SHA256SUMS.txt 校验文件，已中止更新。");

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_stateGate)
            {
                RequireCurrentChannel(channel);
                _activeDownloadCts = linkedCts;
            }

            var ct = linkedCts.Token;
            var cacheDir = _environment.UpdatesCacheDirectory;
            Directory.CreateDirectory(cacheDir);

            try
            {
                try
                {
                    return await DownloadAndVerifyReleaseAsync(release, cacheDir, channel, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (UpdateIntegrityException integrityEx)
                {
                    throw new InvalidOperationException(integrityEx.Message, integrityEx);
                }
                catch (Exception primaryEx) when (_latestReleaseUrls.Count > 1)
                {
                    _logger.LogWarning(
                        primaryEx,
                        "Primary update download failed from {Endpoint}; attempting fallback endpoints for v{Version}.",
                        checkedEndpointUrl ?? "unknown",
                        release.Version);

                    if (!SemanticVersion.TryParse(_environment.CurrentVersion, out var currentVer))
                    {
                        currentVer = new SemanticVersion(0, 0, 0);
                    }

                    SemanticVersion.TryParse(release.Version, out var targetVersion);
                    Exception lastFailure = primaryEx;

                    foreach (var fallbackEndpointUrl in _latestReleaseUrls)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.Equals(fallbackEndpointUrl, checkedEndpointUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        EmitProgress(channel, new UpdateDownloadProgressEvent
                        {
                            Version = release.Version,
                            Phase = UpdateProgressPhases.Downloading,
                            BytesReceived = 0,
                            TotalBytes = release.InstallerAsset?.SizeBytes > 0 ? release.InstallerAsset.SizeBytes : null,
                            Percent = 0,
                            Message = "当前更新端点连接异常，正在切换备用端点...",
                        });

                        var fallbackRelease = await ResolveFallbackReleaseAsync(
                                fallbackEndpointUrl,
                                release.TagName,
                                targetVersion,
                                currentVer,
                                ct)
                            .ConfigureAwait(false);
                        if (fallbackRelease is null || fallbackRelease.CommitSha != release.CommitSha)
                        {
                            continue;
                        }

                        try
                        {
                            var downloadResult = await DownloadAndVerifyReleaseAsync(fallbackRelease, cacheDir, channel, ct)
                                .ConfigureAwait(false);

                            lock (_stateGate)
                            {
                                if (_lastCheck is not null && ReferenceEquals(_lastCheck.Release, release))
                                {
                                    _lastCheck = _lastCheck with { Release = fallbackRelease };
                                    _lastCheckEndpointUrl = fallbackEndpointUrl;
                                }
                            }

                            return downloadResult;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (UpdateIntegrityException integrityEx)
                        {
                            throw new InvalidOperationException(integrityEx.Message, integrityEx);
                        }
                        catch (Exception fallbackEx)
                        {
                            _logger.LogWarning(
                                fallbackEx,
                                "Fallback update download from {Endpoint} also failed.",
                                fallbackEndpointUrl);
                            lastFailure = fallbackEx;
                        }
                    }

                    throw lastFailure;
                }
            }
            catch (OperationCanceledException)
            {
                EmitProgress(channel, new UpdateDownloadProgressEvent
                {
                    Version = release.Version,
                    Phase = UpdateProgressPhases.Cancelled,
                    BytesReceived = 0,
                    TotalBytes = release.InstallerAsset?.SizeBytes > 0 ? release.InstallerAsset.SizeBytes : null,
                    Percent = 0,
                    Message = "已取消更新下载。",
                });
                throw;
            }
            catch (Exception ex)
            {
                if (_progress.Phase != UpdateProgressPhases.Error)
                {
                    EmitProgress(channel, new UpdateDownloadProgressEvent
                    {
                        Version = release.Version,
                        Phase = UpdateProgressPhases.Error,
                        BytesReceived = 0,
                        TotalBytes = release.InstallerAsset?.SizeBytes > 0 ? release.InstallerAsset.SizeBytes : null,
                        Percent = 0,
                        Message = ex.Message,
                    });
                }
                throw;
            }
            finally
            {
                lock (_stateGate)
                {
                    if (ReferenceEquals(_activeDownloadCts, linkedCts))
                    {
                        _activeDownloadCts = null;
                    }
                }
            }
        }
        finally
        {
            _downloadLock.Release();
        }
    }

    public bool CancelDownload()
    {
        CancellationTokenSource? cts;
        lock (_stateGate)
        {
            cts = _activeDownloadCts;
        }

        if (cts is null)
        {
            return false;
        }

        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public Task<UpdateInstallResult> InstallUpdateAsync(
        string? expectedVersion = null, CancellationToken cancellationToken = default) =>
        InstallUpdateAsync(expectedVersion, reopen: true, cancellationToken);

    public string? ReadyVersionOnExit
    {
        get
        {
            lock (_stateGate)
                return !_installing && !_environment.IsTrial &&
                    _lastCheck is { UpdateAvailable: true, IsSkipped: false, RestartInterrupted: false,
                        ManualUpdateReason: null, Release: { } release } &&
                    release.Version == _verifiedInstallerVersion && _verifiedInstallerPath is { } installerPath &&
                    File.Exists(installerPath) && _environment.SupportsBackgroundUpdate(installerPath)
                    ? release.Version : null;
        }
    }

    public async Task<bool> PrepareUpdateOnExitAsync(string version)
    {
        if (ReadyVersionOnExit != version) return false;
        var result = await InstallUpdateAsync(version, reopen: false, CancellationToken.None)
            .ConfigureAwait(false);
        return result.Launched;
    }

    private async Task<UpdateInstallResult> InstallUpdateAsync(
        string? expectedVersion, bool reopen, CancellationToken cancellationToken)
    {
        using var operation = BeginOperation(cancellationToken, out var channel);
        await _downloadLock.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            lock (_stateGate)
            {
                RequireCurrentChannel(channel);
                if (_installing)
                {
                    throw new InvalidOperationException("安装程序已启动。");
                }
                _activeDownloadCts = operation;
            }

            return await InstallWhenIdleAsync(expectedVersion, channel, operation.Token, reopen).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            EmitProgress(channel, new UpdateDownloadProgressEvent
            {
                Version = expectedVersion ?? string.Empty,
                Phase = UpdateProgressPhases.Cancelled,
                Message = "已取消本次安装。",
            });
            throw;
        }
        catch (Exception ex)
        {
            if (GetStatus().Progress.Phase == UpdateProgressPhases.Waiting)
            {
                EmitProgress(channel, new UpdateDownloadProgressEvent
                {
                    Version = expectedVersion ?? string.Empty,
                    Phase = UpdateProgressPhases.Error,
                    Message = ex.Message,
                });
            }
            throw;
        }
        finally
        {
            lock (_stateGate)
            {
                _activeDownloadCts = null;
            }
            _downloadLock.Release();
        }
    }

    private async Task<UpdateInstallResult> InstallWhenIdleAsync(
        string? expectedVersion, CancellationToken channel, CancellationToken cancellationToken, bool reopen)
    {
        var installation = _environment.DetectInstallation();
        if (!string.Equals(installation.InstallKind, UpdateInstallKinds.Installed, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "当前运行的是便携版（Portable），不支持自动静默覆盖安装，请前往 Release 页面下载新版压缩包手动替换。");
        }

        string? installerPath;
        string? expectedSha256;
        string? version;
        lock (_stateGate)
        {
            installerPath = _verifiedInstallerPath;
            expectedSha256 = _verifiedInstallerSha256;
            version = _verifiedInstallerVersion;
        }

        if (string.IsNullOrWhiteSpace(installerPath) ||
            string.IsNullOrWhiteSpace(expectedSha256) ||
            !File.Exists(installerPath))
        {
            const string missingMessage = "尚未下载并校验安装包，请先下载更新。";
            InvalidateCachedInstallerState(channel, version ?? expectedVersion, missingMessage);
            throw new InvalidOperationException(missingMessage);
        }

        if (version is null || (!string.IsNullOrWhiteSpace(expectedVersion) &&
            (!SemanticVersion.TryParse(expectedVersion, out var reqVer) || reqVer.ToString() != version)))
        {
            throw new InvalidOperationException(
                $"已下载的安装包版本（v{version}）与请求安装的版本（v{expectedVersion}）不一致。");
        }

        if (_transfers is not null && !_transfers.TryBeginUpdate())
        {
            EmitProgress(channel, new UpdateDownloadProgressEvent
            {
                Version = version,
                Phase = UpdateProgressPhases.Waiting,
                Percent = 100,
                Sha256Verified = true,
                Message = reopen ? "正在等待文件传输完成，随后将安装并重启。"
                    : "正在等待文件传输完成，随后将退出并更新。",
            });
            do
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
            while (!_transfers.TryBeginUpdate());
        }

        try
        {
            // Re-check the bytes *after* any wait and keep channel changes atomic with handoff.
            // Bridge the hash check and the restart transaction's package lease without a write gap.
            using var package = File.Open(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var currentSha256 = Convert.ToHexString(await SHA256.HashDataAsync(package, cancellationToken)
                .ConfigureAwait(false));
            if (!string.Equals(currentSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                package.Dispose();
                TryDeleteFile(installerPath);
                const string tamperedMessage = "安装前二次 SHA256 校验失败，安装包可能已被篡改，已中止安装。";
                InvalidateCachedInstallerState(channel, version, tamperedMessage);
                throw new InvalidOperationException(tamperedMessage);
            }

            if (!reopen && !_environment.SupportsBackgroundUpdate(installerPath))
                throw new InvalidOperationException("此安装包不支持退出后后台更新。");
            if (_environment.ManualUpdateReason(version, installerPath) is { } manual)
                throw new InvalidOperationException(manual);
            lock (_stateGate)
            {
                RequireCurrentChannel(channel);
                cancellationToken.ThrowIfCancellationRequested();
                var prefs = _configStore.GetSnapshot().Updates;
                var release = _lastCheck?.Release;
                if (_lastCheck?.UpdateAvailable != true || release is null || release.Version != version ||
                    (!reopen && (_lastCheck.IsSkipped || _lastCheck.RestartInterrupted ||
                        prefs.SkippedVersion == version)) ||
                    prefs.PreviewEnabled != (release.CommitSha is not null) ||
                    (prefs.StableReturnAfterUtc is { } cutoff &&
                        (release.PublishedAtUtc is null || release.PublishedAtUtc <= cutoff)))
                {
                    throw new InvalidOperationException("更新已失效，请重新检查当前通道。");
                }

                if (prefs.PreviewEnabled || prefs.StableReturnAfterUtc is not null)
                {
                    _configStore.RecordChannelInstall(version, release.PublishedAtUtc, release.ReleaseId);
                }
                _environment.PrepareRestart(installerPath, version);
                _installing = true;
            }
        }
        catch
        {
            _transfers?.AbortUpdate();
            throw;
        }

        EmitProgress(channel, new UpdateDownloadProgressEvent
        {
            Version = version ?? string.Empty,
            Phase = UpdateProgressPhases.Installing,
            BytesReceived = new FileInfo(installerPath).Length,
            TotalBytes = new FileInfo(installerPath).Length,
            Percent = 100,
            DownloadedFilePath = installerPath,
            Sha256Verified = true,
            Message = reopen ? "正在保存状态并重启 Filer…" : "正在退出并应用更新…",
        });

        if (reopen) _environment.RequestAppShutdown();

        return new UpdateInstallResult
        {
            Launched = true,
            InstallerPath = installerPath,
            InstallScope = installation.InstallScope,
            Message = reopen ? "Filer 将在更新后自动重新打开。" : "Filer 将在退出后更新。",
        };
    }

    internal async Task RevealDownloadedUpdateAsync(
        string? expectedVersion, Action<string> reveal, CancellationToken cancellationToken)
    {
        using var operation = BeginOperation(cancellationToken, out var channel);
        var ct = operation.Token;
        if (_environment.DetectInstallation().InstallKind != UpdateInstallKinds.Installed ||
            !SemanticVersion.TryParse(expectedVersion, out var requested))
        {
            throw new InvalidOperationException("没有可以显示的安装包，请先下载更新。");
        }

        var version = requested.ToString();
        string path;
        string sha;
        lock (_stateGate)
        {
            RequireCurrentChannel(channel);
            if (_lastCheck is not { UpdateAvailable: true } check || check.Release?.Version != version ||
                _verifiedInstallerVersion != version || _verifiedInstallerPath is not { } cached ||
                _verifiedInstallerSha256 is not { } verified || !File.Exists(cached))
            {
                throw new InvalidOperationException("没有可以显示的安装包，请先下载更新。");
            }

            path = cached;
            sha = verified;
        }

        using var package = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(package, ct).ConfigureAwait(false));
        if (!string.Equals(actual, sha, StringComparison.OrdinalIgnoreCase))
        {
            InvalidateCachedInstallerState(channel, version, "安装包已改变，请重新下载。");
            throw new InvalidOperationException("安装包已改变，请重新下载。");
        }

        lock (_stateGate)
        {
            RequireCurrentChannel(channel);
            ct.ThrowIfCancellationRequested();
            if (_lastCheck is not { UpdateAvailable: true } check || check.Release?.Version != version ||
                _verifiedInstallerPath != path || _verifiedInstallerVersion != version ||
                _verifiedInstallerSha256 != sha)
            {
                throw new InvalidOperationException("此更新已经失效，请重新检查更新。");
            }

            // Reveal only. The renderer cannot supply a path or invoke an elevated installer.
            reveal(path);
        }
    }

    public string OpenReleasePage(string? url = null)
    {
        var target = string.IsNullOrWhiteSpace(url)
            ? GetLastCheckOrNull()?.Release?.HtmlUrl ?? DefaultReleasesPageUrl
            : url.Trim();

        if (!IsTrustedReleasePageUrl(target))
        {
            target = DefaultReleasesPageUrl;
        }

        _environment.OpenUrl(target);
        return target;
    }

    internal async Task<EndpointProbeResult> ProbeMachineReleaseAsync(
        string latestEndpointUrl, string authorizedVersion, SemanticVersion currentVersion,
        CancellationToken cancellationToken)
    {
        if (!RestartLayout.ValidVersion(authorizedVersion) ||
            !SemanticVersion.TryParse(authorizedVersion, out var version) || version.ToString() != authorizedVersion)
            return EndpointProbeResult.Failed("签名更新版本不正确。");

        // The ordinary latest release can already be newer than the independently signed feed.
        var tag = $"v{authorizedVersion}";
        var release = await ResolveFallbackReleaseAsync(latestEndpointUrl, tag, version, currentVersion,
            cancellationToken).ConfigureAwait(false);
        return release is not null && release.TagName == tag
            ? EndpointProbeResult.Succeeded(release, version)
            : EndpointProbeResult.Failed("暂时找不到已签名版本的发布资产。");
    }

    private async Task<UpdateReleaseInfo?> ResolveFallbackReleaseAsync(
        string fallbackEndpointUrl,
        string targetTagName,
        SemanticVersion targetVersion,
        SemanticVersion currentVersion,
        CancellationToken cancellationToken)
    {
        var isPreview = targetVersion.IsPrerelease;
        if (isPreview && fallbackEndpointUrl != DefaultGitHubLatestReleaseUrl)
        {
            fallbackEndpointUrl = PreviewEndpoint(fallbackEndpointUrl);
        }

        foreach (var candidateUrl in BuildTagReleaseCandidateUrls(fallbackEndpointUrl, targetTagName, targetVersion))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (isPreview && candidateUrl == DefaultGitHubLatestReleaseUrl)
            {
                continue; // Never consult the stable latest endpoint for a preview fallback.
            }
            var probe = await ProbeEndpointReleaseAsync(candidateUrl, currentVersion, cancellationToken, isPreview)
                .ConfigureAwait(false);
            if (probe.Release is not null &&
                probe.ParsedVersion == targetVersion &&
                probe.Release.InstallerAsset is not null &&
                probe.Release.ChecksumsAsset is not null)
            {
                return probe.Release;
            }
        }

        return null;
    }

    internal static IReadOnlyList<string> BuildTagReleaseCandidateUrls(
        string latestEndpointUrl,
        string targetTagName,
        SemanticVersion targetVersion)
    {
        var candidates = new List<string>(3);

        void AddIfDistinct(string? url)
        {
            if (!string.IsNullOrWhiteSpace(url) &&
                !candidates.Contains(url, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(url);
            }
        }

        if (!string.IsNullOrWhiteSpace(targetTagName))
        {
            AddIfDistinct(TryBuildTagReleaseUrl(latestEndpointUrl, targetTagName.Trim()));
        }

        AddIfDistinct(TryBuildTagReleaseUrl(latestEndpointUrl, $"v{targetVersion}"));
        AddIfDistinct(latestEndpointUrl);
        return candidates;
    }

    internal static string? TryBuildTagReleaseUrl(string latestEndpointUrl, string tagName)
    {
        if (string.IsNullOrWhiteSpace(latestEndpointUrl) || string.IsNullOrWhiteSpace(tagName))
        {
            return null;
        }

        var trimmed = latestEndpointUrl.Trim();
        var escapedTag = Uri.EscapeDataString(tagName.Trim());

        const string latestSuffix = "/releases/latest";
        if (trimmed.EndsWith(latestSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^latestSuffix.Length] + "/releases/tags/" + escapedTag;
        }

        const string latestJsonSuffix = "/releases/latest.json";
        if (trimmed.EndsWith(latestJsonSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^latestJsonSuffix.Length] + "/releases/tags/" + escapedTag + ".json";
        }

        return null;
    }

    private async Task<EndpointProbeResult> ProbeEndpointReleaseAsync(
        string endpointUrl,
        SemanticVersion currentVersion,
        CancellationToken cancellationToken,
        bool preview = false,
        DateTimeOffset? stableCutoff = null,
        string? authorizedVersion = null)
    {
        var probeClock = Stopwatch.StartNew();
        var probeTrace = OperationLog.CurrentId ?? Guid.NewGuid().ToString("N");
        var probeStage = "endpoint_validate";
        int? probeStatus = null;
        void ReportProbe(string outcome, string? error = null) =>
            OperationLog.Write(_logger, "update_probe", "app.checkForUpdates", probeStage, outcome,
                errorType: error, httpStatus: probeStatus, elapsedMs: probeClock.ElapsedMilliseconds,
                correlationId: probeTrace);

        if (!IsHttpsUri(endpointUrl, out var reqUri))
        {
            ReportProbe("failure", "InsecureEndpoint");
            _logger.LogWarning("Rejected non-HTTPS update endpoint {Endpoint}.", endpointUrl);
            return EndpointProbeResult.Failed("已拒绝不安全的非 HTTPS 更新端点。");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, reqUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json", 0.9));
            if (string.Equals(reqUri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            }

            if (request.Headers.UserAgent.Count == 0)
            {
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Filer", currentVersion.ToString()));
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_latestReleaseUrls.Count > 1 ? PerEndpointCheckTimeout : TimeSpan.FromSeconds(15));

            probeStage = "http_response";
            using var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            probeStatus = (int)response.StatusCode;
            if (response.RequestMessage?.RequestUri is { } finalMetadataUri &&
                !string.Equals(finalMetadataUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                ReportProbe("failure", "RedirectRejected");
                return EndpointProbeResult.Failed("已拒绝重定向至非 HTTPS 的更新端点。");
            }

            if (!response.IsSuccessStatusCode)
            {
                ReportProbe("failure", "HttpError");
                var statusError = $"检查更新失败（端点返回 HTTP {(int)response.StatusCode}）。";
                _logger.LogWarning(
                    "Update check against {Endpoint} failed with HTTP {StatusCode}.",
                    endpointUrl,
                    (int)response.StatusCode);
                return EndpointProbeResult.Failed(statusError);
            }

            probeStage = "metadata_parse";
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            if (preview || stableCutoff.HasValue)
            {
                if (response.RequestMessage?.RequestUri is { } final && final != reqUri)
                {
                    ReportProbe("failure", "RedirectRejected");
                    return EndpointProbeResult.Failed("已拒绝通道元数据重定向。");
                }

                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token)
                    .ConfigureAwait(false);
                if (stableCutoff is { } cutoff)
                {
                    var first = SelectFirstStable(json.RootElement, cutoff, currentVersion, authorizedVersion);
                    ReportProbe(first.Error is null ? "success" : "failure", first.Error is null ? null : "InvalidMetadata");
                    return first with
                    {
                        HasNextPage = response.Headers.TryGetValues("Link", out var links) &&
                            links.Any(value => value.Contains("rel=\"next\"", StringComparison.Ordinal)),
                    };
                }
                var selected = SelectPreview(json.RootElement, reqUri, currentVersion);
                ReportProbe(selected.Error is null ? "success" : "failure", selected.Error is null ? null : "InvalidMetadata");
                return selected;
            }

            var releaseDto = await JsonSerializer
                .DeserializeAsync<GitHubReleaseDto>(stream, GitHubJsonOptions, timeoutCts.Token)
                .ConfigureAwait(false);

            if (releaseDto is null || string.IsNullOrWhiteSpace(releaseDto.TagName))
            {
                ReportProbe("failure", "InvalidMetadata");
                _logger.LogWarning("Update endpoint {Endpoint} returned empty or invalid release metadata.", endpointUrl);
                return EndpointProbeResult.Failed("无法解析 Release 元数据。");
            }

            if (releaseDto.Draft || releaseDto.Prerelease)
            {
                ReportProbe("success");
                return EndpointProbeResult.DraftOrPrerelease();
            }

            if (!SemanticVersion.TryParse(releaseDto.TagName, out var latestVersion))
            {
                ReportProbe("failure", "InvalidMetadata");
                return EndpointProbeResult.Failed($"最新 Release 标签「{releaseDto.TagName}」不是有效的语义化版本号。");
            }

            if (latestVersion.IsPrerelease)
            {
                ReportProbe("success");
                return EndpointProbeResult.DraftOrPrerelease();
            }

            var releaseInfo = BuildReleaseInfo(releaseDto, latestVersion);
            ReportProbe("success");
            return EndpointProbeResult.Succeeded(releaseInfo, latestVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReportProbe("canceled");
            throw;
        }
        catch (Exception ex)
        {
            ReportProbe("failure", ex switch
            {
                OperationCanceledException or TimeoutException => "Timeout",
                JsonException => "InvalidMetadata",
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "DnsFailure",
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "TlsFailure",
                HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => "ConnectFailure",
                _ => "NetworkFailure",
            });
            _logger.LogWarning(
                ex,
                "Update check against {Endpoint} failed due to network or timeout error: {Message}",
                endpointUrl,
                ex.Message);
            return EndpointProbeResult.Failed("无法连接到更新端点，请检查网络连接后重试。");
        }
    }

    private async Task<UpdateDownloadResult> DownloadAndVerifyReleaseAsync(
        UpdateReleaseInfo release,
        string cacheDir,
        CancellationToken channel,
        CancellationToken ct)
    {
        var asset = release.InstallerAsset
            ?? throw new InvalidOperationException($"版本 v{release.Version} 未提供 Windows 安装包资产。");
        var checksumsAsset = release.ChecksumsAsset
            ?? throw new InvalidOperationException($"版本 v{release.Version} 缺少 SHA256SUMS.txt 校验文件，已中止更新。");

        EnsureHttpsAssetUrl(checksumsAsset.DownloadUrl, checksumsAsset.Name);
        EnsureHttpsAssetUrl(asset.DownloadUrl, asset.Name);

        var targetFileName = $"Filer-{release.Version}-win-x64-setup.exe";
        if (!RestartLayout.ValidVersion(release.Version) || asset.Name != targetFileName ||
            checksumsAsset.Name != "SHA256SUMS.txt")
            throw new UpdateIntegrityException("更新资产与目标版本不匹配。");
        if (!IsBoundDownload(release, asset, checksumsAsset))
            throw new UpdateIntegrityException("安装包与 SHA256 校验清单必须来自同一可信发布目录。");
        var finalPath = Path.Combine(cacheDir, targetFileName);
        var partPath = finalPath + ".part";

        try
        {
            // 1. Download and parse SHA256SUMS.txt first so we never execute unverified binaries.
            EmitProgress(channel, new UpdateDownloadProgressEvent
            {
                Version = release.Version,
                Phase = UpdateProgressPhases.Downloading,
                BytesReceived = 0,
                TotalBytes = asset.SizeBytes > 0 ? asset.SizeBytes : null,
                Percent = 0,
                Message = "正在获取 SHA256 校验清单...",
            });

            var sumsText = await DownloadTextAsync(checksumsAsset.DownloadUrl, ct).ConfigureAwait(false);
            var sumsMap = Sha256SumsParser.Parse(sumsText);
            if (!sumsMap.TryGetValue(targetFileName, out var expectedSha256))
            {
                throw new UpdateIntegrityException(
                    $"SHA256SUMS.txt 中未找到 {targetFileName} 的哈希记录，已中止更新。");
            }

            // 2. If already cached locally and matches expected SHA256, reuse it directly.
            if (File.Exists(finalPath))
            {
                EmitProgress(channel, new UpdateDownloadProgressEvent
                {
                    Version = release.Version,
                    Phase = UpdateProgressPhases.Verifying,
                    BytesReceived = new FileInfo(finalPath).Length,
                    TotalBytes = new FileInfo(finalPath).Length,
                    Percent = 100,
                    Message = "正在校验已缓存的安装包 SHA256...",
                });

                var existingHash = await Sha256SumsParser.ComputeFileSha256Async(finalPath, ct).ConfigureAwait(false);
                if (string.Equals(existingHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    var existingSize = new FileInfo(finalPath).Length;
                    MarkVerified(channel, ct, release.Version, finalPath, expectedSha256, existingSize);
                    return new UpdateDownloadResult
                    {
                        Version = release.Version,
                        FilePath = finalPath,
                        SizeBytes = existingSize,
                        Sha256 = existingHash,
                        ManualUpdateReason = _environment.ManualUpdateReason(release.Version, finalPath),
                        ApplyOnExitSupported = _environment.SupportsBackgroundUpdate(finalPath),
                        Verified = true,
                    };
                }

                TryDeleteFile(finalPath);
            }

            // 3. Stream installer download to .part file while computing SHA256 incrementally.
            using var downloadReq = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
            downloadReq.Headers.UserAgent.Add(new ProductInfoHeaderValue("Filer", _environment.CurrentVersion));

            using var response = await _httpClient
                .SendAsync(downloadReq, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri is { } finalAssetUri)
            {
                EnsureHttpsAssetUrl(finalAssetUri.ToString(), asset.Name);
            }

            var totalBytes = response.Content.Headers.ContentLength
                ?? (asset.SizeBytes > 0 ? asset.SizeBytes : (long?)null);

            long bytesReceived = 0;
            var lastReportTick = Environment.TickCount64;

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    bytesReceived += read;

                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastReportTick >= 100 || (totalBytes.HasValue && bytesReceived >= totalBytes.Value))
                    {
                        lastReportTick = nowTick;
                        var percent = totalBytes.HasValue && totalBytes.Value > 0
                            ? Math.Min(100, Math.Round((double)bytesReceived / totalBytes.Value * 100, 1))
                            : 0;

                        EmitProgress(channel, new UpdateDownloadProgressEvent
                        {
                            Version = release.Version,
                            Phase = UpdateProgressPhases.Downloading,
                            BytesReceived = bytesReceived,
                            TotalBytes = totalBytes,
                            Percent = percent,
                            Message = "正在下载更新安装包...",
                        });
                    }
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            // 4. Verify SHA256 digest before promoting .part file.
            EmitProgress(channel, new UpdateDownloadProgressEvent
            {
                Version = release.Version,
                Phase = UpdateProgressPhases.Verifying,
                BytesReceived = bytesReceived,
                TotalBytes = totalBytes ?? bytesReceived,
                Percent = 100,
                Message = "正在校验安装包 SHA256 完整性...",
            });

            var actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                var mismatchMessage =
                    $"安装包 SHA256 校验失败（预期 {expectedSha256[..12]}…，实际 {actualSha256[..12]}…），已删除损坏文件并中止更新。";
                _logger.LogError(
                    "Update SHA256 mismatch for {FileName}. Expected={Expected}, Actual={Actual}",
                    targetFileName,
                    expectedSha256,
                    actualSha256);

                EmitProgress(channel, new UpdateDownloadProgressEvent
                {
                    Version = release.Version,
                    Phase = UpdateProgressPhases.Error,
                    BytesReceived = bytesReceived,
                    TotalBytes = totalBytes,
                    Percent = 0,
                    Sha256Verified = false,
                    Message = mismatchMessage,
                });

                throw new UpdateIntegrityException(mismatchMessage);
            }

            File.Move(partPath, finalPath, overwrite: true);
            MarkVerified(channel, ct, release.Version, finalPath, actualSha256, bytesReceived);

            return new UpdateDownloadResult
            {
                Version = release.Version,
                FilePath = finalPath,
                SizeBytes = bytesReceived,
                Sha256 = actualSha256,
                ManualUpdateReason = _environment.ManualUpdateReason(release.Version, finalPath),
                ApplyOnExitSupported = _environment.SupportsBackgroundUpdate(finalPath),
                Verified = true,
            };
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    private bool IsBoundDownload(UpdateReleaseInfo release, UpdateAssetInfo package, UpdateAssetInfo sums)
    {
        if (release.TagName != $"v{release.Version}" && release.TagName != release.Version) return false;
        foreach (var stable in _latestReleaseUrls)
        {
            const string suffix = "/releases/latest";
            if (!stable.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var root = stable == DefaultGitHubLatestReleaseUrl
                ? $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}"
                : stable[..^suffix.Length] + (release.CommitSha is null ? "" : "/preview");
            var prefix = $"{root}/releases/download/{release.TagName}/";
            if (package.DownloadUrl == prefix + package.Name && sums.DownloadUrl == prefix + sums.Name)
                return true;
        }
        return false;
    }

    private async Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken)
    {
        EnsureHttpsAssetUrl(url, "SHA256SUMS.txt");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Filer", _environment.CurrentVersion));
        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        if (resp.RequestMessage?.RequestUri is { } finalTextUri)
        {
            EnsureHttpsAssetUrl(finalTextUri.ToString(), "SHA256SUMS.txt");
        }
        return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsHttpsUri(string? rawUrl, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
    {
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed) &&
            string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }

    private static void EnsureHttpsAssetUrl(string url, string assetLabel)
    {
        if (!IsHttpsUri(url, out _))
        {
            throw new InvalidOperationException($"已拒绝不安全的非 HTTPS 更新资产地址（{assetLabel}）。");
        }
    }

    private static IReadOnlyList<string> ResolveEndpointUrls(
        string? singleUrl,
        IReadOnlyList<string>? multipleUrls)
    {
        if (multipleUrls is not null)
        {
            var cleaned = multipleUrls
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (cleaned.Length > 0)
            {
                return cleaned;
            }
        }

        if (!string.IsNullOrWhiteSpace(singleUrl))
        {
            return [singleUrl.Trim()];
        }

        return DefaultLatestReleaseUrls;
    }

    private static IReadOnlyList<Uri> BuildTrustedReleasePagePrefixes(IReadOnlyList<string> endpointUrls)
    {
        var prefixes = new List<Uri>();

        if (Uri.TryCreate($"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}/", UriKind.Absolute, out var ghRoot))
        {
            prefixes.Add(ghRoot);
        }

        if (Uri.TryCreate(DefaultDomesticReleasesPageUrl, UriKind.Absolute, out var domesticRoot))
        {
            prefixes.Add(domesticRoot);
        }

        foreach (var endpoint in endpointUrls)
        {
            if (!IsHttpsUri(endpoint, out var uri) ||
                string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = uri.AbsolutePath;
            int idx = path.LastIndexOf("/releases/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var builder = new UriBuilder(uri)
                {
                    Path = path[..(idx + "/releases".Length)],
                    Query = string.Empty,
                    Fragment = string.Empty,
                };
                prefixes.Add(builder.Uri);
            }
        }

        return prefixes;
    }

    private bool IsTrustedReleasePageUrl(string candidate)
    {
        // The release template links to this specific runtime prerequisite, not its entire domain.
        if (string.Equals(candidate, WebView2RuntimeProbe.OfficialDownloadPageUrl, StringComparison.Ordinal))
        {
            return true;
        }

        if (!IsHttpsUri(candidate, out var uri))
        {
            return false;
        }

        foreach (var prefix in _trustedReleasePagePrefixes)
        {
            if (!string.Equals(uri.Scheme, prefix.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(uri.Host, prefix.Host, StringComparison.OrdinalIgnoreCase) ||
                uri.Port != prefix.Port)
            {
                continue;
            }

            var prefixPath = prefix.AbsolutePath.TrimEnd('/');
            var candidatePath = uri.AbsolutePath;
            if (string.Equals(candidatePath.TrimEnd('/'), prefixPath, StringComparison.OrdinalIgnoreCase) ||
                candidatePath.StartsWith(prefixPath + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private UpdatePreferencesDto? RecordLastChecked(DateTimeOffset checkedAtUtc, UpdateReleaseInfo? runningPreview = null)
    {
        try
        {
            return _configStore.RecordUpdateCheck(checkedAtUtc, runningPreview?.PublishedAtUtc, runningPreview?.ReleaseId ?? 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist update check.");
            return null;
        }
    }

    private UpdateCheckResult StoreCheckResult(CancellationToken channel, UpdateCheckResult result, string? endpointUrl = null)
    {
        lock (_stateGate)
        {
            RequireCurrentChannel(channel);
            if (result is { UpdateAvailable: true, Release: { } target, InstallKind: UpdateInstallKinds.Installed })
            {
                result = result with
                {
                    ManualUpdateReason = _environment.ManualUpdateReason(target.Version, result.DownloadedFilePath),
                    RestartInterrupted = _environment.RestartInterrupted(target.Version),
                    ApplyOnExitSupported = result.DownloadedFilePath is { } installerPath &&
                        _environment.SupportsBackgroundUpdate(installerPath),
                };
            }
            _lastCheck = result;
            _lastCheckEndpointUrl = endpointUrl;
        }
        return result;
    }

    private UpdateCheckResult? GetLastCheckOrNull()
    {
        lock (_stateGate)
        {
            return _lastCheck;
        }
    }

    private (UpdateCheckResult? Result, string? EndpointUrl) GetLastCheckWithEndpoint()
    {
        lock (_stateGate)
        {
            return (_lastCheck, _lastCheckEndpointUrl);
        }
    }

    private void MarkVerified(CancellationToken channel, CancellationToken ct, string version, string filePath, string sha256, long sizeBytes)
    {
        lock (_stateGate)
        {
            RequireCurrentChannel(channel);
            ct.ThrowIfCancellationRequested();
            _verifiedInstallerVersion = version;
            _verifiedInstallerPath = filePath;
            _verifiedInstallerSha256 = sha256;
            if (_lastCheck is not null && _lastCheck.Release?.Version == version)
            {
                _lastCheck = _lastCheck with
                {
                    DownloadedFilePath = filePath,
                    ManualUpdateReason = _environment.ManualUpdateReason(version, filePath),
                    ApplyOnExitSupported = _environment.SupportsBackgroundUpdate(filePath),
                };
            }
        }

        EmitProgress(channel, new UpdateDownloadProgressEvent
        {
            Version = version,
            Phase = UpdateProgressPhases.Ready,
            BytesReceived = sizeBytes,
            TotalBytes = sizeBytes,
            Percent = 100,
            DownloadedFilePath = filePath,
            Sha256Verified = true,
            Message = "安装包已下载并通过 SHA256 校验，可立即安装。",
        });
    }

    private void InvalidateCachedInstallerState(CancellationToken channel, string? version, string errorMessage)
    {
        lock (_stateGate)
        {
            RequireCurrentChannel(channel);
            _verifiedInstallerPath = null;
            _verifiedInstallerSha256 = null;
            _verifiedInstallerVersion = null;
            if (_lastCheck is not null)
            {
                _lastCheck = _lastCheck with { DownloadedFilePath = null };
            }
        }

        EmitProgress(channel, new UpdateDownloadProgressEvent
        {
            Version = version ?? string.Empty,
            Phase = UpdateProgressPhases.Error,
            BytesReceived = 0,
            TotalBytes = null,
            Percent = 0,
            DownloadedFilePath = null,
            Sha256Verified = false,
            Message = errorMessage,
        });
    }

    private void EmitProgress(CancellationToken channel, UpdateDownloadProgressEvent progress)
    {
        lock (_stateGate)
        {
            if (_disposed || channel != _channelLifetime.Token)
            {
                return;
            }
            _progress = progress;
        }

        ProgressChanged?.Invoke(this, progress);
    }

    private static UpdateReleaseInfo BuildReleaseInfo(GitHubReleaseDto dto, SemanticVersion parsedVersion)
    {
        var assets = dto.Assets ?? [];
        UpdateAssetInfo? installerAsset = null;
        UpdateAssetInfo? portableAsset = null;
        UpdateAssetInfo? checksumsAsset = null;

        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Name) || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            {
                continue;
            }

            if (string.Equals(asset.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                checksumsAsset = ToAssetInfo(asset);
            }
            else if (asset.Name.EndsWith("-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase) ||
                     (installerAsset is null && asset.Name.EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase)))
            {
                installerAsset = ToAssetInfo(asset);
            }
            else if (asset.Name.EndsWith("-win-x64-portable.zip", StringComparison.OrdinalIgnoreCase) ||
                     (portableAsset is null && asset.Name.EndsWith("portable.zip", StringComparison.OrdinalIgnoreCase)))
            {
                portableAsset = ToAssetInfo(asset);
            }
        }

        return new UpdateReleaseInfo
        {
            TagName = dto.TagName ?? $"v{parsedVersion}",
            Version = parsedVersion.ToString(),
            Name = string.IsNullOrWhiteSpace(dto.Name) ? $"Filer v{parsedVersion}" : dto.Name.Trim(),
            ReleaseNotes = dto.Body ?? string.Empty,
            HtmlUrl = string.IsNullOrWhiteSpace(dto.HtmlUrl) ? DefaultReleasesPageUrl : dto.HtmlUrl.Trim(),
            PublishedAtUtc = dto.PublishedAt,
            ReleaseId = dto.Id,
            CommitSha = dto.Prerelease ? dto.TargetCommitish : null,
            InstallerAsset = installerAsset,
            PortableAsset = portableAsset,
            ChecksumsAsset = checksumsAsset,
        };
    }

    private static UpdateAssetInfo ToAssetInfo(GitHubReleaseAssetDto asset) => new()
    {
        Name = asset.Name ?? string.Empty,
        DownloadUrl = asset.BrowserDownloadUrl ?? string.Empty,
        SizeBytes = asset.Size,
    };

    private static HttpClient CreateDefaultHttpClient(string version)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (request, cert, _, sslPolicyErrors) =>
                ValidateServerCertificate(request.RequestUri?.Host, cert, sslPolicyErrors),
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Filer", version));
        return client;
    }

    internal static bool ValidateServerCertificate(
        string? requestHost,
        X509Certificate2? certificate,
        SslPolicyErrors sslPolicyErrors,
        DateTimeOffset? nowUtcOverride = null)
    {
        if (certificate is null)
        {
            return false;
        }

        if (string.Equals(requestHost, DefaultDomesticMirrorHost, StringComparison.OrdinalIgnoreCase))
        {
            // Disallow missing certificates or hostname/IP SAN mismatches; only allow
            // chain errors caused by the self-signed domestic mirror certificate when
            // its SubjectPublicKeyInfo SHA-256 matches the compiled-in pin.
            if ((sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            {
                return false;
            }

            var nowUtc = (nowUtcOverride ?? DateTimeOffset.UtcNow).UtcDateTime;
            if (nowUtc < certificate.NotBefore.ToUniversalTime() ||
                nowUtc > certificate.NotAfter.ToUniversalTime())
            {
                return false;
            }

            var expectedBytes = Convert.FromHexString(DefaultDomesticMirrorSpkiSha256);
            var actualBytes = SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());
            return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
        }

        return sslPolicyErrors == SslPolicyErrors.None;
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
            // Best-effort cleanup.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _channelLifetime.Cancel();
        _channelLifetime.Dispose();
        // Active operations release the semaphore in their finally blocks.
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    internal readonly record struct EndpointProbeResult(
        UpdateReleaseInfo? Release,
        SemanticVersion ParsedVersion,
        bool IsDraftOrPrerelease,
        string? Error)
    {
        public bool HasNextPage { get; init; }

        public static EndpointProbeResult Succeeded(UpdateReleaseInfo release, SemanticVersion version) =>
            new(release, version, false, null);

        public static EndpointProbeResult DraftOrPrerelease() =>
            new(null, default, true, null);

        public static EndpointProbeResult Failed(string error) =>
            new(null, default, false, error);
    }

    private sealed class UpdateIntegrityException(string message) : InvalidOperationException(message);

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("target_commitish")]
        public string? TargetCommitish { get; set; }

        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubReleaseAssetDto>? Assets { get; set; }
    }

    private sealed class GitHubReleaseAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }
    }
}
