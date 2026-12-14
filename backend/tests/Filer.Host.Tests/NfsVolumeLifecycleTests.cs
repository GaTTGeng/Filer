using System.Net.Sockets;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Nfs;
using NfsSharp.Protocol;

namespace Filer.Host.Tests;

public sealed class NfsVolumeLifecycleTests
{
    [Fact]
    public async Task DiscoverExportsAsync_ListsNormalizedSortedExports_AndDisposesSession()
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            Exports =
            [
                new NfsExport("/srv/datasets/", ["192.168.10.0/24"]),
                new NfsExport("/export/media", ["*"]),
                new NfsExport("/srv/datasets", ["10.0.0.0/8"]), // duplicate path should be deduplicated
            ],
        });

        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);

        var result = await manager.DiscoverExportsAsync(new NfsDiscoverExportsRequest
        {
            Host = "  192.168.10.88  ",
            Port = 2049,
            PortmapPort = 111,
            Protocol = "NFSv3 (TCP)",
            Uid = 1000,
            Gid = 1000,
            PrivilegedSourcePort = false,
        });

        Assert.Equal("192.168.10.88", result.Host);
        Assert.Equal("NFSv3 (TCP)", result.Protocol);
        Assert.Equal(2, result.Exports.Count);
        Assert.Equal("/export/media", result.Exports[0].Path);
        Assert.Equal(["*"], result.Exports[0].Groups);
        Assert.Equal("/srv/datasets", result.Exports[1].Path);
        Assert.Equal(["192.168.10.0/24"], result.Exports[1].Groups);

        var session = Assert.Single(factory.CreatedSessions);
        Assert.Equal("192.168.10.88", session.ConnectedServer);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, manager.ActiveSessionCount);
    }

    [Fact]
    public async Task DiscoverExportsAsync_V41ProbesOnlyTheChosenPseudoDirectory()
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession());
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        var request = new NfsDiscoverExportsRequest
        {
            Host = "nas.invalid", Protocol = "NFSv4.1", PseudoPath = "/部门//project/",
            Port = 3049, PortmapPort = -1, Uid = 42, Gid = 21,
        };
        var result = await manager.DiscoverExportsAsync(request);
        Assert.Empty(result.Exports);
        var config = Assert.Single(factory.CapturedConfigs);
        Assert.Equal("/部门/project", config.ExportPath);
        Assert.Equal(3049, config.Port);
        Assert.Equal(42, config.Uid);
        Assert.Equal(21, config.Gid);
        Assert.True(config.ReadOnly);
        var session = Assert.Single(factory.CreatedSessions);
        Assert.Null(session.MountedExportPath);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, manager.ActiveSessionCount);
    }

    [Theory]
    [InlineData("NFSv3", "/projects", StorageErrorCode.UnsupportedOperation)]
    [InlineData("NFSv4.1", "/a/../b", StorageErrorCode.InvalidPath)]
    [InlineData("NFSv4.1", "/a/.", StorageErrorCode.InvalidPath)]
    [InlineData("NFSv4.1", "relative", StorageErrorCode.InvalidPath)]
    [InlineData("NFSv4.1", "/projects /", StorageErrorCode.InvalidPath)]
    [InlineData("NFSv4.1", "/a\\b", StorageErrorCode.InvalidPath)]
    [InlineData("NFSv4.1", "/a\0b", StorageErrorCode.InvalidPath)]
    public async Task DiscoverExportsAsync_RejectsInvalidPseudoPathBeforeConnecting(
        string protocol, string path, StorageErrorCode expected)
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession());
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        var error = await Assert.ThrowsAsync<StorageException>(() => manager.DiscoverExportsAsync(
            new NfsDiscoverExportsRequest { Host = "nas.invalid", Protocol = protocol, PseudoPath = path }));
        Assert.Equal(expected, error.ErrorCode);
        Assert.Empty(factory.CreatedSessions);
    }

    [Fact]
    public async Task DiscoverExportsAsync_AlwaysDisposesSession_WhenServerThrows()
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            DiscoverException = new NfsException("Portmap lookup failed", new SocketException((int)SocketError.ConnectionRefused)),
        });

        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            manager.DiscoverExportsAsync(new NfsDiscoverExportsRequest { Host = "192.168.10.99" }));

        Assert.Equal(StorageErrorCode.NetworkUnreachable, ex.ErrorCode);
        Assert.True(ex.Retryable);
        var session = Assert.Single(factory.CreatedSessions);
        Assert.Equal(1, session.DisposeCount);
    }

    [Theory]
    [InlineData("NFSv4.0")]
    [InlineData("NFSv4.2")]
    [InlineData("NFSv4.10")]
    [InlineData("v4")]
    public async Task ProtocolBoundary_RejectsUnsupportedVersions_WithoutOpeningConnection(string protocol)
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession());
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);

        var discoverEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.DiscoverExportsAsync(new NfsDiscoverExportsRequest
            {
                Host = "nas.internal",
                Protocol = protocol,
            }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, discoverEx.ErrorCode);

        var mountEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.MountAsync(new NfsMountRequest
            {
                DisplayName = "Experimental",
                Config = new NfsMountConfigDto
                {
                    Host = "nas.internal",
                    ExportPath = "/srv/data",
                    Protocol = protocol,
                },
            }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, mountEx.ErrorCode);
        Assert.Empty(factory.CreatedSessions);
    }

    [Fact]
    public async Task MountAndUnmount_RegistersRealCapacity_AndReleasesTcpSession()
    {
        const ulong totalBytes = 4UL * 1024 * 1024 * 1024 * 1024; // 4 TiB
        const ulong freeBytes = 3UL * 1024 * 1024 * 1024 * 1024;  // 3 TiB

        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            FileSystemStat = new NfsFileSystemStat(
                TotalBytes: totalBytes,
                FreeBytes: freeBytes,
                AvailableBytes: freeBytes,
                TotalFiles: 1_000_000,
                FreeFiles: 850_000,
                AvailableFiles: 850_000,
                InvariantUntil: TimeSpan.FromSeconds(60)),
        });

        var registry = new StorageRegistry();
        var volumeEvents = new List<StorageVolumesChangedEventArgs>();
        registry.VolumesChanged += (_, e) => volumeEvents.Add(e);

        await using var manager = new NfsVolumeManager(registry, factory);

        var mounted = await manager.MountAsync(new NfsMountRequest
        {
            DisplayName = "实验室共享盘",
            Config = new NfsMountConfigDto
            {
                Host = "192.168.10.88",
                Port = 2049,
                ExportPath = "/srv/datasets/",
                Protocol = "NFSv3 (TCP)",
                Uid = 1000,
                Gid = 1000,
                PrivilegedSourcePort = false,
                DirectoryCache = true,
                ReadOnly = true,
            },
        });

        Assert.Equal(StorageCategory.Nfs, mounted.Category);
        Assert.True(mounted.Mounted);
        Assert.True(mounted.ReadOnly);
        Assert.Equal("实验室共享盘", mounted.Name);
        Assert.Equal("192.168.10.88:/srv/datasets", mounted.Subtitle);
        Assert.Equal("NFSv3", mounted.FileSystem);
        Assert.Equal((long)totalBytes, mounted.TotalBytes);
        Assert.Equal((long)(totalBytes - freeBytes), mounted.UsedBytes);
        Assert.Equal($"{mounted.Id}:/", mounted.RootFolderId);
        Assert.True(mounted.Capabilities.SupportsPosixMode);
        Assert.True(mounted.Capabilities.IsReadOnly);
        Assert.False(mounted.Capabilities.SupportsStreamingWrite);

        var session = Assert.Single(factory.CreatedSessions);
        Assert.Equal("192.168.10.88", session.ConnectedServer);
        Assert.Equal("/srv/datasets", session.MountedExportPath);
        Assert.Equal(1, manager.ActiveSessionCount);

        // Duplicate mount of the same export is rejected cleanly.
        var dupEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.MountAsync(new NfsMountRequest
            {
                DisplayName = "Duplicate",
                Config = new NfsMountConfigDto
                {
                    Host = "192.168.10.88",
                    Port = 2049,
                    ExportPath = "/srv/datasets",
                },
            }));
        Assert.Equal(StorageErrorCode.VolumeAlreadyRegistered, dupEx.ErrorCode);
        Assert.Single(factory.CreatedSessions);

        // Live FSSTAT refresh works.
        var stat = await manager.GetVolumeStatAsync(mounted.Id);
        Assert.Equal((long)totalBytes, stat.TotalBytes);
        Assert.Equal((long)freeBytes, stat.FreeBytes);
        Assert.Equal((long)(totalBytes - freeBytes), stat.UsedBytes);

        // Root node inspection succeeds.
        var rootNode = await registry.GetNodeAsync(StorageAddress.Root(mounted.Id));
        Assert.Equal(FileKind.Folder, rootNode.Kind);
        Assert.Equal("实验室共享盘", rootNode.Name);

        // Safe unmount releases TCP session and unregisters volume.
        var unmounted = await manager.UnmountAsync(mounted.Id);
        Assert.True(unmounted);
        Assert.Equal(0, manager.ActiveSessionCount);
        Assert.False(registry.TryGetProvider(mounted.Id, out _));
        Assert.Equal(1, session.UnmountCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Contains(volumeEvents, e => e.VolumeId == mounted.Id && e.Action == "registered");
        Assert.Contains(volumeEvents, e => e.VolumeId == mounted.Id && e.Action == "unregistered");
    }

    [Fact]
    public async Task UnmountAsync_StillDisposesSocket_WhenRemoteUmntFails()
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            UnmountException = new NfsException("Server unreachable during UMNT", new SocketException((int)SocketError.NetworkUnreachable)),
        });

        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);

        var vol = await manager.MountAsync(new NfsMountRequest
        {
            Config = new NfsMountConfigDto { Host = "10.0.0.5", ExportPath = "/data" },
        });

        var unmounted = await manager.UnmountAsync(vol.Id);
        Assert.True(unmounted);
        Assert.Equal(0, manager.ActiveSessionCount);
        Assert.False(registry.TryGetProvider(vol.Id, out _));

        var session = Assert.Single(factory.CreatedSessions);
        Assert.Equal(1, session.UnmountCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task MountAsync_DisposesSessionAndLeavesRegistryClean_WhenMountFails()
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            MountException = new NfsException("Export access denied", NfsV3Status.Perm),
        });

        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            manager.MountAsync(new NfsMountRequest
            {
                Config = new NfsMountConfigDto { Host = "10.0.0.5", ExportPath = "/restricted" },
            }));

        Assert.Equal(StorageErrorCode.PermissionDenied, ex.ErrorCode);
        Assert.Equal(0, manager.ActiveSessionCount);
        Assert.Equal(0, registry.Count);
        var session = Assert.Single(factory.CreatedSessions);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task NfsSharpClientFactory_BuildsRealNfsClientSession_ForValidV3Config()
    {
        var factory = new NfsSharpClientFactory(TimeSpan.FromSeconds(5));
        await using var session = factory.CreateSession(new NfsMountConfigDto
        {
            Host = "127.0.0.1",
            Port = 2049,
            PortmapPort = 111,
            ExportPath = "/srv/data",
            Protocol = "NFSv3 (TCP)",
            Uid = 0,
            Gid = 0,
            PrivilegedSourcePort = false,
            DirectoryCache = true,
            ReadOnly = false,
        });

        Assert.False(session.IsConnected);
        Assert.False(session.IsMounted);
    }

    [Fact]
    public async Task NonDefaultNfsPort_IsExplicitlyRejected_WhilePortmapPortIsHonored()
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            Exports = [new NfsExport("/srv/data", ["*"])],
        });

        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);

        var discoverEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.DiscoverExportsAsync(new NfsDiscoverExportsRequest
            {
                Host = "nas.internal",
                Port = 2050,
            }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, discoverEx.ErrorCode);

        var mountEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.MountAsync(new NfsMountRequest
            {
                Config = new NfsMountConfigDto
                {
                    Host = "nas.internal",
                    Port = 2050,
                    ExportPath = "/srv/data",
                },
            }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, mountEx.ErrorCode);
        Assert.Empty(factory.CreatedSessions);

        // Non-default PortmapPort is honored and passed through to the client factory.
        var result = await manager.DiscoverExportsAsync(new NfsDiscoverExportsRequest
        {
            Host = "nas.internal",
            Port = 2049,
            PortmapPort = 1111,
        });
        Assert.Single(result.Exports);
        var captured = Assert.Single(factory.CapturedConfigs);
        Assert.Equal(1111, captured.PortmapPort);
    }

    [Fact]
    public async Task UnmountAndDisposeAsync_StillDisposesSession_WhenCancellationTokenAlreadyCancelled()
    {
        var session = new FakeNfsClientSession();
        await session.ConnectAsync("10.0.0.8");
        await session.MountDeviceAsync("/srv/data");

        var provider = new NfsStorageProvider(
            "vol-nfs-cancel-test",
            "Cancel Test",
            new NfsMountConfigDto { Host = "10.0.0.8", ExportPath = "/srv/data" },
            session);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            provider.UnmountAndDisposeAsync(cts.Token));

        Assert.Equal(1, session.DisposeCount);
        Assert.False(provider.IsMounted);
    }

    [Fact]
    public async Task MountAsync_RejectsVolumeIdOwnedByAnotherProvider_WithoutReplacingRegistryEntry()
    {
        var registry = new StorageRegistry();
        var existingLocal = new StubLocalProvider("vol-local-c");
        registry.Register(existingLocal);

        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession());
        await using var manager = new NfsVolumeManager(registry, factory);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            manager.MountAsync(new NfsMountRequest
            {
                VolumeId = "vol-local-c",
                DisplayName = "Colliding NFS",
                Config = new NfsMountConfigDto { Host = "10.0.0.5", ExportPath = "/srv/data" },
            }));

        Assert.Equal(StorageErrorCode.VolumeAlreadyRegistered, ex.ErrorCode);
        Assert.Same(existingLocal, registry.GetProvider("vol-local-c"));
        Assert.Equal(0, manager.ActiveSessionCount);
        Assert.Empty(factory.CreatedSessions);
    }

    [Fact]
    public async Task DisposeAsync_SerializesWithInFlightMount_AndLeavesNoLeakedSessionOrRegistryEntry()
    {
        var mountEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowMountFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            OnMountAsync = async _ =>
            {
                mountEntered.TrySetResult();
                await allowMountFinish.Task;
            },
        });

        var registry = new StorageRegistry();
        var manager = new NfsVolumeManager(registry, factory);

        var mountTask = manager.MountAsync(new NfsMountRequest
        {
            DisplayName = "In-Flight Mount",
            Config = new NfsMountConfigDto { Host = "10.0.0.9", ExportPath = "/srv/data" },
        });

        await mountEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposeTask = manager.DisposeAsync().AsTask();
        Assert.False(disposeTask.IsCompleted);

        allowMountFinish.TrySetResult();

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => mountTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, manager.ActiveSessionCount);
        Assert.Equal(0, registry.Count);
        var session = Assert.Single(factory.CreatedSessions);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task BridgeDispatcher_NfsRpcHandlers_RoundTripDiscoverMountStatUnmount()
    {
        var factory = new FakeNfsClientFactory(_ => new FakeNfsClientSession
        {
            Exports = [new NfsExport("/srv/projects", ["192.168.1.0/24"])],
            FileSystemStat = new NfsFileSystemStat(
                TotalBytes: 2UL * 1024 * 1024 * 1024 * 1024,
                FreeBytes: 500UL * 1024 * 1024 * 1024,
                AvailableBytes: 500UL * 1024 * 1024 * 1024,
                TotalFiles: 500_000,
                FreeFiles: 400_000,
                AvailableFiles: 400_000,
                InvariantUntil: TimeSpan.FromSeconds(30)),
        });

        var registry = new StorageRegistry();
        await using var nfsManager = new NfsVolumeManager(registry, factory);
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: nfsManager);

        // 1. Discover exports
        var discoverJson = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"1","method":"nfs.discoverExports","params":{"host":"nas.local","port":2049,"protocol":"NFSv3 (TCP)","uid":1000,"gid":1000,"privilegedSourcePort":false}}""");
        using (var doc = JsonDocument.Parse(discoverJson))
        {
            var exports = doc.RootElement.GetProperty("result").GetProperty("exports");
            Assert.Equal(1, exports.GetArrayLength());
            Assert.Equal("/srv/projects", exports[0].GetProperty("path").GetString());
        }

        // 2. Mount NFS volume
        var mountJson = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"2","method":"nfs.mount","params":{"displayName":"项目共享","config":{"host":"nas.local","port":2049,"exportPath":"/srv/projects","protocol":"NFSv3 (TCP)","uid":1000,"gid":1000,"privilegedSourcePort":false,"directoryCache":true,"readOnly":false}}}""");
        string volumeId;
        using (var doc = JsonDocument.Parse(mountJson))
        {
            var result = doc.RootElement.GetProperty("result");
            volumeId = result.GetProperty("id").GetString()!;
            Assert.Equal("nfs", result.GetProperty("category").GetString());
            Assert.True(result.GetProperty("mounted").GetBoolean());
            Assert.Equal(2L * 1024 * 1024 * 1024 * 1024, result.GetProperty("totalBytes").GetInt64());
        }

        // 3. Query volume stat
        var statJson = await dispatcher.DispatchJsonAsync(
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "3",
                method = "nfs.getVolumeStat",
                @params = new { volumeId },
            }));
        using (var doc = JsonDocument.Parse(statJson))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(volumeId, result.GetProperty("volumeId").GetString());
            Assert.Equal(500L * 1024 * 1024 * 1024, result.GetProperty("freeBytes").GetInt64());
        }

        // 4. Reject NFSv4.2 via RPC with structured StorageErrorPayload
        var v4Json = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"4","method":"nfs.mount","params":{"displayName":"v4","config":{"host":"nas.local","exportPath":"/srv/projects","protocol":"NFSv4.2"}}}""");
        using (var doc = JsonDocument.Parse(v4Json))
        {
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal(RpcErrorCodes.UnsupportedOperation, error.GetProperty("code").GetInt32());
            Assert.Equal("UNSUPPORTED_OPERATION", error.GetProperty("data").GetProperty("errorCode").GetString());
        }

        // 5. Unmount NFS volume
        var unmountJson = await dispatcher.DispatchJsonAsync(
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "5",
                method = "nfs.unmount",
                @params = new { volumeId },
            }));
        using (var doc = JsonDocument.Parse(unmountJson))
        {
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("unmounted").GetBoolean());
        }

        Assert.Equal(0, nfsManager.ActiveSessionCount);
    }

    [Theory]
    [InlineData(NfsV3Status.NoEnt, StorageErrorCode.PathNotFound)]
    [InlineData(NfsV3Status.Perm, StorageErrorCode.PermissionDenied)]
    [InlineData(13u, StorageErrorCode.PermissionDenied)]
    [InlineData(NfsV3Status.RoFs, StorageErrorCode.ReadOnlyVolume)]
    [InlineData(NfsV3Status.NoSpc, StorageErrorCode.InsufficientSpace)]
    [InlineData(NfsV3Status.NotEmpty, StorageErrorCode.DirectoryNotEmpty)]
    [InlineData(NfsV3Status.Exist, StorageErrorCode.AlreadyExists)]
    [InlineData(NfsV3Status.NotSupp, StorageErrorCode.UnsupportedOperation)]
    public void StorageErrorMapper_MapsNfsV3StatusCodes(uint nfsStatus, StorageErrorCode expectedCode)
    {
        var mapped = StorageErrorMapper.FromException(new NfsException("NFS error", nfsStatus), "vol-nfs-test", "/file");
        Assert.Equal(expectedCode, mapped.ErrorCode);
        Assert.Equal("vol-nfs-test", mapped.VolumeId);
        Assert.Equal("/file", mapped.Path);
    }

    private sealed class FakeNfsClientFactory : INfsClientFactory
    {
        private readonly Func<NfsMountConfigDto, FakeNfsClientSession> _factory;

        public FakeNfsClientFactory(Func<NfsMountConfigDto, FakeNfsClientSession> factory)
        {
            _factory = factory;
        }

        public List<NfsMountConfigDto> CapturedConfigs { get; } = [];
        public List<FakeNfsClientSession> CreatedSessions { get; } = [];

        public INfsClientSession CreateSession(NfsMountConfigDto config)
        {
            CapturedConfigs.Add(config);
            var session = _factory(config);
            CreatedSessions.Add(session);
            return session;
        }
    }

    private sealed class FakeNfsClientSession : INfsClientSession
    {
        public bool IsConnected { get; private set; }
        public bool IsMounted { get; private set; }
        public string? ConnectedServer { get; private set; }
        public string? MountedExportPath { get; private set; }
        public int UnmountCount { get; private set; }
        public int DisposeCount { get; private set; }

        public IReadOnlyList<NfsExport> Exports { get; init; } = Array.Empty<NfsExport>();
        public NfsFileSystemStat FileSystemStat { get; init; } = new(0, 0, 0, 0, 0, 0, TimeSpan.Zero);
        public Exception? ConnectException { get; init; }
        public Exception? DiscoverException { get; init; }
        public Exception? MountException { get; init; }
        public Exception? UnmountException { get; init; }
        public Exception? StatException { get; init; }
        public Func<CancellationToken, Task>? OnMountAsync { get; init; }

        public Task ConnectAsync(string server, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ConnectException is not null)
            {
                throw ConnectException;
            }

            ConnectedServer = server;
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DiscoverException is not null)
            {
                throw DiscoverException;
            }

            return Task.FromResult(Exports);
        }

        public async Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OnMountAsync is not null)
            {
                await OnMountAsync(cancellationToken).ConfigureAwait(false);
            }

            if (MountException is not null)
            {
                throw MountException;
            }

            MountedExportPath = exportPath;
            IsMounted = true;
        }

        public Task UnMountDeviceAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UnmountCount++;
            IsMounted = false;
            if (UnmountException is not null)
            {
                throw UnmountException;
            }

            return Task.CompletedTask;
        }

        public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StatException is not null)
            {
                throw StatException;
            }

            return Task.FromResult(FileSystemStat);
        }

        public Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<NfsEntryPlus>>(Array.Empty<NfsEntryPlus>());
        }

        public Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<NfsEntry>>(Array.Empty<NfsEntry>());
        }

        public Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new NfsFattr(NfsType.Dir, 4096, DateTime.UtcNow)
            {
                Mode = 0x1ED, // 0755
                Uid = 1000,
                Gid = 1000,
                FileId = 1,
            });
        }

        public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new NfsException("Not a symlink", NfsV3Status.Inval);
        }

        public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new NfsLookup([1, 2, 3, 4], new NfsFattr(NfsType.Dir, 4096, DateTime.UtcNow)));
        }

        public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new NfsLookup([1, 2, 3, 5], new NfsFattr(NfsType.Reg, 0, DateTime.UtcNow)));
        }

        public Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new NfsLookup([1, 2, 3, 6], new NfsFattr(NfsType.Reg, 0, DateTime.UtcNow)));
        }

        public Task<(int BytesRead, bool Eof)> ReadAtAsync(
            byte[] fileHandle,
            ulong offset,
            byte[] buffer,
            int bufferOffset,
            int count,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult((0, true));
        }

        public Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            IsMounted = false;
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubLocalProvider : IStorageProvider
    {
        public StubLocalProvider(string volumeId) => VolumeId = volumeId;
        public string VolumeId { get; }
        public StorageCategory Category => StorageCategory.Local;
        public StorageCapabilities Capabilities { get; } = new();

        public Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageVolumeDto { Id = VolumeId, Category = StorageCategory.Local, Mounted = true });

        public Task<DirectoryListingDto> ListDirectoryAsync(string path, ListDirectoryOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<FileNodeDto> GetNodeAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<FileNodeDto> CreateDirectoryAsync(string path, CreateDirectoryOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<FileNodeDto> CreateFileAsync(string path, CreateFileOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<FileNodeDto> MoveAsync(string sourcePath, string destinationPath, ConflictResolution conflictResolution = ConflictResolution.Fail, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task DeleteAsync(string path, DeleteOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Stream> OpenWriteAsync(string path, WriteFileOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
