using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Nfs;
using NfsSharp.Protocol;

namespace Filer.Host.Tests;

public sealed class NfsBrowseAndPosixTests
{
    [Fact]
    public async Task ListDirectoryAsync_MapsReadDirPlusAttributesAndSymlinks_Accurately()
    {
        var atime = new NfsTimestamp(1_760_000_100, 123_000_000);
        var mtime = new NfsTimestamp(1_760_000_200, 456_000_000);
        var ctime = new NfsTimestamp(1_760_000_300, 789_000_000);

        var session = new InMemoryNfsSession();
        session.Directories["."] =
        [
            new NfsEntryPlus(".", 1, CreateAttr(NfsType.Dir, 4096, 0x1ED, 0, 0, 1, atime, mtime, ctime), null),
            new NfsEntryPlus("..", 1, CreateAttr(NfsType.Dir, 4096, 0x1ED, 0, 0, 1, atime, mtime, ctime), null),
            new NfsEntryPlus("src", 101, CreateAttr(NfsType.Dir, 4096, 0x1ED, 1000, 1001, 101, atime, mtime, ctime), null),
            new NfsEntryPlus("main.cs", 102, CreateAttr(NfsType.Reg, 2048, 0x1A4, 1000, 1001, 102, atime, mtime, ctime), null),
            new NfsEntryPlus(".env", 103, CreateAttr(NfsType.Reg, 64, 0x180, 1000, 1001, 103, atime, mtime, ctime), null),
            new NfsEntryPlus("latest", 104, CreateAttr(NfsType.Lnk, 3, 0x1FF, 1000, 1001, 104, atime, mtime, ctime), null),
            // Entry with null Attr in READDIRPLUS should trigger GETATTR fallback.
            new NfsEntryPlus("fallback.txt", 105, null, null),
        ];
        session.Attributes["fallback.txt"] = CreateAttr(NfsType.Reg, 512, 0x1A4, 1000, 1001, 105, atime, mtime, ctime);
        session.Symlinks["latest"] = "src";

        var provider = await MountProviderAsync(session, readOnly: false);

        var listing = await provider.ListDirectoryAsync("/", new ListDirectoryOptions
        {
            IncludeHidden = true,
            ResolveSymlinks = true,
        });

        Assert.Equal(StoragePath.Root, listing.Address.Path);
        Assert.Equal(5, listing.Entries.Count); // "." and ".." filtered out

        var srcDir = Assert.Single(listing.Entries, e => e.Name == "src");
        Assert.Equal(FileKind.Folder, srcDir.Kind);
        Assert.Equal("/src", srcDir.Path);
        Assert.Equal(0, srcDir.SizeBytes);
        Assert.Equal(0x1ED, srcDir.PosixMode); // 0755
        Assert.Equal(1000, srcDir.Uid);
        Assert.Equal(1001, srcDir.Gid);
        Assert.Equal(101UL, srcDir.Inode);
        Assert.Equal(mtime.ToDateTimeUtc(), srcDir.ModifiedAt.UtcDateTime);
        Assert.Equal(atime.ToDateTimeUtc(), srcDir.AccessedAt!.Value.UtcDateTime);
        Assert.Equal(ctime.ToDateTimeUtc(), srcDir.ChangedAt!.Value.UtcDateTime);

        var csFile = Assert.Single(listing.Entries, e => e.Name == "main.cs");
        Assert.Equal(FileKind.Code, csFile.Kind);
        Assert.Equal("cs", csFile.Extension);
        Assert.Equal("csharp", csFile.Language);
        Assert.Equal(2048, csFile.SizeBytes);
        Assert.Equal(0x1A4, csFile.PosixMode); // 0644
        Assert.False(csFile.IsHidden);

        var dotEnv = Assert.Single(listing.Entries, e => e.Name == ".env");
        Assert.True(dotEnv.IsHidden);
        Assert.Equal(FileKind.Config, dotEnv.Kind);
        Assert.Equal(0x180, dotEnv.PosixMode); // 0600

        var symlink = Assert.Single(listing.Entries, e => e.Name == "latest");
        Assert.Equal(FileKind.Symlink, symlink.Kind);
        Assert.True(symlink.IsSymlink);
        Assert.Equal("src", symlink.SymlinkTarget);
        Assert.Equal(104UL, symlink.Inode);

        var fallbackFile = Assert.Single(listing.Entries, e => e.Name == "fallback.txt");
        Assert.Equal(FileKind.Document, fallbackFile.Kind);
        Assert.Equal(512, fallbackFile.SizeBytes);

        // Verify IncludeHidden=false and ResolveSymlinks=false options.
        var filtered = await provider.ListDirectoryAsync("/", new ListDirectoryOptions
        {
            IncludeHidden = false,
            ResolveSymlinks = false,
        });
        Assert.DoesNotContain(filtered.Entries, e => e.Name == ".env");
        var unresolvedLink = Assert.Single(filtered.Entries, e => e.Name == "latest");
        Assert.Null(unresolvedLink.SymlinkTarget);
    }

    [Fact]
    public async Task ManualRefreshRpc_BypassesCachedReadDirPlus_WithoutReplacingTheSession()
    {
        var session = new InMemoryNfsSession();
        session.Directories["docs"] = [];
        session.BasicDirectories["docs"] = [new NfsEntry("new.txt", 201), new NfsEntry(".hidden", 202)];
        session.Attributes["docs/new.txt"] = CreateAttr(NfsType.Reg, 42, 0x1A4, 500, 500, 201);
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, new SingleSessionFactory(session));
        using var bridge = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var volume = await manager.MountAsync(new NfsMountRequest
        {
            Config = new NfsMountConfigDto { Host = "test.invalid", ExportPath = "/share", DirectoryCache = true },
        });
        var provider = Assert.Single(manager.GetMountedProviders());
        Assert.Empty((await provider.ListDirectoryAsync("/docs")).Entries);

        var request = new RpcRequest
        {
            Method = "storage.listDirectory",
            Params = JsonSerializer.SerializeToElement(new
            {
                volumeId = volume.Id, path = "/docs", includeHidden = false, bypassCache = true,
            }),
        };
        var response = await bridge.DispatchAsync(request);
        Assert.Null(response.Error);
        var listing = Assert.IsType<DirectoryListingDto>(response.Result);
        Assert.Equal("/docs/new.txt", Assert.Single(listing.Entries).Path);
        Assert.Same(provider, Assert.Single(manager.GetMountedProviders()));
        Assert.Same(session, provider.Session);

        session.Attributes.Clear();
        Assert.NotNull((await bridge.DispatchAsync(request)).Error);
    }

    [Fact]
    public async Task ListDirectoryAsync_FallsBackToGetItemList_WhenReadDirPlusNotSupported()
    {
        var session = new InMemoryNfsSession
        {
            ReadDirPlusException = new NfsException("READDIRPLUS disabled", NfsV3Status.NotSupp),
        };
        session.BasicDirectories["docs"] =
        [
            new NfsEntry(".", 10),
            new NfsEntry("..", 1),
            new NfsEntry("guide.md", 201),
        ];
        session.Attributes["docs/guide.md"] = CreateAttr(NfsType.Reg, 1024, 0x1A4, 500, 500, 201);

        var provider = await MountProviderAsync(session, readOnly: false);

        var listing = await provider.ListDirectoryAsync("/docs");

        var entry = Assert.Single(listing.Entries);
        Assert.Equal("guide.md", entry.Name);
        Assert.Equal("/docs/guide.md", entry.Path);
        Assert.Equal(FileKind.Document, entry.Kind);
        Assert.Equal("markdown", entry.Language);
        Assert.Equal(1024, entry.SizeBytes);
        Assert.Equal(201UL, entry.Inode);
        Assert.Equal(500, entry.Uid);
        Assert.Equal(500, entry.Gid);
    }

    [Fact]
    public async Task ResolveSymlinkAsync_ResolvesRelativeAbsoluteAndChainedTargets_WithinExport()
    {
        var session = new InMemoryNfsSession();
        session.Attributes["photos"] = CreateAttr(NfsType.Dir, 4096, 0x1ED, 1000, 1000, 300);
        session.Attributes["models"] = CreateAttr(NfsType.Dir, 4096, 0x1ED, 1000, 1000, 309);
        session.Attributes["links/to-dir"] = CreateAttr(NfsType.Lnk, 10, 0x1FF, 1000, 1000, 301);
        session.Symlinks["links/to-dir"] = "../photos/2026";
        session.Attributes["photos/2026"] = CreateAttr(NfsType.Dir, 4096, 0x1ED, 1000, 1000, 302);

        session.Attributes["links/abs-file"] = CreateAttr(NfsType.Lnk, 30, 0x1FF, 1000, 1000, 303);
        session.Symlinks["links/abs-file"] = "/srv/datasets/models/v1.bin";
        session.Attributes["models/v1.bin"] = CreateAttr(NfsType.Reg, 8192, 0x1A4, 1000, 1000, 304);

        session.Attributes["links/chain-a"] = CreateAttr(NfsType.Lnk, 7, 0x1FF, 1000, 1000, 305);
        session.Symlinks["links/chain-a"] = "chain-b";
        session.Attributes["links/chain-b"] = CreateAttr(NfsType.Lnk, 18, 0x1FF, 1000, 1000, 306);
        session.Symlinks["links/chain-b"] = "../models/v1.bin";

        session.Attributes["links/space-link"] = CreateAttr(NfsType.Lnk, 12, 0x1FF, 1000, 1000, 307);
        session.Symlinks["links/space-link"] = "../ report ";
        session.Attributes[" report "] = CreateAttr(NfsType.Reg, 64, 0x1A4, 1000, 1000, 308);

        var provider = await MountProviderAsync(session, readOnly: false, exportPath: "/srv/datasets");

        var resolvedDir = await provider.ResolveSymlinkAsync("/links/to-dir");
        Assert.Equal("/links/to-dir", resolvedDir.LinkPath);
        Assert.Equal("../photos/2026", resolvedDir.RawTarget);
        Assert.Equal("/photos/2026", resolvedDir.TargetPath);
        Assert.Equal(FileKind.Folder, resolvedDir.TargetNode.Kind);
        Assert.Equal("2026", resolvedDir.TargetNode.Name);

        var resolvedFile = await provider.ResolveSymlinkAsync("/links/abs-file");
        Assert.Equal("/models/v1.bin", resolvedFile.TargetPath);
        Assert.Equal(FileKind.Binary, resolvedFile.TargetNode.Kind);
        Assert.Equal(8192, resolvedFile.TargetNode.SizeBytes);

        var resolvedChain = await provider.ResolveSymlinkAsync("/links/chain-a");
        Assert.Equal("/models/v1.bin", resolvedChain.TargetPath);
        Assert.Equal("chain-b", resolvedChain.RawTarget);
        Assert.Equal(304UL, resolvedChain.TargetNode.Inode);

        var resolvedSpace = await provider.ResolveSymlinkAsync("/links/space-link");
        Assert.Equal("/ report ", resolvedSpace.TargetPath);
        Assert.Equal("../ report ", resolvedSpace.RawTarget);
        Assert.Equal(" report ", resolvedSpace.TargetNode.Name);
        Assert.Equal(308UL, resolvedSpace.TargetNode.Inode);
    }

    [Fact]
    public async Task ResolveSymlinkAsync_ExpandsIntermediateSymlinkBeforeCollapsingParentSegment()
    {
        var session = new InMemoryNfsSession();
        // /alias -> sub/dir, /link -> alias/../file should resolve to /sub/file (NOT /file)
        session.Attributes["alias"] = CreateAttr(NfsType.Lnk, 7, 0x1FF, 1000, 1000, 350);
        session.Symlinks["alias"] = "sub/dir";
        session.Attributes["sub"] = CreateAttr(NfsType.Dir, 4096, 0x1ED, 1000, 1000, 351);
        session.Attributes["sub/dir"] = CreateAttr(NfsType.Dir, 4096, 0x1ED, 1000, 1000, 352);
        session.Attributes["sub/file"] = CreateAttr(NfsType.Reg, 222, 0x1A4, 1000, 1000, 353);
        session.Attributes["file"] = CreateAttr(NfsType.Reg, 999, 0x1A4, 1000, 1000, 354);
        session.Attributes["link"] = CreateAttr(NfsType.Lnk, 13, 0x1FF, 1000, 1000, 355);
        session.Symlinks["link"] = "alias/../file";

        var provider = await MountProviderAsync(session, readOnly: false, exportPath: "/srv/datasets");

        var resolved = await provider.ResolveSymlinkAsync("/link");
        Assert.Equal("/sub/file", resolved.TargetPath);
        Assert.Equal("file", resolved.TargetNode.Name);
        Assert.Equal(222, resolved.TargetNode.SizeBytes);
        Assert.Equal(353UL, resolved.TargetNode.Inode);
    }

    [Fact]
    public async Task ListDirectoryAndSetPosixMode_PreserveLiteralBackslashesInPosixNames()
    {
        var session = new InMemoryNfsSession();
        session.Directories["."] =
        [
            new NfsEntryPlus(@"a\b", 801, CreateAttr(NfsType.Reg, 111, 0x1A4, 1000, 1000, 801), null),
            new NfsEntryPlus(@"c\d", 802, null, null),
        ];
        session.Attributes[@"a\b"] = CreateAttr(NfsType.Reg, 111, 0x1A4, 1000, 1000, 801);
        session.Attributes[@"c\d"] = CreateAttr(NfsType.Reg, 222, 0x1A4, 1000, 1000, 802);
        session.Attributes["a/b"] = CreateAttr(NfsType.Reg, 999, 0x1A4, 1000, 1000, 803);

        var factory = new SingleSessionFactory(session);
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);

        var mounted = await manager.MountAsync(new NfsMountRequest
        {
            DisplayName = "POSIX Backslash Test",
            Config = new NfsMountConfigDto
            {
                Host = "192.168.10.88",
                ExportPath = "/srv/posix",
                Uid = 1000,
                Gid = 1000,
                ReadOnly = false,
            },
        });

        var listing = await registry.ListDirectoryAsync(StorageAddress.CreatePosix(mounted.Id, "/"));
        var abEntry = Assert.Single(listing.Entries, e => e.Name == @"a\b");
        Assert.Equal(@"/a\b", abEntry.Path);
        Assert.Equal($@"{mounted.Id}:/a\b", abEntry.Id);

        var cdEntry = Assert.Single(listing.Entries, e => e.Name == @"c\d");
        Assert.Equal(@"/c\d", cdEntry.Path);
        Assert.Equal(222, cdEntry.SizeBytes);

        // Chmod via JSON-RPC must target literal "a\b", never "a/b".
        var chmodJson = await dispatcher.DispatchJsonAsync(
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "bs1",
                method = "nfs.setPosixMode",
                @params = new { volumeId = mounted.Id, path = @"/a\b", posixMode = 0x1ED },
            }));
        using (var doc = JsonDocument.Parse(chmodJson))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(@"/a\b", result.GetProperty("path").GetString());
            Assert.Equal(0x1ED, result.GetProperty("posixMode").GetInt32());
        }

        Assert.Single(session.ChmodCalls);
        Assert.Equal((@"a\b", 0x1EDu), session.ChmodCalls[0]);
        Assert.Equal(0x1A4u, session.Attributes["a/b"].Mode);
    }

    [Fact]
    public async Task ResolveSymlinkAsync_RejectsEscapeOutsideExportAndCycles()
    {
        var session = new InMemoryNfsSession();
        session.Attributes["escape-abs"] = CreateAttr(NfsType.Lnk, 11, 0x1FF, 1000, 1000, 401);
        session.Symlinks["escape-abs"] = "/etc/passwd";

        session.Attributes["sub/escape-rel"] = CreateAttr(NfsType.Lnk, 15, 0x1FF, 1000, 1000, 402);
        session.Symlinks["sub/escape-rel"] = "../../secret.txt";

        session.Attributes["loop-a"] = CreateAttr(NfsType.Lnk, 6, 0x1FF, 1000, 1000, 403);
        session.Symlinks["loop-a"] = "loop-b";
        session.Attributes["loop-b"] = CreateAttr(NfsType.Lnk, 6, 0x1FF, 1000, 1000, 404);
        session.Symlinks["loop-b"] = "loop-a";

        session.Attributes["regular.txt"] = CreateAttr(NfsType.Reg, 12, 0x1A4, 1000, 1000, 405);

        var provider = await MountProviderAsync(session, readOnly: false, exportPath: "/srv/datasets");

        var absEx = await Assert.ThrowsAsync<StorageException>(() => provider.ResolveSymlinkAsync("/escape-abs"));
        Assert.Equal(StorageErrorCode.InvalidPath, absEx.ErrorCode);

        var relEx = await Assert.ThrowsAsync<StorageException>(() => provider.ResolveSymlinkAsync("/sub/escape-rel"));
        Assert.Equal(StorageErrorCode.InvalidPath, relEx.ErrorCode);

        var loopEx = await Assert.ThrowsAsync<StorageException>(() => provider.ResolveSymlinkAsync("/loop-a"));
        Assert.Equal(StorageErrorCode.InvalidOperation, loopEx.ErrorCode);

        var nonLinkEx = await Assert.ThrowsAsync<StorageException>(() => provider.ResolveSymlinkAsync("/regular.txt"));
        Assert.Equal(StorageErrorCode.InvalidOperation, nonLinkEx.ErrorCode);
    }

    [Fact]
    public async Task SetPosixModeAsync_CallsChmodAndGuardedSetAttr_AndReturnsRefreshedNode()
    {
        var session = new InMemoryNfsSession();
        session.Attributes["scripts/deploy.sh"] = CreateAttr(NfsType.Reg, 256, 0x1A4, 1000, 1000, 501); // 0644

        var provider = await MountProviderAsync(session, readOnly: false);

        // Unguarded CHMOD -> 0755 (0x1ED)
        var updated = await provider.SetPosixModeAsync("/scripts/deploy.sh", 0x1ED);
        Assert.Equal(0x1ED, updated.PosixMode);
        Assert.Single(session.ChmodCalls);
        Assert.Equal(("scripts/deploy.sh", 0x1EDu), session.ChmodCalls[0]);
        Assert.Empty(session.GuardedSetAttrCalls);

        // Guarded SETATTR -> 0700 (0x1C0)
        var guard = new NfsTimestamp(1_760_000_300, 500_000_000);
        var updatedGuarded = await provider.SetPosixModeAsync("/scripts/deploy.sh", 0x1C0, guard);
        Assert.Equal(0x1C0, updatedGuarded.PosixMode);
        Assert.Single(session.GuardedSetAttrCalls);
        Assert.Equal("scripts/deploy.sh", session.GuardedSetAttrCalls[0].Path);
        Assert.Equal(0x1C0u, session.GuardedSetAttrCalls[0].Attributes.Mode);
        Assert.Equal(guard, session.GuardedSetAttrCalls[0].GuardCtime);
    }

    [Fact]
    public async Task SetPosixModeAsync_BlocksReadOnlyMount_WithoutSendingRpc()
    {
        var session = new InMemoryNfsSession();
        session.Attributes["report.pdf"] = CreateAttr(NfsType.Reg, 4096, 0x1A4, 1000, 1000, 601);

        var provider = await MountProviderAsync(session, readOnly: true);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            provider.SetPosixModeAsync("/report.pdf", 0x1ED));

        Assert.Equal(StorageErrorCode.ReadOnlyVolume, ex.ErrorCode);
        Assert.Empty(session.ChmodCalls);
        Assert.Empty(session.GuardedSetAttrCalls);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0x1000)]
    public async Task SetPosixModeAsync_RejectsOutOfRangeMode(int invalidMode)
    {
        var session = new InMemoryNfsSession();
        session.Attributes["file.txt"] = CreateAttr(NfsType.Reg, 10, 0x1A4, 1000, 1000, 602);

        var provider = await MountProviderAsync(session, readOnly: false);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            provider.SetPosixModeAsync("/file.txt", invalidMode));

        Assert.Equal(StorageErrorCode.InvalidPath, ex.ErrorCode);
        Assert.Empty(session.ChmodCalls);
    }

    [Fact]
    public async Task BridgeDispatcher_RoutesNfsBrowseSymlinkAndPosixRpc()
    {
        var session = new InMemoryNfsSession();
        session.Directories["."] =
        [
            new NfsEntryPlus("readme.md", 701, CreateAttr(NfsType.Reg, 128, 0x1A4, 1000, 1000, 701), null),
            new NfsEntryPlus("doc-link", 702, CreateAttr(NfsType.Lnk, 9, 0x1FF, 1000, 1000, 702), null),
        ];
        session.Attributes["readme.md"] = CreateAttr(NfsType.Reg, 128, 0x1A4, 1000, 1000, 701);
        session.Attributes["doc-link"] = CreateAttr(NfsType.Lnk, 9, 0x1FF, 1000, 1000, 702);
        session.Symlinks["doc-link"] = "readme.md";

        var factory = new SingleSessionFactory(session);
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, factory);
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);

        // Verify capabilities in system.ping
        var pingJson = await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":"p1","method":"system.ping"}""");
        using (var doc = JsonDocument.Parse(pingJson))
        {
            var caps = doc.RootElement.GetProperty("result").GetProperty("capabilities")
                .EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("storage.nfs.browse", caps);
            Assert.Contains("storage.nfs.posix", caps);
        }

        // Mount writable NFS volume
        var mounted = await manager.MountAsync(new NfsMountRequest
        {
            DisplayName = "Dev NFS",
            Config = new NfsMountConfigDto
            {
                Host = "192.168.10.88",
                ExportPath = "/srv/dev",
                Uid = 1000,
                Gid = 1000,
                ReadOnly = false,
            },
        });

        // 1. storage.listDirectory
        var listJson = await dispatcher.DispatchJsonAsync(
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "l1",
                method = "storage.listDirectory",
                @params = new { volumeId = mounted.Id, path = "/" },
            }));
        using (var doc = JsonDocument.Parse(listJson))
        {
            var entries = doc.RootElement.GetProperty("result").GetProperty("entries");
            Assert.Equal(2, entries.GetArrayLength());
            Assert.Equal("readme.md", entries[0].GetProperty("name").GetString());
            Assert.Equal(0x1A4, entries[0].GetProperty("posixMode").GetInt32());
            Assert.Equal("readme.md", entries[1].GetProperty("symlinkTarget").GetString());
        }

        // 2. nfs.resolveSymlink
        var resolveJson = await dispatcher.DispatchJsonAsync(
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "s1",
                method = "nfs.resolveSymlink",
                @params = new { volumeId = mounted.Id, path = "/doc-link" },
            }));
        using (var doc = JsonDocument.Parse(resolveJson))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal("/readme.md", result.GetProperty("targetPath").GetString());
            Assert.Equal("readme.md", result.GetProperty("targetNode").GetProperty("name").GetString());
        }

        // 3. nfs.setPosixMode (unguarded)
        var chmodJson = await dispatcher.DispatchJsonAsync(
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "c1",
                method = "nfs.setPosixMode",
                @params = new { volumeId = mounted.Id, path = "/readme.md", posixMode = 0x1ED },
            }));
        using (var doc = JsonDocument.Parse(chmodJson))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(0x1ED, result.GetProperty("posixMode").GetInt32());
        }

        // 4. nfs.setPosixMode (guarded)
        var guardedJson = await dispatcher.DispatchJsonAsync(
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "c2",
                method = "nfs.setPosixMode",
                @params = new
                {
                    volumeId = mounted.Id,
                    path = "/readme.md",
                    posixMode = 0x180,
                    guardCtimeSeconds = 1_760_000_300u,
                    guardCtimeNanoseconds = 100u,
                },
            }));
        using (var doc = JsonDocument.Parse(guardedJson))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(0x180, result.GetProperty("posixMode").GetInt32());
        }
    }

    private static async Task<NfsStorageProvider> MountProviderAsync(
        InMemoryNfsSession session,
        bool readOnly,
        string exportPath = "/srv/datasets")
    {
        var config = new NfsMountConfigDto
        {
            Host = "192.168.10.88",
            Port = 2049,
            PortmapPort = 111,
            ExportPath = exportPath,
            Protocol = "NFSv3 (TCP)",
            Uid = 1000,
            Gid = 1000,
            ReadOnly = readOnly,
        };
        await session.ConnectAsync(config.Host);
        await session.MountDeviceAsync(config.ExportPath);
        return new NfsStorageProvider("vol-nfs-test", "Test NFS", config, session);
    }

    private static NfsFattr CreateAttr(
        NfsType type,
        long size,
        uint mode,
        uint uid,
        uint gid,
        ulong fileId,
        NfsTimestamp? atime = null,
        NfsTimestamp? mtime = null,
        NfsTimestamp? ctime = null)
    {
        var effectiveMtime = mtime ?? new NfsTimestamp(1_760_000_000, 0);
        var effectiveAtime = atime ?? effectiveMtime;
        var effectiveCtime = ctime ?? effectiveMtime;
        return new NfsFattr(type, size, effectiveMtime.ToDateTimeUtc())
        {
            Mode = mode,
            Uid = uid,
            Gid = gid,
            FileId = fileId,
            Atime = effectiveAtime.ToDateTimeUtc(),
            Ctime = effectiveCtime.ToDateTimeUtc(),
            AtimeTimestamp = effectiveAtime,
            MtimeTimestamp = effectiveMtime,
            CtimeTimestamp = effectiveCtime,
        };
    }

    private sealed class SingleSessionFactory(INfsClientSession session) : INfsClientFactory
    {
        public INfsClientSession CreateSession(NfsMountConfigDto config) => session;
    }

    private sealed class InMemoryNfsSession : INfsClientSession
    {
        public bool IsConnected { get; private set; }
        public bool IsMounted { get; private set; }

        public Dictionary<string, IReadOnlyList<NfsEntryPlus>> Directories { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<NfsEntry>> BasicDirectories { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, NfsFattr> Attributes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Symlinks { get; } = new(StringComparer.Ordinal);
        public List<(string Path, uint Mode)> ChmodCalls { get; } = [];
        public List<(string Path, NfsSetAttributes Attributes, NfsTimestamp GuardCtime)> GuardedSetAttrCalls { get; } = [];
        public Exception? ReadDirPlusException { get; init; }

        public Task ConnectAsync(string server, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NfsExport>>(Array.Empty<NfsExport>());

        public Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default)
        {
            IsMounted = true;
            return Task.CompletedTask;
        }

        public Task UnMountDeviceAsync(CancellationToken cancellationToken = default)
        {
            IsMounted = false;
            return Task.CompletedTask;
        }

        public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default) =>
            Task.FromResult(new NfsFileSystemStat(1024, 512, 512, 100, 50, 50, TimeSpan.FromSeconds(10)));

        public Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadDirPlusException is not null)
            {
                throw ReadDirPlusException;
            }

            if (Directories.TryGetValue(path, out var entries))
            {
                return Task.FromResult(entries);
            }

            throw new NfsException($"Directory '{path}' not found.", NfsV3Status.NoEnt);
        }

        public Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BasicDirectories.TryGetValue(path, out var entries))
            {
                return Task.FromResult(entries);
            }

            throw new NfsException($"Directory '{path}' not found.", NfsV3Status.NoEnt);
        }

        public Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Attributes.TryGetValue(path, out var attr))
            {
                return Task.FromResult(attr);
            }

            throw new NfsException($"Path '{path}' not found.", NfsV3Status.NoEnt);
        }

        public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Symlinks.TryGetValue(path, out var target))
            {
                return Task.FromResult(target);
            }

            throw new NfsException($"Path '{path}' is not a symlink.", NfsV3Status.Inval);
        }

        public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ChmodCalls.Add((path, mode));
            if (Attributes.TryGetValue(path, out var existing))
            {
                Attributes[path] = existing with { Mode = mode };
            }

            return Task.CompletedTask;
        }

        public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attributes.Mode.HasValue && Attributes.TryGetValue(path, out var existing))
            {
                Attributes[path] = existing with { Mode = attributes.Mode.Value };
            }

            return Task.CompletedTask;
        }

        public Task SetAttributesGuardedAsync(
            string path,
            NfsSetAttributes attributes,
            NfsTimestamp guardCtime,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GuardedSetAttrCalls.Add((path, attributes, guardCtime));
            if (attributes.Mode.HasValue && Attributes.TryGetValue(path, out var existing))
            {
                Attributes[path] = existing with { Mode = attributes.Mode.Value };
            }

            return Task.CompletedTask;
        }

        public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attr = CreateAttr(NfsType.Dir, 4096, 0x1ED, 1000, 1000, 900);
            Attributes[path] = attr;
            return Task.FromResult(new NfsLookup([1, 2, 3, 4], attr));
        }

        public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attr = CreateAttr(NfsType.Reg, 0, 0x1A4, 1000, 1000, 901);
            Attributes[path] = attr;
            return Task.FromResult(new NfsLookup([1, 2, 3, 5], attr));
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
            var attr = Attributes.TryGetValue(path, out var existing)
                ? existing
                : CreateAttr(NfsType.Reg, 0, 0x1A4, 1000, 1000, 902);
            return Task.FromResult(new NfsLookup([1, 2, 3, 6], attr));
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
            IsMounted = false;
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
