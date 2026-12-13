using System.Net.Sockets;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Diagnostics;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;
using Microsoft.Extensions.Logging;
using NfsSharp.Protocol;

namespace Filer.Host.Tests;

public sealed class DiagnosticsAndReconnectTests : IDisposable
{
    private readonly string _tempRoot;

    public DiagnosticsAndReconnectTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filer-diag-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup errors.
        }
    }

    [Fact]
    public void RollingFileLogger_RollsBySizeAndDate_PrunesOldFiles_AndLogsStructuredStorageContext()
    {
        var logDir = Path.Combine(_tempRoot, "logs-rolling");
        var now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

        using var logHost = FilerLogHost.CreateRollingFile(
            new RollingFileLoggerOptions
            {
                LogDirectory = logDir,
                MinimumLevel = LogLevel.Information,
                MaxFileSizeBytes = 4 * 1024, // 4 KiB cap to exercise size rollover deterministically
                MaxRetainedFiles = 3,
            },
            clock: () => now);

        var logger = logHost.CreateLogger("Filer.Tests.Logging");

        using (logger.BeginScope(new Dictionary<string, object?> { ["volumeId"] = "vol-nfs-lab", ["host"] = "192.168.10.88" }))
        {
            var storageEx = new StorageException(
                StorageErrorCode.NetworkUnreachable,
                "无法连接 NFS 服务端 192.168.10.88 的 Portmap（端口 111）。",
                volumeId: "vol-nfs-lab",
                path: "/srv/data",
                details: "SocketError=ConnectionRefused");

            logger.LogError(storageEx, "Mount failed on {Host} at {Path}", "192.168.10.88", "/srv/data");
        }

        // Write enough messages to force multiple size rollovers on day 1.
        var padding = new string('X', 600);
        for (var i = 0; i < 20; i++)
        {
            logger.LogInformation("Batch entry {Index}: {Payload}", i, padding);
        }

        // Advance calendar day to trigger date-based rollover.
        now = now.AddDays(1);
        logger.LogWarning("Next day warning after rollover");

        var diag = logHost.GetDiagnostics();
        Assert.True(diag.LoggingEnabled);
        Assert.Equal(logDir, diag.LogDirectory);
        Assert.NotNull(diag.CurrentLogFilePath);
        Assert.Contains("filer-20261207.log", diag.CurrentLogFilePath);
        Assert.InRange(diag.RetainedFileCount, 1, 3);
        Assert.True(diag.TotalSizeBytes > 0);

        var files = Directory.GetFiles(logDir, "filer-*.log");
        Assert.InRange(files.Length, 1, 3);

        var nextDayContent = File.ReadAllText(diag.CurrentLogFilePath!);
        Assert.Contains("Next day warning after rollover", nextDayContent);

        // Verify a fresh single-file log captures structured StorageException fields & scope properties.
        var singleDir = Path.Combine(_tempRoot, "logs-context");
        using var singleHost = FilerLogHost.CreateRollingFile(
            new RollingFileLoggerOptions { LogDirectory = singleDir },
            clock: () => now);
        var singleLogger = singleHost.CreateLogger("Filer.Tests.Context");
        using (singleLogger.BeginScope(new Dictionary<string, object?> { ["traceId"] = "req-42" }))
        {
            var ex = new StorageException(
                StorageErrorCode.PermissionDenied,
                "NFS 权限被拒绝",
                volumeId: "vol-nfs-prod",
                path: "/secure/file.txt",
                details: "NfsStatus=13");
            singleLogger.LogWarning(ex, "Operation rejected for {User}", "uid=1000");
        }

        var singleFile = singleHost.GetDiagnostics().CurrentLogFilePath!;
        var content = File.ReadAllText(singleFile);
        Assert.Contains("traceId=req-42", content);
        Assert.Contains("StorageError: code=PermissionDenied", content);
        Assert.Contains("volumeId=vol-nfs-prod", content);
        Assert.Contains("path=/secure/file.txt", content);
        Assert.Contains("details=NfsStatus=13", content);
    }

    [Fact]
    public void StorageErrorMapper_MapsCommonNfsAndLocalScenariosToClearChinesePrompts()
    {
        var baseConfig = new NfsMountConfigDto
        {
            Host = "192.168.10.88",
            Port = 2049,
            PortmapPort = 111,
            ExportPath = "/srv/datasets",
            Uid = 1000,
            Gid = 1000,
            PrivilegedSourcePort = false,
        };

        // 1. Portmap 111 unreachable during export discovery
        var portmapEx = StorageErrorMapper.FromException(
            new NfsException("Portmap lookup failed", new SocketException((int)SocketError.ConnectionRefused)),
            path: baseConfig.Host,
            context: StorageErrorContext.FromNfsConfig(baseConfig, "discover"));
        Assert.Equal(StorageErrorCode.NetworkUnreachable, portmapEx.ErrorCode);
        Assert.True(portmapEx.Retryable);
        Assert.Contains("Portmap", portmapEx.Message);
        Assert.Contains("111", portmapEx.Message);

        // 2. Privileged source port (<1024) bind failure on Windows without admin rights
        var privConfig = baseConfig with { PrivilegedSourcePort = true };
        var privBindEx = StorageErrorMapper.FromException(
            new SocketException((int)SocketError.AccessDenied),
            volumeId: "vol-nfs-1",
            path: privConfig.ExportPath,
            context: StorageErrorContext.FromNfsConfig(privConfig, "mount"));
        Assert.Equal(StorageErrorCode.PermissionDenied, privBindEx.ErrorCode);
        Assert.Contains("管理员", privBindEx.Message);
        Assert.Contains("insecure", privBindEx.Message);

        // 3. Server rejects mount because insecure is missing & PrivilegedSourcePort is false
        var mountDeniedEx = StorageErrorMapper.FromException(
            new NfsException("MOUNT \"/srv/datasets\" failed (mountstat3=13)"),
            volumeId: "vol-nfs-1",
            path: baseConfig.ExportPath,
            context: StorageErrorContext.FromNfsConfig(baseConfig, "mount"));
        Assert.Equal(StorageErrorCode.PermissionDenied, mountDeniedEx.ErrorCode);
        Assert.Contains("insecure", mountDeniedEx.Message);
        Assert.Contains("特权源端口", mountDeniedEx.Message);

        // 4. UID/GID permission denied on file operation
        var uidDeniedEx = StorageErrorMapper.FromException(
            new NfsException("NFS3ERR_ACCES", 13u),
            volumeId: "vol-nfs-1",
            path: "/restricted/secret.conf",
            context: StorageErrorContext.FromNfsConfig(baseConfig, "listDirectory"));
        Assert.Equal(StorageErrorCode.PermissionDenied, uidDeniedEx.ErrorCode);
        Assert.Contains("UID=1000", uidDeniedEx.Message);
        Assert.Contains("GID=1000", uidDeniedEx.Message);

        // 5. Read-only export (NFS3ERR_ROFS)
        var rofsEx = StorageErrorMapper.FromException(
            new NfsException("NFS3ERR_ROFS", NfsV3Status.RoFs),
            volumeId: "vol-nfs-1",
            path: "/readonly.txt",
            context: StorageErrorContext.FromNfsConfig(baseConfig, "createFile"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, rofsEx.ErrorCode);
        Assert.Contains("只读", rofsEx.Message);
        Assert.Contains("ROFS", rofsEx.Message);

        // 6. Stale file handle after server restart (NFS3ERR_STALE = 70)
        var staleEx = StorageErrorMapper.FromException(
            new NfsException("NFS3ERR_STALE", 70u),
            volumeId: "vol-nfs-1",
            path: "/dir",
            context: StorageErrorContext.FromNfsConfig(baseConfig, "listDirectory"));
        Assert.Equal(StorageErrorCode.NetworkUnreachable, staleEx.ErrorCode);
        Assert.True(staleEx.Retryable);
        Assert.True(StorageErrorMapper.IsNfsConnectivityFailure(staleEx));
        Assert.Contains("STALE", staleEx.Message);
        Assert.Contains("重连", staleEx.Message);

        // 7. Local sharing violation (0x80070020)
        var sharingEx = StorageErrorMapper.FromException(
            new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020)),
            volumeId: "vol-local-c",
            path: "/docs/report.docx");
        Assert.Equal(StorageErrorCode.IoError, sharingEx.ErrorCode);
        Assert.Contains("占用", sharingEx.Message);
    }

    [Fact]
    public async Task NfsDisconnectAndOneClickReconnect_PreservesConfig_EmitsStateEvents_AndRecoversAfterServerRestart()
    {
        var serverOnline = true;
        var sessionCounter = 0;
        var createdSessions = new List<ControllableNfsSession>();

        var factory = new DelegateNfsClientFactory(_ =>
        {
            var id = Interlocked.Increment(ref sessionCounter);
            var session = new ControllableNfsSession(id, () => serverOnline);
            createdSessions.Add(session);
            return session;
        });

        var logDir = Path.Combine(_tempRoot, "logs-reconnect");
        using var logHost = FilerLogHost.CreateRollingFile(new RollingFileLoggerOptions { LogDirectory = logDir });
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory, logHost.LoggerFactory);
        var configStore = AppConfigStore.CreateInMemory();
        var shellOps = new RecordingOpenDirectoryShell();
        using var dispatcher = new BridgeDispatcher(
            storageRegistry: registry,
            shellFileOperations: shellOps,
            nfsVolumeManager: manager,
            appConfigStore: configStore,
            logHost: logHost);

        var pushedEvents = new List<(string EventName, JsonElement Payload)>();
        dispatcher.EventPublished += raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            var eventName = doc.RootElement.GetProperty("event").GetString() ?? string.Empty;
            var payload = doc.RootElement.GetProperty("payload").Clone();
            pushedEvents.Add((eventName, payload));
        };

        var mountConfig = new NfsMountConfigDto
        {
            Host = "192.168.10.88",
            Port = 2049,
            PortmapPort = 111,
            ExportPath = "/srv/datasets",
            Protocol = "NFSv3 (TCP)",
            Uid = 1000,
            Gid = 1000,
            PrivilegedSourcePort = false,
            DirectoryCache = true,
            ReadOnly = false,
        };

        // 1. Mount NFS volume via RPC.
        var mountedResp = await DispatchAsync(dispatcher, "nfs.mount", new
        {
            displayName = "实验室 NFS",
            config = mountConfig,
        });
        Assert.Null(mountedResp.Error);
        var mountedJson = ToJsonElement(mountedResp.Result);
        var volumeId = mountedJson.GetProperty("id").GetString()!;
        Assert.Equal("connected", mountedJson.GetProperty("connectionState").GetString());

        // 2. Simulate NFS server restart / network drop.
        serverOnline = false;

        var failedListResp = await DispatchAsync(dispatcher, "storage.listDirectory", new
        {
            volumeId,
            path = "/",
        });
        Assert.NotNull(failedListResp.Error);
        Assert.Equal(RpcErrorCodes.NetworkUnreachable, failedListResp.Error!.Code);

        // Verify disconnected state event was pushed and provider stayed registered with intact config.
        Assert.Contains(pushedEvents, e =>
            e.EventName == "nfs.connectionStateChanged" &&
            e.Payload.GetProperty("volumeId").GetString() == volumeId &&
            e.Payload.GetProperty("state").GetString() == "disconnected");

        Assert.True(manager.TryGetProvider(volumeId, out var disconnectedProvider));
        Assert.Equal(VolumeConnectionState.Disconnected, disconnectedProvider!.ConnectionState);
        Assert.Equal(mountConfig.Host, disconnectedProvider.Config.Host);
        Assert.Equal(mountConfig.ExportPath, disconnectedProvider.Config.ExportPath);
        Assert.Equal(1000, disconnectedProvider.Config.Uid);

        // 3. Reconnect attempt while server is still offline fails cleanly without losing config.
        var failedReconnectResp = await DispatchAsync(dispatcher, "nfs.reconnect", new { volumeId });
        Assert.NotNull(failedReconnectResp.Error);
        Assert.Equal(RpcErrorCodes.NetworkUnreachable, failedReconnectResp.Error!.Code);
        Assert.Contains(pushedEvents, e =>
            e.EventName == "nfs.connectionStateChanged" &&
            e.Payload.GetProperty("state").GetString() == "reconnecting");
        Assert.Equal(VolumeConnectionState.Disconnected, disconnectedProvider.ConnectionState);
        Assert.True(registry.TryGetProvider(volumeId, out _));

        // 4. Server recovers -> one-click reconnect succeeds, replaces session, disposes old broken session.
        serverOnline = true;
        var reconnectResp = await DispatchAsync(dispatcher, "nfs.reconnect", new { volumeId });
        Assert.Null(reconnectResp.Error);
        var reconnectedJson = ToJsonElement(reconnectResp.Result);
        Assert.Equal(volumeId, reconnectedJson.GetProperty("id").GetString());
        Assert.Equal("实验室 NFS", reconnectedJson.GetProperty("name").GetString());
        Assert.Equal("connected", reconnectedJson.GetProperty("connectionState").GetString());
        Assert.Equal("192.168.10.88", reconnectedJson.GetProperty("nfsConfig").GetProperty("host").GetString());
        Assert.Equal("/srv/datasets", reconnectedJson.GetProperty("nfsConfig").GetProperty("exportPath").GetString());

        // Old broken session #1 was disposed; fresh session #3 is active and serves directory listings.
        Assert.True(createdSessions[0].DisposeCount >= 1);
        Assert.Contains(pushedEvents, e =>
            e.EventName == "nfs.connectionStateChanged" &&
            e.Payload.GetProperty("volumeId").GetString() == volumeId &&
            e.Payload.GetProperty("state").GetString() == "connected");

        var listAfterReconnect = await DispatchAsync(dispatcher, "storage.listDirectory", new
        {
            volumeId,
            path = "/",
        });
        Assert.Null(listAfterReconnect.Error);
        var entries = ToJsonElement(listAfterReconnect.Result).GetProperty("entries");
        Assert.Single(entries.EnumerateArray());

        // 5. Verify key error and reconnect events were written into the local rolling log file.
        var logFile = logHost.GetDiagnostics().CurrentLogFilePath!;
        var logText = File.ReadAllText(logFile);
        Assert.Contains(volumeId, logText);
        Assert.Contains("192.168.10.88", logText);
        Assert.Contains("Reconnected NFS volume", logText);
    }

    [Fact]
    public async Task BridgeDispatcher_DiagnosticsRpcs_ExposeLogInfo_OpenLogDirectory_AndPersistClientErrors()
    {
        var logDir = Path.Combine(_tempRoot, "logs-rpc");
        using var logHost = FilerLogHost.CreateRollingFile(new RollingFileLoggerOptions { LogDirectory = logDir });
        var shellOps = new RecordingOpenDirectoryShell();
        using var dispatcher = new BridgeDispatcher(
            shellFileOperations: shellOps,
            logHost: logHost);

        // system.ping advertises new capabilities
        var pingResp = await DispatchAsync(dispatcher, "system.ping");
        Assert.Null(pingResp.Error);
        var caps = ToJsonElement(pingResp.Result)
            .GetProperty("capabilities")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToHashSet();
        Assert.Contains("diagnostics.logging", caps);
        Assert.Contains("storage.nfs.health", caps);

        // diagnostics.reportClientError persists frontend crash details to local rolling log
        var reportResp = await DispatchAsync(dispatcher, "diagnostics.reportClientError", new
        {
            source = "react.ErrorBoundary",
            message = "Simulated render crash in FileViews",
            stack = "Error: Simulated render crash\n  at FileViews.tsx:42",
            componentStack = "\n    at FileViews\n    at App",
            severity = "critical",
            url = "https://app.filer.local/",
        });
        Assert.Null(reportResp.Error);
        Assert.True(ToJsonElement(reportResp.Result).GetProperty("logged").GetBoolean());

        // diagnostics.getLogInfo reports active log file and directory
        var infoResp = await DispatchAsync(dispatcher, "diagnostics.getLogInfo");
        Assert.Null(infoResp.Error);
        var infoJson = ToJsonElement(infoResp.Result);
        Assert.Equal(logDir, infoJson.GetProperty("logDirectory").GetString());
        Assert.True(infoJson.GetProperty("loggingEnabled").GetBoolean());
        var currentFile = infoJson.GetProperty("currentLogFilePath").GetString()!;
        Assert.True(File.Exists(currentFile));

        var logText = File.ReadAllText(currentFile);
        Assert.Contains("react.ErrorBoundary", logText);
        Assert.Contains("Simulated render crash in FileViews", logText);
        Assert.Contains("at FileViews.tsx:42", logText);

        // diagnostics.openLogDirectory invokes shell OpenDirectory
        var openResp = await DispatchAsync(dispatcher, "diagnostics.openLogDirectory");
        Assert.Null(openResp.Error);
        Assert.True(ToJsonElement(openResp.Result).GetProperty("opened").GetBoolean());
        Assert.Equal([logDir], shellOps.OpenedDirectories);
    }

    [Fact]
    public async Task SaveNfsMount_EditsOfflineByIdAndRejectsInvalidSettingsBeforeWriting()
    {
        var path = Path.Combine(_tempRoot, "settings.json");
        var store = new AppConfigStore(path);
        var saved = new SavedNfsMountDto
        {
            VolumeId = "vol-nfs-saved",
            DisplayName = "Lab",
            Config = new NfsMountConfigDto { Host = "old.test", ExportPath = "/lab" },
            AutoMount = false,
            CredentialKey = "saved-key",
            LastMountedAtUtc = DateTimeOffset.UtcNow,
        };
        store.UpsertSavedNfsMount(saved);
        using var dispatcher = new BridgeDispatcher(appConfigStore: store);
        var edited = saved with
        {
            DisplayName = " Archive ",
            Config = saved.Config with
            {
                Host = " archive.test ",
                ExportPath = "/data/",
                PortmapPort = 3111,
                Uid = 0,
                Gid = 42,
                ReadOnly = true,
                DirectoryCache = false,
                PrivilegedSourcePort = true,
            },
        };

        Assert.Null((await DispatchAsync(dispatcher, "config.saveNfsMount", edited)).Error);
        var actual = Assert.Single(new AppConfigStore(path).GetSnapshot().SavedNfsMounts);
        Assert.Equal(edited with
        {
            DisplayName = "Archive",
            Config = edited.Config with { Host = "archive.test", ExportPath = "/data" },
        }, actual);

        foreach (var invalid in new[]
        {
            edited.Config with { PortmapPort = 65536 },
            edited.Config with { Uid = -1 },
            edited.Config with { ExportPath = "" },
            edited.Config with { Port = 3050 },
        })
        {
            var result = await DispatchAsync(dispatcher, "config.saveNfsMount", edited with { Config = invalid });
            Assert.NotNull(result.Error);
            Assert.Equal(actual, Assert.Single(new AppConfigStore(path).GetSnapshot().SavedNfsMounts));
        }
    }

    [Fact]
    public async Task SavedNfsEdit_SurvivesLiveReconnectAndAppliesOnRemount()
    {
        var sessions = new List<NfsMountConfigDto>();
        var factory = new DelegateNfsClientFactory(config =>
        {
            sessions.Add(config);
            return new ControllableNfsSession(sessions.Count, () => true);
        });
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);
        var store = AppConfigStore.CreateInMemory();
        using var dispatcher = new BridgeDispatcher(
            storageRegistry: registry, nfsVolumeManager: manager, appConfigStore: store);
        var live = new NfsMountRequest
        {
            VolumeId = "vol-nfs-edit",
            DisplayName = "Original",
            Config = new NfsMountConfigDto { Host = "source.test", ExportPath = "/original" },
        };
        Assert.Null((await DispatchAsync(dispatcher, "nfs.mount", live)).Error);
        var edited = Assert.Single(store.GetSnapshot().SavedNfsMounts) with
        {
            DisplayName = "Edited",
            Config = live.Config with { Host = "next.test", ReadOnly = true },
        };
        Assert.Null((await DispatchAsync(dispatcher, "config.saveNfsMount", edited)).Error);
        Assert.Single(sessions);

        var target = new { volumeId = live.VolumeId };
        Assert.Null((await DispatchAsync(dispatcher, "nfs.reconnect", target)).Error);
        Assert.Equal(live.Config, sessions[1]);
        Assert.Equal(edited.Config, Assert.Single(store.GetSnapshot().SavedNfsMounts).Config);

        Assert.Null((await DispatchAsync(dispatcher, "nfs.unmount", target)).Error);
        var remounted = await DispatchAsync(dispatcher, "nfs.reconnect", target);
        Assert.Null(remounted.Error);
        Assert.Equal("Edited", ToJsonElement(remounted.Result).GetProperty("name").GetString());
        Assert.Equal(edited.Config, sessions[2]);
    }

    [Fact]
    public async Task NfsReconnect_FallsBackToSavedNfsConfig_WhenVolumeWasNotCurrentlyMounted()
    {
        var factory = new DelegateNfsClientFactory(_ => new ControllableNfsSession(1, () => true));
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);
        var configStore = AppConfigStore.CreateInMemory();

        configStore.UpsertSavedNfsMount(new SavedNfsMountDto
        {
            VolumeId = "vol-nfs-saved-1",
            DisplayName = "离线恢复盘",
            AutoMount = true,
            Config = new NfsMountConfigDto
            {
                Host = "10.0.0.42",
                Port = 2049,
                PortmapPort = 111,
                ExportPath = "/export/shared",
                Uid = 1001,
                Gid = 1001,
            },
        });

        using var dispatcher = new BridgeDispatcher(
            storageRegistry: registry,
            nfsVolumeManager: manager,
            appConfigStore: configStore);

        var reconnectResp = await DispatchAsync(dispatcher, "nfs.reconnect", new { volumeId = "vol-nfs-saved-1" });
        Assert.Null(reconnectResp.Error);
        var json = ToJsonElement(reconnectResp.Result);
        Assert.Equal("vol-nfs-saved-1", json.GetProperty("id").GetString());
        Assert.Equal("离线恢复盘", json.GetProperty("name").GetString());
        Assert.Equal("connected", json.GetProperty("connectionState").GetString());
        Assert.True(manager.TryGetProvider("vol-nfs-saved-1", out _));
    }

    [Fact]
    public void RollingFileLogger_PrunesOldestPartsChronologically_WhenSameDayExceedsTenParts()
    {
        var logDir = Path.Combine(_tempRoot, "logs-chronological");
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        using var logHost = FilerLogHost.CreateRollingFile(
            new RollingFileLoggerOptions
            {
                LogDirectory = logDir,
                MinimumLevel = LogLevel.Information,
                MaxFileSizeBytes = 4 * 1024,
                MaxRetainedFiles = 4,
            },
            clock: () => now);

        var logger = logHost.CreateLogger("Filer.Tests.Chronological");
        var payload = new string('A', 3500);

        // Emit 16 distinct parts on the same day (part 0 through part 15).
        for (var i = 0; i < 16; i++)
        {
            logger.LogInformation("Part {PartNumber}: {Payload}", i, payload);
        }

        var remainingNames = Directory.GetFiles(logDir, "filer-*.log")
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(4, remainingNames.Length);
        Assert.DoesNotContain("filer-20261206.log", remainingNames);
        Assert.DoesNotContain("filer-20261206.2.log", remainingNames);
        Assert.DoesNotContain("filer-20261206.10.log", remainingNames);

        var diag = logHost.GetDiagnostics();
        Assert.NotNull(diag.CurrentLogFilePath);
        Assert.Contains(Path.GetFileName(diag.CurrentLogFilePath), remainingNames);
        Assert.Contains("filer-20261206.15.log", remainingNames);
        Assert.Contains("filer-20261206.14.log", remainingNames);
        Assert.Contains("filer-20261206.13.log", remainingNames);
        Assert.Contains("filer-20261206.12.log", remainingNames);
    }

    [Fact]
    public async Task ProbeHealthAsync_MarksDisconnectedOnFallbackGetAttrTimeout_WhenFsstatUnsupported()
    {
        var session = new FallbackTimeoutNfsSession();
        var config = new NfsMountConfigDto
        {
            Host = "192.168.10.99",
            Port = 2049,
            PortmapPort = 111,
            ExportPath = "/srv/no-fsstat",
        };

        await using var provider = new NfsStorageProvider(
            "vol-nfs-fallback-timeout",
            "Fallback Timeout Share",
            config,
            session);

        var events = new List<NfsConnectionStateChangedEventDto>();
        provider.ConnectionStateChanged += evt => events.Add(evt);

        var healthy = await provider.ProbeHealthAsync(CancellationToken.None);

        Assert.False(healthy);
        Assert.Equal(VolumeConnectionState.Disconnected, provider.ConnectionState);
        Assert.NotNull(provider.ConnectionError);
        Assert.Contains("超时", provider.ConnectionError);
        var disconnectedEvent = Assert.Single(events);
        Assert.Equal(VolumeConnectionState.Disconnected, disconnectedEvent.State);
        Assert.Equal(nameof(StorageErrorCode.NetworkTimeout), disconnectedEvent.ErrorCode);
    }

    [Fact]
    public void RollingFileLogger_ResumesFromHighestRetainedPart_AfterSameDayRestart()
    {
        var logDir = Path.Combine(_tempRoot, "logs-resume-highest");
        var now = new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero);
        var payload = new string('B', 3500);

        // Session 1: roll through part 15 so base .log and parts 1..11 are pruned, leaving 12..15.
        using (var firstHost = FilerLogHost.CreateRollingFile(
            new RollingFileLoggerOptions
            {
                LogDirectory = logDir,
                MinimumLevel = LogLevel.Information,
                MaxFileSizeBytes = 4 * 1024,
                MaxRetainedFiles = 4,
            },
            clock: () => now))
        {
            var logger = firstHost.CreateLogger("Filer.Tests.Session1");
            for (var i = 0; i < 16; i++)
            {
                logger.LogInformation("Session1 part {Part}: {Payload}", i, payload);
            }
        }

        // Session 2 (same day restart): must continue from part 15/16 rather than recreating part 0.
        using (var secondHost = FilerLogHost.CreateRollingFile(
            new RollingFileLoggerOptions
            {
                LogDirectory = logDir,
                MinimumLevel = LogLevel.Information,
                MaxFileSizeBytes = 4 * 1024,
                MaxRetainedFiles = 4,
            },
            clock: () => now.AddMinutes(5)))
        {
            var logger = secondHost.CreateLogger("Filer.Tests.Session2");
            logger.LogInformation("Session2 startup marker: {Payload}", payload);
            logger.LogInformation("Session2 follow-up marker: {Payload}", payload);

            var remainingNames = Directory.GetFiles(logDir, "filer-*.log")
                .Select(Path.GetFileName)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(4, remainingNames.Length);
            Assert.DoesNotContain("filer-20261206.log", remainingNames);
            Assert.Contains("filer-20261206.16.log", remainingNames);
            Assert.Contains("filer-20261206.17.log", remainingNames);

            var part16Text = File.ReadAllText(Path.Combine(logDir, "filer-20261206.16.log"));
            var part17Text = File.ReadAllText(Path.Combine(logDir, "filer-20261206.17.log"));
            Assert.Contains("Session2 startup marker", part16Text);
            Assert.Contains("Session2 follow-up marker", part17Text);
        }
    }

    [Fact]
    public async Task GetVolumeInfoAsync_MarksDisconnected_WhenInternalStatProbeTimesOut()
    {
        var session = new StatTimeoutNfsSession();
        var config = new NfsMountConfigDto
        {
            Host = "192.168.10.100",
            Port = 2049,
            PortmapPort = 111,
            ExportPath = "/srv/slow-stat",
        };

        await using var provider = new NfsStorageProvider(
            "vol-nfs-stat-timeout",
            "Slow Stat Share",
            config,
            session);

        var events = new List<NfsConnectionStateChangedEventDto>();
        provider.ConnectionStateChanged += evt => events.Add(evt);

        var dto = await provider.GetVolumeInfoAsync(CancellationToken.None);

        Assert.Equal(VolumeConnectionState.Disconnected, dto.ConnectionState);
        Assert.Equal(VolumeConnectionState.Disconnected, provider.ConnectionState);
        Assert.NotNull(dto.ConnectionError);
        Assert.Contains("超时", dto.ConnectionError);
        var disconnectedEvent = Assert.Single(events);
        Assert.Equal(VolumeConnectionState.Disconnected, disconnectedEvent.State);
        Assert.Equal(nameof(StorageErrorCode.NetworkTimeout), disconnectedEvent.ErrorCode);
    }

    private static async Task<RpcResponse> DispatchAsync(BridgeDispatcher dispatcher, string method, object? parameters = null)
    {
        JsonElement? paramElement = parameters is null
            ? null
            : JsonSerializer.SerializeToElement(parameters, BridgeJsonOptions.Default);

        return await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("test-id"),
            Method = method,
            Params = paramElement,
        });
    }

    private static JsonElement ToJsonElement(object? value) =>
        JsonSerializer.SerializeToElement(value, BridgeJsonOptions.Default);

    private sealed class StatTimeoutNfsSession : INfsClientSession
    {
        public bool IsConnected => true;
        public bool IsMounted => true;
        public Task ConnectAsync(string server, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnMountDeviceAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default) =>
            Task.FromException<NfsFileSystemStat>(new OperationCanceledException("Internal volume-info stat deadline elapsed"));
        public Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(int BytesRead, bool Eof)> ReadAtAsync(byte[] fileHandle, ulong offset, byte[] buffer, int bufferOffset, int count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FallbackTimeoutNfsSession : INfsClientSession
    {
        public bool IsConnected => true;
        public bool IsMounted => true;
        public Task ConnectAsync(string server, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnMountDeviceAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default) =>
            Task.FromException<NfsFileSystemStat>(new NfsException("FSSTAT not supported", NfsV3Status.NotSupp));
        public Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromException<NfsFattr>(new OperationCanceledException("Internal probe deadline elapsed"));
        public Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(int BytesRead, bool Eof)> ReadAtAsync(byte[] fileHandle, ulong offset, byte[] buffer, int bufferOffset, int count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateNfsClientFactory : INfsClientFactory
    {
        private readonly Func<NfsMountConfigDto, INfsClientSession> _factory;
        public DelegateNfsClientFactory(Func<NfsMountConfigDto, INfsClientSession> factory) => _factory = factory;
        public INfsClientSession CreateSession(NfsMountConfigDto config) => _factory(config);
    }

    private sealed class ControllableNfsSession : INfsClientSession
    {
        private readonly Func<bool> _isServerOnline;
        public int Id { get; }
        public int DisposeCount { get; private set; }
        public bool IsConnected { get; private set; }
        public bool IsMounted { get; private set; }

        public ControllableNfsSession(int id, Func<bool> isServerOnline)
        {
            Id = id;
            _isServerOnline = isServerOnline;
        }

        private void EnsureOnline()
        {
            if (!_isServerOnline())
            {
                throw new NfsException(
                    "Connection reset by peer",
                    new SocketException((int)SocketError.ConnectionReset));
            }
        }

        public Task ConnectAsync(string server, CancellationToken cancellationToken = default)
        {
            EnsureOnline();
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default)
        {
            EnsureOnline();
            return Task.FromResult<IReadOnlyList<NfsExport>>([new NfsExport("/srv/datasets", ["*"])]);
        }

        public Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default)
        {
            EnsureOnline();
            IsMounted = true;
            return Task.CompletedTask;
        }

        public Task UnMountDeviceAsync(CancellationToken cancellationToken = default)
        {
            IsMounted = false;
            return Task.CompletedTask;
        }

        public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default)
        {
            EnsureOnline();
            return Task.FromResult(new NfsFileSystemStat(
                TotalBytes: 1024UL * 1024 * 1024 * 100,
                FreeBytes: 1024UL * 1024 * 1024 * 60,
                AvailableBytes: 1024UL * 1024 * 1024 * 60,
                TotalFiles: 100_000,
                FreeFiles: 90_000,
                AvailableFiles: 90_000,
                InvariantUntil: TimeSpan.FromSeconds(30)));
        }

        public Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default)
        {
            EnsureOnline();
            var attr = new NfsFattr(NfsType.Reg, 128, DateTime.UtcNow)
            {
                Mode = 0x1A4, // 0644
                Uid = 1000,
                Gid = 1000,
                FileId = 101,
            };
            return Task.FromResult<IReadOnlyList<NfsEntryPlus>>([new NfsEntryPlus("hello.txt", 101, attr, null)]);
        }

        public Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default)
        {
            EnsureOnline();
            return Task.FromResult<IReadOnlyList<NfsEntry>>([new NfsEntry("hello.txt", 101)]);
        }

        public Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default)
        {
            EnsureOnline();
            return Task.FromResult(new NfsFattr(NfsType.Dir, 0, DateTime.UtcNow)
            {
                Mode = 0x1ED,
                Uid = 1000,
                Gid = 1000,
                FileId = 2,
            });
        }

        public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(int BytesRead, bool Eof)> ReadAtAsync(byte[] fileHandle, ulong offset, byte[] buffer, int bufferOffset, int count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            IsConnected = false;
            IsMounted = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingOpenDirectoryShell : ILocalShellFileOperations
    {
        public List<string> OpenedDirectories { get; } = new();
        public bool SupportsRecycleBin => false;
        public void MoveToRecycleBin(string nativePath) => throw new NotSupportedException();
        public void DeletePermanently(string nativePath, bool recursive) => throw new NotSupportedException();
        public RecycleBinInfoDto GetRecycleBinInfo() => new() { Supported = false };
        public void OpenRecycleBin() => throw new NotSupportedException();
        public void EmptyRecycleBin() => throw new NotSupportedException();
        public void OpenWithDefaultApp(string nativePath) => throw new NotSupportedException();
        public void RevealInExplorer(string nativePath) => OpenedDirectories.Add(nativePath);
        public void OpenDirectory(string nativePath) => OpenedDirectories.Add(nativePath);
    }
}
