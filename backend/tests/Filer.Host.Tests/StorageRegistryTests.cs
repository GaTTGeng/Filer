using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;

namespace Filer.Host.Tests;

public sealed class StorageRegistryTests
{
    [Fact]
    public async Task RegisterLookupFilterAndUnregister_ManageLocalAndNfsProviders()
    {
        var registry = new StorageRegistry();
        var events = new List<StorageVolumesChangedEventArgs>();
        registry.VolumesChanged += (_, e) => events.Add(e);

        var local = new FakeStorageProvider("vol-local-c", StorageCategory.Local, new StorageCapabilities
        {
            SupportsRecycleBin = true,
            SupportsDirectoryWatch = true,
        });
        var nfs = new FakeStorageProvider("vol-nfs-media", StorageCategory.Nfs, new StorageCapabilities
        {
            SupportsPosixMode = true,
            SupportsSymlinks = true,
            SupportsCaseSensitiveNames = true,
        });

        registry.Register(local);
        registry.Register(nfs);

        Assert.Equal(2, registry.Count);
        Assert.Same(local, registry.GetProvider("vol-local-c"));
        Assert.Single(registry.GetProviders(StorageCategory.Local));
        Assert.Single(registry.GetProviders(StorageCategory.Nfs));

        var allVolumes = await registry.ListVolumesAsync();
        Assert.Equal(2, allVolumes.Count);

        var nfsVolumes = await registry.ListVolumesAsync(StorageCategory.Nfs);
        Assert.Single(nfsVolumes);
        Assert.Equal("vol-nfs-media", nfsVolumes[0].Id);

        // Duplicate registration fails unless replaceExisting = true
        var dupEx = Assert.Throws<StorageException>(() => registry.Register(local));
        Assert.Equal(StorageErrorCode.VolumeAlreadyRegistered, dupEx.ErrorCode);

        registry.Register(local, replaceExisting: true);
        Assert.True(registry.Unregister("vol-nfs-media"));
        Assert.False(registry.Unregister("vol-nfs-media"));
        Assert.Equal(1, registry.Count);

        Assert.Equal(["registered", "registered", "updated", "unregistered"], events.Select(e => e.Action).ToArray());
    }

    [Fact]
    public async Task RegistryDispatch_NormalizesPathsAndEnforcesGuards()
    {
        var registry = new StorageRegistry();
        var nfs = new FakeStorageProvider("vol-nfs-media", StorageCategory.Nfs, new StorageCapabilities
        {
            SupportsPosixMode = true,
            SupportsRecycleBin = false,
            SupportsSymlinks = true,
        });
        var readOnlyNfs = new FakeStorageProvider("vol-nfs-ro", StorageCategory.Nfs, new StorageCapabilities
        {
            SupportsPosixMode = true,
            IsReadOnly = true,
        });

        registry.Register(nfs);
        registry.Register(readOnlyNfs);

        // Path normalization before reaching provider
        await registry.CreateDirectoryAsync(StorageAddress.Create("vol-nfs-media", "\\projects\\2026\\..\\v1\\"));
        Assert.Equal("/projects/v1", nfs.LastPath);

        // Read-only volume blocks mutations
        var roEx = await Assert.ThrowsAsync<StorageException>(() =>
            registry.CreateFileAsync(StorageAddress.Create("vol-nfs-ro", "/readme.txt")));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, roEx.ErrorCode);

        // Recycle bin rejected when provider doesn't support it
        var recycleEx = await Assert.ThrowsAsync<StorageException>(() =>
            registry.DeleteAsync(
                StorageAddress.Create("vol-nfs-media", "/projects/v1"),
                new DeleteOptions { UseRecycleBin = true }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, recycleEx.ErrorCode);

        // Deleting root rejected
        var rootDelEx = await Assert.ThrowsAsync<StorageException>(() =>
            registry.DeleteAsync(StorageAddress.Root("vol-nfs-media")));
        Assert.Equal(StorageErrorCode.InvalidOperation, rootDelEx.ErrorCode);

        // Cross-volume move rejected
        var crossMoveEx = await Assert.ThrowsAsync<StorageException>(() =>
            registry.MoveAsync(
                StorageAddress.Create("vol-nfs-media", "/a.txt"),
                StorageAddress.Create("vol-nfs-ro", "/a.txt")));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, crossMoveEx.ErrorCode);

        // Unknown volume returns VolumeNotFound
        var missingVolEx = await Assert.ThrowsAsync<StorageException>(() =>
            registry.GetNodeAsync(StorageAddress.Create("vol-missing", "/a.txt")));
        Assert.Equal(StorageErrorCode.VolumeNotFound, missingVolEx.ErrorCode);

        // Streaming read/write works through registry
        await using (var writeStream = await registry.OpenWriteAsync(StorageAddress.Create("vol-nfs-media", "/hello.txt")))
        {
            var bytes = Encoding.UTF8.GetBytes("hello filer");
            await writeStream.WriteAsync(bytes);
        }

        await using (var readStream = await registry.OpenReadAsync(StorageAddress.Create("vol-nfs-media", "/hello.txt")))
        using (var reader = new StreamReader(readStream, Encoding.UTF8))
        {
            Assert.Equal("hello filer", await reader.ReadToEndAsync());
        }
    }

    [Fact]
    public async Task RegistryDispatch_TranslatesProviderExceptionsToStorageException()
    {
        var registry = new StorageRegistry();
        var provider = new FakeStorageProvider("vol-nfs-err", StorageCategory.Nfs, new StorageCapabilities())
        {
            NextException = new TimeoutException("NFS RPC timed out after 5000ms"),
        };
        registry.Register(provider);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            registry.ListDirectoryAsync(StorageAddress.Create("vol-nfs-err", "/exports")));

        Assert.Equal(StorageErrorCode.NetworkTimeout, ex.ErrorCode);
        Assert.Equal(RpcErrorCodes.NetworkTimeout, ex.RpcCode);
        Assert.True(ex.Retryable);
        Assert.Equal("vol-nfs-err", ex.VolumeId);
        Assert.Equal("/exports", ex.Path);
    }

    [Fact]
    public async Task BridgeDispatcher_ExposesStorageRpcMethodsAndStructuredErrors()
    {
        var registry = new StorageRegistry();
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry);
        var pushedEvents = new List<string>();
        dispatcher.EventPublished += pushedEvents.Add;

        var local = new FakeStorageProvider("vol-local-c", StorageCategory.Local, new StorageCapabilities
        {
            SupportsRecycleBin = true,
            SupportsDirectoryWatch = true,
        });
        registry.Register(local);

        // Verify volumesChanged event was emitted
        var evtJson = Assert.Single(pushedEvents);
        using (var evtDoc = JsonDocument.Parse(evtJson))
        {
            Assert.Equal("storage.volumesChanged", evtDoc.RootElement.GetProperty("event").GetString());
            Assert.Equal("vol-local-c", evtDoc.RootElement.GetProperty("payload").GetProperty("volumeId").GetString());
            Assert.Equal("registered", evtDoc.RootElement.GetProperty("payload").GetProperty("action").GetString());
        }

        // storage.listVolumes
        var listVolJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":"1","method":"storage.listVolumes"}
            """);
        using (var doc = JsonDocument.Parse(listVolJson))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(1, result.GetArrayLength());
            Assert.Equal("vol-local-c", result[0].GetProperty("id").GetString());
        }

        // storage.createDirectory + storage.listDirectory
        var mkdirJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":"2","method":"storage.createDirectory","params":{"volumeId":"vol-local-c","path":"\\docs\\specs"}}
            """);
        using (var doc = JsonDocument.Parse(mkdirJson))
        {
            var node = doc.RootElement.GetProperty("result");
            Assert.Equal("/docs/specs", node.GetProperty("path").GetString());
            Assert.Equal("folder", node.GetProperty("kind").GetString());
        }

        // Error response for missing volume includes structured StorageErrorPayload in error.data
        var errJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":"3","method":"storage.getNode","params":{"volumeId":"vol-unknown","path":"/missing.txt"}}
            """);
        using (var doc = JsonDocument.Parse(errJson))
        {
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal(RpcErrorCodes.VolumeNotFound, error.GetProperty("code").GetInt32());

            var data = error.GetProperty("data");
            Assert.Equal("VOLUME_NOT_FOUND", data.GetProperty("errorCode").GetString());
            Assert.Equal(RpcErrorCodes.VolumeNotFound, data.GetProperty("rpcCode").GetInt32());
            Assert.Equal("vol-unknown", data.GetProperty("volumeId").GetString());
            Assert.False(data.GetProperty("retryable").GetBoolean());
        }
    }

    private sealed class FakeStorageProvider : IStorageProvider
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FileNodeDto> _nodes = new(StringComparer.Ordinal);

        public string VolumeId { get; }
        public StorageCategory Category { get; }
        public StorageCapabilities Capabilities { get; }
        public string? LastPath { get; private set; }
        public Exception? NextException { get; set; }

        public FakeStorageProvider(string volumeId, StorageCategory category, StorageCapabilities capabilities)
        {
            VolumeId = volumeId;
            Category = category;
            Capabilities = capabilities;
        }

        private void ThrowIfConfigured()
        {
            if (NextException is not null)
            {
                var ex = NextException;
                NextException = null;
                throw ex;
            }
        }

        public Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            return Task.FromResult(new StorageVolumeDto
            {
                Id = VolumeId,
                Name = VolumeId,
                Subtitle = Category.ToString(),
                Category = Category,
                RootFolderId = StorageAddress.Root(VolumeId).ToNodeId(),
                RootPath = StoragePath.Root,
                Mounted = true,
                ReadOnly = Capabilities.IsReadOnly,
                UsedBytes = 100,
                TotalBytes = 1000,
                FileSystem = Category == StorageCategory.Nfs ? "NFSv3" : "NTFS",
                Capabilities = Capabilities,
            });
        }

        public Task<DirectoryListingDto> ListDirectoryAsync(
            string path,
            ListDirectoryOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = path;
            var entries = _nodes.Values.Where(n => n.ParentPath == path).ToArray();
            return Task.FromResult(new DirectoryListingDto
            {
                Address = StorageAddress.Create(VolumeId, path),
                Entries = entries,
            });
        }

        public Task<FileNodeDto> GetNodeAsync(string path, CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = path;
            if (!_nodes.TryGetValue(path, out var node))
            {
                throw new StorageException(StorageErrorCode.PathNotFound, $"Path '{path}' not found.", VolumeId, path);
            }

            return Task.FromResult(node);
        }

        public Task<FileNodeDto> CreateDirectoryAsync(
            string path,
            CreateDirectoryOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = path;
            var node = BuildNode(path, FileKind.Folder);
            _nodes[path] = node;
            return Task.FromResult(node);
        }

        public Task<FileNodeDto> CreateFileAsync(
            string path,
            CreateFileOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = path;
            var node = BuildNode(path, FileKind.Document);
            _nodes[path] = node;
            _files[path] = Array.Empty<byte>();
            return Task.FromResult(node);
        }

        public Task<FileNodeDto> MoveAsync(
            string sourcePath,
            string destinationPath,
            ConflictResolution conflictResolution = ConflictResolution.Fail,
            CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = destinationPath;
            var moved = BuildNode(destinationPath, FileKind.Document);
            _nodes.Remove(sourcePath);
            _nodes[destinationPath] = moved;
            return Task.FromResult(moved);
        }

        public Task DeleteAsync(
            string path,
            DeleteOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = path;
            _nodes.Remove(path);
            _files.Remove(path);
            return Task.CompletedTask;
        }

        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = path;
            if (!_files.TryGetValue(path, out var content))
            {
                throw new FileNotFoundException($"File '{path}' not found.");
            }

            return Task.FromResult<Stream>(new MemoryStream(content, writable: false));
        }

        public Task<Stream> OpenWriteAsync(
            string path,
            WriteFileOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfConfigured();
            LastPath = path;
            return Task.FromResult<Stream>(new CallbackMemoryStream(bytes =>
            {
                _files[path] = bytes;
                _nodes[path] = BuildNode(path, FileKind.Document, bytes.Length);
            }));
        }

        private FileNodeDto BuildNode(string path, FileKind kind, long size = 0)
        {
            var address = StorageAddress.Create(VolumeId, path);
            var parent = address.Parent;
            var now = DateTimeOffset.UtcNow;
            return new FileNodeDto
            {
                Id = address.ToNodeId(),
                ParentId = parent?.ToNodeId(),
                VolumeId = VolumeId,
                Path = address.Path,
                ParentPath = parent?.Path,
                Name = address.Name,
                Kind = kind,
                KindLabel = kind == FileKind.Folder ? "Folder" : "File",
                SizeBytes = size,
                CreatedAt = now,
                ModifiedAt = now,
            };
        }

        private sealed class CallbackMemoryStream : MemoryStream
        {
            private readonly Action<byte[]> _onClose;
            private bool _committed;

            public CallbackMemoryStream(Action<byte[]> onClose) => _onClose = onClose;

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_committed)
                {
                    _committed = true;
                    _onClose(ToArray());
                }

                base.Dispose(disposing);
            }
        }
    }
}
