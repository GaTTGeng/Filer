using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;

namespace Filer.Host.Transfer;

/// <summary>
/// Unified asynchronous cross-storage transfer engine supporting single files and recursive directory
/// trees across Local ↔ Local, Local ↔ NFS, and NFS ↔ NFS with bounded memory usage, real-time
/// progress/throughput reporting, cancellation with temp-file cleanup, retry, and conflict resolution.
/// </summary>
public sealed class TransferManager : IDisposable
{
    public const int DefaultMaxConcurrency = 2;
    public const int DefaultStreamBufferSize = 128 * 1024;
    public static readonly TimeSpan DefaultProgressInterval = TimeSpan.FromMilliseconds(100);
    private const int MaxDirectoryDepth = 128;

    private readonly StorageRegistry _storageRegistry;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly SemaphoreSlim _destinationReservationGate = new(1, 1);
    private readonly HashSet<string> _reservedDestinations = new(StringComparer.Ordinal);
    private readonly TimeSpan _progressInterval;
    private readonly int _streamBufferSize;
    private readonly ConcurrentDictionary<string, ManagedTransferTask> _tasks = new(StringComparer.Ordinal);
    private readonly object _restartGate = new();
    private bool _restarting;
    private long _sequence;
    private bool _disposed;

    public event EventHandler<TransferTaskDto>? TaskUpdated;

    public TransferManager(
        StorageRegistry storageRegistry,
        int maxConcurrency = DefaultMaxConcurrency,
        TimeSpan? progressInterval = null,
        int streamBufferSize = DefaultStreamBufferSize)
    {
        _storageRegistry = storageRegistry ?? throw new ArgumentNullException(nameof(storageRegistry));
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
        _progressInterval = progressInterval ?? DefaultProgressInterval;
        _streamBufferSize = Math.Clamp(streamBufferSize, 4 * 1024, 1024 * 1024);
    }

    public async Task<TransferTaskDto> EnqueueAsync(
        TransferEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Source is null || request.Destination is null)
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                "传输任务必须同时提供源路径（source）与目标路径（destination）。");
        }

        var sourceProvider = _storageRegistry.GetProvider(request.Source.VolumeId);
        var destProvider = _storageRegistry.GetProvider(request.Destination.VolumeId);

        var sourceAddress = NormalizeForProvider(sourceProvider, request.Source);
        var destAddress = NormalizeForProvider(destProvider, request.Destination);

        if (IsRoot(sourceProvider, sourceAddress.Path) || IsRoot(destProvider, destAddress.Path))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "无法对存储卷根目录执行传输操作。",
                sourceAddress.VolumeId,
                sourceAddress.Path);
        }

        EnsureWritable(destProvider, destAddress.Path);
        ValidateDestinationPathSegments(destProvider, destAddress.Path);
        if (request.Operation == TransferOperationKind.Move)
        {
            EnsureMovable(sourceProvider, sourceAddress.Path);
        }

        var sourceNode = await _storageRegistry.GetNodeAsync(sourceAddress, cancellationToken).ConfigureAwait(false);
        ValidateHierarchy(sourceProvider, destProvider, sourceAddress.Path, destAddress.Path, sourceNode.Kind == FileKind.Folder, request.Operation);

        var isSameVolumeMove = request.Operation == TransferOperationKind.Move &&
            string.Equals(sourceProvider.VolumeId, destProvider.VolumeId, StringComparison.Ordinal);
        if (!isSameVolumeMove && IsSymlinkOrJunction(sourceNode))
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"跨卷传输暂不支持直接复制或移动符号链接/联接点 '{sourceNode.Name}'。",
                sourceAddress.VolumeId,
                sourceAddress.Path);
        }

        // Pre-flight conflict check when ConflictResolution.Fail is requested so the UI can immediately
        // prompt the user with ConflictDialog before queuing a task that would immediately fail.
        if (request.ConflictResolution == ConflictResolution.Fail)
        {
            var destKey = MakeDestinationReservationKey(destProvider, destAddress.Path);
            var existingDest = await TryGetNodeAsync(destProvider, destAddress.Path, cancellationToken).ConfigureAwait(false);
            if (existingDest is not null || IsDestinationReserved(destKey))
            {
                throw new StorageException(
                    StorageErrorCode.AlreadyExists,
                    $"目标位置已存在同名项目 '{GetFileName(destProvider, destAddress.Path)}'。",
                    destAddress.VolumeId,
                    destAddress.Path);
            }
        }

        var sourceLabel = string.IsNullOrWhiteSpace(request.SourceLabel)
            ? await ResolveVolumeLabelAsync(sourceProvider, cancellationToken).ConfigureAwait(false)
            : request.SourceLabel.Trim();
        var targetLabel = string.IsNullOrWhiteSpace(request.TargetLabel)
            ? await ResolveVolumeLabelAsync(destProvider, cancellationToken).ConfigureAwait(false)
            : request.TargetLabel.Trim();

        var title = string.IsNullOrWhiteSpace(request.Title)
            ? sourceNode.Name
            : request.Title.Trim();

        var protocolHint = BuildProtocolHint(sourceProvider, destProvider, request.Operation);
        var id = $"tx-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Interlocked.Increment(ref _sequence)}";

        var managed = new ManagedTransferTask(
            id: id,
            title: title,
            sourceLabel: sourceLabel,
            targetLabel: targetLabel,
            source: sourceAddress,
            originalDestination: destAddress,
            operation: request.Operation,
            conflictResolution: request.ConflictResolution,
            protocolHint: protocolHint,
            initialTotalBytes: sourceNode.Kind == FileKind.Folder ? 0 : Math.Max(0, sourceNode.SizeBytes));

        lock (_restartGate)
        {
            if (_restarting)
            {
                managed.Dispose();
                throw new StorageException(StorageErrorCode.InvalidOperation, "正在重启更新，暂时不能添加传输任务。");
            }
            _tasks[id] = managed;
        }
        var initialDto = managed.CreateSnapshot();
        EmitTaskUpdated(initialDto);
        StartExecution(managed, attemptGeneration: 1);
        return initialDto;
    }

    public IReadOnlyList<TransferTaskDto> ListTasks()
    {
        return _tasks.Values
            .Select(t => t.CreateSnapshot())
            .OrderByDescending(t => t.CreatedAtUtc)
            .ThenByDescending(t => t.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public TransferTaskDto GetTask(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        if (!_tasks.TryGetValue(taskId.Trim(), out var managed))
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"未找到传输任务 '{taskId}'。");
        }

        return managed.CreateSnapshot();
    }

    public TransferTaskDto Cancel(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        if (!_tasks.TryGetValue(taskId.Trim(), out var managed))
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"未找到传输任务 '{taskId}'。");
        }

        var (snapshot, shouldEmit) = managed.RequestCancel();
        if (shouldEmit)
        {
            EmitTaskUpdated(snapshot);
        }

        return snapshot;
    }

    public Task<TransferTaskDto> RetryAsync(
        string taskId,
        ConflictResolution? overrideConflictResolution = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_tasks.TryGetValue(taskId.Trim(), out var managed))
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"未找到传输任务 '{taskId}'。");
        }

        TransferTaskDto snapshot;
        int nextGeneration;
        lock (_restartGate)
        {
            if (_restarting)
            {
                throw new StorageException(StorageErrorCode.InvalidOperation, "正在重启更新，暂时不能重试传输。");
            }
            (snapshot, nextGeneration) = managed.PrepareRetry(overrideConflictResolution);
        }
        EmitTaskUpdated(snapshot);
        StartExecution(managed, nextGeneration);
        return Task.FromResult(snapshot);
    }

    // Exclude both a new enqueue and a retry between the final idle check and shutdown.
    internal bool TryBeginUpdate()
    {
        lock (_restartGate)
        {
            if (_restarting || _tasks.Values.Any(t => t.GetStatus() is TransferTaskStatus.Pending or TransferTaskStatus.Running))
            {
                return false;
            }
            _restarting = true;
            return true;
        }
    }

    internal void AbortUpdate()
    {
        lock (_restartGate)
        {
            _restarting = false;
        }
    }

    public int ClearCompleted(bool includeFailedAndCancelled = false)
    {
        var removed = 0;
        foreach (var kvp in _tasks)
        {
            var status = kvp.Value.GetStatus();
            var isRemovable = status == TransferTaskStatus.Completed ||
                (includeFailedAndCancelled && status is TransferTaskStatus.Failed or TransferTaskStatus.Cancelled);

            if (isRemovable && _tasks.TryRemove(kvp.Key, out var task))
            {
                task.Dispose();
                removed++;
            }
        }

        return removed;
    }

    private void StartExecution(ManagedTransferTask task, int attemptGeneration)
    {
        _ = Task.Run(() => ExecuteTaskAsync(task, attemptGeneration), CancellationToken.None);
    }

    private async Task ExecuteTaskAsync(ManagedTransferTask task, int attemptGeneration)
    {
        var acquired = false;
        CancellationToken ct = default;
        try
        {
            ct = task.GetToken(attemptGeneration);
            await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            ct.ThrowIfCancellationRequested();

            var running = task.MarkRunning(attemptGeneration);
            if (running is null)
            {
                return;
            }

            EmitTaskUpdated(running);
            await RunTransferCoreAsync(task, ct).ConfigureAwait(false);

            var completed = task.MarkCompleted(attemptGeneration);
            if (completed is not null)
            {
                EmitTaskUpdated(completed);
            }
        }
        catch (OperationCanceledException) when (!acquired || ct.IsCancellationRequested || _disposed)
        {
            var cancelled = task.MarkCancelled(attemptGeneration);
            if (cancelled is not null)
            {
                EmitTaskUpdated(cancelled);
            }
        }
        catch (ObjectDisposedException) when (!acquired || _disposed)
        {
            var cancelled = task.MarkCancelled(attemptGeneration);
            if (cancelled is not null)
            {
                EmitTaskUpdated(cancelled);
            }
        }
        catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.Cancelled && (ct.IsCancellationRequested || _disposed))
        {
            var cancelled = task.MarkCancelled(attemptGeneration);
            if (cancelled is not null)
            {
                EmitTaskUpdated(cancelled);
            }
        }
        catch (StorageException ex)
        {
            var failed = task.MarkFailed(attemptGeneration, ex.ToErrorPayload());
            if (failed is not null)
            {
                EmitTaskUpdated(failed);
            }
        }
        catch (Exception ex)
        {
            var storageEx = StorageErrorMapper.FromException(ex, task.Source.VolumeId, task.Source.Path);
            var failed = task.MarkFailed(attemptGeneration, storageEx.ToErrorPayload());
            if (failed is not null)
            {
                EmitTaskUpdated(failed);
            }
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _concurrencyGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Manager was disposed while task was shutting down.
                }
            }
        }
    }

    private async Task RunTransferCoreAsync(ManagedTransferTask task, CancellationToken ct)
    {
        var sourceProvider = _storageRegistry.GetProvider(task.Source.VolumeId);
        var destProvider = _storageRegistry.GetProvider(task.OriginalDestination.VolumeId);
        var sourcePath = task.Source.Path;
        var requestedDestPath = task.OriginalDestination.Path;
        var conflictResolution = task.GetConflictResolution();

        EnsureWritable(destProvider, requestedDestPath);
        if (task.Operation == TransferOperationKind.Move)
        {
            EnsureMovable(sourceProvider, sourcePath);
        }

        var sourceNode = await sourceProvider.GetNodeAsync(sourcePath, ct).ConfigureAwait(false);
        var sourceIsDir = sourceNode.Kind == FileKind.Folder;
        ValidateHierarchy(sourceProvider, destProvider, sourcePath, requestedDestPath, sourceIsDir, task.Operation);

        // Fast-path: same-volume Move uses native metadata rename (File.Move/Directory.Move or NFSv3 RENAME).
        if (task.Operation == TransferOperationKind.Move &&
            string.Equals(sourceProvider.VolumeId, destProvider.VolumeId, StringComparison.Ordinal))
        {
            var totalBytes = sourceIsDir ? 0 : Math.Max(0, sourceNode.SizeBytes);
            EmitTaskUpdated(task.UpdatePlan(totalBytes, totalItems: 1, currentItemName: sourceNode.Name));

            var movedNode = await sourceProvider.MoveAsync(
                sourcePath,
                requestedDestPath,
                conflictResolution,
                ct).ConfigureAwait(false);

            var movedDest = NormalizeForProvider(destProvider, new StorageAddress
            {
                VolumeId = destProvider.VolumeId,
                Path = movedNode.Path,
            });
            task.UpdateTarget(movedDest);
            task.RecordItemCompleted();
            if (totalBytes > 0)
            {
                task.AddTransferredBytes(totalBytes, _progressInterval, out _);
            }
            return;
        }

        if (IsSymlinkOrJunction(sourceNode))
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"跨卷传输暂不支持直接复制或移动符号链接/联接点 '{sourceNode.Name}'。",
                sourceProvider.VolumeId,
                sourcePath);
        }

        // Resolve and atomically reserve top-level destination before scanning/copying so concurrent tasks
        // targeting the same path strictly enforce Fail / KeepBoth / Skip / Overwrite semantics.
        var resolution = await ResolveAndReserveTopLevelDestinationAsync(
            task,
            sourceProvider,
            destProvider,
            sourcePath,
            requestedDestPath,
            sourceIsDir,
            conflictResolution,
            ct).ConfigureAwait(false);

        try
        {
            if (resolution.Skipped)
            {
                EmitTaskUpdated(task.UpdatePlan(0, totalItems: 0, currentItemName: sourceNode.Name));
                return;
            }

            var finalDestPath = resolution.FinalDestPath;
            var destAlreadyExistsAsDir = resolution.DestAlreadyExistsAsDir;
            var reusingPartialRetryDir = resolution.ReusingPartialRetryDir;

            if (!string.Equals(finalDestPath, requestedDestPath, StringComparison.Ordinal))
            {
                task.UpdateTarget(NormalizeForProvider(destProvider, new StorageAddress
                {
                    VolumeId = destProvider.VolumeId,
                    Path = finalDestPath,
                }));
            }

            // Build transfer plan (single file or recursive directory tree) to know exact totalBytes and totalItems.
            var plan = await BuildTransferPlanAsync(
                sourceProvider,
                destProvider,
                sourceNode,
                sourcePath,
                finalDestPath,
                ct).ConfigureAwait(false);

            EmitTaskUpdated(task.UpdatePlan(plan.TotalBytes, plan.Files.Count + (plan.Files.Count == 0 ? plan.Directories.Count : 0), sourceNode.Name));

            // Create planned directories on destination. If a POSIX directory has restrictive permissions
            // (missing owner rwx 0700, e.g. 0555), create it with temporary owner write/search access and
            // apply the final restrictive mode in reverse order after all children have been copied.
            var deferredPosixDirModes = new List<(string DestPath, int Mode)>();
            foreach (var dir in plan.Directories)
            {
                ct.ThrowIfCancellationRequested();
                int? creationMode = dir.PosixMode;
                if (destProvider.Capabilities.SupportsPosixMode &&
                    dir.PosixMode is int targetMode &&
                    (targetMode & 0x1C0) != 0x1C0)
                {
                    creationMode = targetMode | 0x1C0;
                    deferredPosixDirModes.Add((dir.DestPath, targetMode));
                }

                var created = await EnsureDirectoryCreatedAsync(destProvider, dir.DestPath, creationMode, ct).ConfigureAwait(false);
                if (created && string.Equals(dir.DestPath, finalDestPath, StringComparison.Ordinal))
                {
                    task.RecordCreatedDirectory(MakeDestinationReservationKey(destProvider, finalDestPath));
                }
            }

            // Preserve source tree if planning skipped any symlinks/junctions or if any child was skipped.
            var hadSkippedChild = plan.HasSkippedEntries;
            var copiedSourceFiles = new List<CopiedSourceFingerprint>(plan.Files.Count);

            // Stream each file with bounded memory and real-time progress reporting.
            foreach (var file in plan.Files)
            {
                ct.ThrowIfCancellationRequested();
                var itemName = GetFileName(sourceProvider, file.SourcePath);
                task.SetCurrentItem(itemName);

                var targetFilePath = file.DestPath;
                var verifyPreviousCopy = false;
                if (destAlreadyExistsAsDir)
                {
                    var existingChild = await TryGetNodeAsync(destProvider, targetFilePath, ct).ConfigureAwait(false);
                    if (existingChild is not null)
                    {
                        switch (conflictResolution)
                        {
                            case ConflictResolution.Fail when reusingPartialRetryDir &&
                                existingChild.Kind != FileKind.Folder && !IsSymlinkOrJunction(existingChild) &&
                                task.HasCommittedFile(targetFilePath):
                                // Reusing the directory does not grant permission to replace its contents.
                                verifyPreviousCopy = true;
                                break;

                            case ConflictResolution.Fail:
                                throw new StorageException(
                                    StorageErrorCode.AlreadyExists,
                                    $"目标文件 '{targetFilePath}' 已存在。",
                                    destProvider.VolumeId,
                                    targetFilePath);

                            case ConflictResolution.Skip:
                                hadSkippedChild = true;
                                task.RecordItemCompleted();
                                continue;

                            case ConflictResolution.KeepBoth:
                                targetFilePath = await GenerateUniqueSiblingPathAsync(
                                    destProvider,
                                    targetFilePath,
                                    isDirectory: false,
                                    checkReservations: false,
                                    ct).ConfigureAwait(false);
                                break;

                            case ConflictResolution.Overwrite:
                                if (existingChild.Kind == FileKind.Folder)
                                {
                                    throw new StorageException(
                                        StorageErrorCode.IsADirectory,
                                        $"无法用文件覆盖现有文件夹 '{itemName}'。",
                                        destProvider.VolumeId,
                                        targetFilePath);
                                }
                                break;
                        }
                    }
                }

                CopiedSourceFingerprint? sourceFingerprint = null;
                if (task.Operation == TransferOperationKind.Move)
                {
                    var preCopyNode = await sourceProvider.GetNodeAsync(file.SourcePath, ct).ConfigureAwait(false);
                    sourceFingerprint = new CopiedSourceFingerprint(
                        file.SourcePath,
                        preCopyNode.SizeBytes,
                        preCopyNode.ModifiedAt,
                        preCopyNode.ChangedAt,
                        preCopyNode.Inode,
                        preCopyNode.Etag);
                }

                var expectedLength = sourceFingerprint?.SizeBytes ?? file.SizeBytes;
                if (verifyPreviousCopy)
                {
                    if (!await MatchesPreviousCopyAsync(sourceProvider, file.SourcePath, destProvider, targetFilePath,
                        expectedLength, ct).ConfigureAwait(false))
                    {
                        throw new StorageException(
                            StorageErrorCode.AlreadyExists,
                            $"重试时发现目标文件 '{targetFilePath}' 与源文件内容不同，已保留两份文件。",
                            destProvider.VolumeId,
                            targetFilePath);
                    }

                    task.AddTransferredBytes(expectedLength, _progressInterval, out _);
                }
                else
                {
                    await StreamSingleFileAsync(
                        sourceProvider,
                        destProvider,
                        file.SourcePath,
                        targetFilePath,
                        expectedLength,
                        file.PosixMode,
                        conflictResolution == ConflictResolution.Overwrite,
                        delta =>
                        {
                            if (task.AddTransferredBytes(delta, _progressInterval, out var snapshot) && snapshot is not null)
                            {
                                EmitTaskUpdated(snapshot);
                            }
                        },
                        ct).ConfigureAwait(false);
                }

                if (sourceFingerprint is not null)
                {
                    copiedSourceFiles.Add(sourceFingerprint);
                }

                task.RecordItemCompleted(sourceIsDir ? targetFilePath : null);
            }

            // Apply deferred restrictive POSIX directory permissions deepest-first so parent directories
            // remain writable while tightening child directory permissions.
            if (deferredPosixDirModes.Count > 0 && destProvider is NfsStorageProvider nfsDest)
            {
                for (var i = deferredPosixDirModes.Count - 1; i >= 0; i--)
                {
                    ct.ThrowIfCancellationRequested();
                    var (dirDestPath, finalMode) = deferredPosixDirModes[i];
                    await nfsDest.SetPosixModeAsync(dirDestPath, finalMode, guardCtime: null, ct).ConfigureAwait(false);
                }
            }

            // Cross-volume Move: verify each copied source file is unchanged before deleting it, and remove
            // source directories non-recursively (deepest-first), so modified sources, skipped links, or
            // files added after planning are never silently lost.
            if (task.Operation == TransferOperationKind.Move)
            {
                var modifiedSourcePaths = new List<string>();
                if (!sourceIsDir)
                {
                    if (!hadSkippedChild && copiedSourceFiles.Count == 1)
                    {
                        ct.ThrowIfCancellationRequested();
                        var deleted = await DeleteSourceFileIfUnchangedAsync(sourceProvider, copiedSourceFiles[0], ct)
                            .ConfigureAwait(false);
                        if (!deleted)
                        {
                            modifiedSourcePaths.Add(copiedSourceFiles[0].SourcePath);
                        }
                    }
                }
                else
                {
                    foreach (var copiedFile in copiedSourceFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        var deleted = await DeleteSourceFileIfUnchangedAsync(sourceProvider, copiedFile, ct)
                            .ConfigureAwait(false);
                        if (!deleted)
                        {
                            modifiedSourcePaths.Add(copiedFile.SourcePath);
                        }
                    }

                    // Remove directories deepest-first non-recursively; retain any directory that still
                    // contains modified sources, skipped links, skipped files, or newly created files.
                    for (var i = plan.Directories.Count - 1; i >= 0; i--)
                    {
                        ct.ThrowIfCancellationRequested();
                        var srcDirPath = plan.Directories[i].SourcePath;
                        try
                        {
                            await sourceProvider.DeleteAsync(
                                srcDirPath,
                                new DeleteOptions { Recursive = false, UseRecycleBin = false },
                                ct).ConfigureAwait(false);
                        }
                        catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.DirectoryNotEmpty)
                        {
                            // Expected when directory still contains modified sources, skipped links, or new files.
                        }
                    }
                }

                if (modifiedSourcePaths.Count > 0)
                {
                    throw new StorageException(
                        StorageErrorCode.InvalidOperation,
                        $"跨卷移动期间源文件 '{modifiedSourcePaths[0]}' 已被外部修改或替换，已保留该源文件以防数据丢失。",
                        sourceProvider.VolumeId,
                        modifiedSourcePaths[0]);
                }
            }
        }
        finally
        {
            if (resolution.ReservationKey is not null)
            {
                ReleaseDestinationReservation(resolution.ReservationKey);
            }
        }
    }

    // WebDAV can report zero for an unknown size; local and NFS sizes include empty files.
    private static bool MatchesTransferLength(IStorageProvider source, long expected, long actual) =>
        expected == actual || (expected == 0 && source is not LocalStorageProvider and not NfsStorageProvider);

    private static async Task<bool> MatchesPreviousCopyAsync(
        IStorageProvider sourceProvider, string sourcePath,
        IStorageProvider destProvider, string destPath,
        long expectedLength, CancellationToken ct)
    {
        // Only retries read the destination. Equal sizes and timestamps alone cannot prove that
        // a file is unchanged, especially when a move will delete the source afterwards.
        await using var source = await sourceProvider.OpenReadAsync(sourcePath, ct).ConfigureAwait(false);
        await using var destination = await destProvider.OpenReadAsync(destPath, ct).ConfigureAwait(false);
        const int chunkSize = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize * 2);
        try
        {
            long compared = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var count = await source.ReadAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false);
                var requested = Math.Max(count, 1); // At source EOF, check for a trailing destination byte.
                var other = await destination.ReadAtLeastAsync(buffer.AsMemory(chunkSize, requested),
                    requested, throwOnEndOfStream: false, cancellationToken: ct).ConfigureAwait(false);
                if (count != other || !buffer.AsSpan(0, count).SequenceEqual(buffer.AsSpan(chunkSize, other)))
                    return false;
                if (count == 0)
                    return MatchesTransferLength(sourceProvider, expectedLength, compared);
                compared += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<bool> DeleteSourceFileIfUnchangedAsync(
        IStorageProvider sourceProvider,
        CopiedSourceFingerprint expected,
        CancellationToken ct)
    {
        var current = await TryGetNodeAsync(sourceProvider, expected.SourcePath, ct).ConfigureAwait(false);
        if (current is null)
        {
            return true;
        }

        if (current.Kind == FileKind.Folder ||
            IsSymlinkOrJunction(current) ||
            current.SizeBytes != expected.SizeBytes ||
            current.ModifiedAt != expected.ModifiedAt ||
            (expected.ChangedAt.HasValue && current.ChangedAt != expected.ChangedAt) ||
            (expected.Inode.HasValue && current.Inode != expected.Inode) ||
            (!string.IsNullOrEmpty(expected.Etag) && !string.Equals(current.Etag, expected.Etag, StringComparison.Ordinal)))
        {
            return false;
        }

        await sourceProvider.DeleteAsync(
            expected.SourcePath,
            new DeleteOptions { Recursive = false, UseRecycleBin = false },
            ct).ConfigureAwait(false);
        return true;
    }

    private async Task StreamSingleFileAsync(
        IStorageProvider sourceProvider,
        IStorageProvider destProvider,
        string sourcePath,
        string destPath,
        long expectedLength,
        int? posixMode,
        bool allowOverwrite,
        Action<long> onProgress,
        CancellationToken ct)
    {
        // Case 1: Destination is Local -> stage into a sibling temp file and atomically replace target on commit.
        // On cancellation or failure, delete the temp file so existing destination files are never corrupted.
        if (destProvider is LocalStorageProvider localDest)
        {
            var destIoPath = WindowsLongPath.ToIoPath(localDest.ToNativePath(destPath));
            var parentDir = Path.GetDirectoryName(destIoPath);
            if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var tempFileName = $".filer-part-{Guid.NewGuid():N}";
            var tempIoPath = string.IsNullOrEmpty(parentDir)
                ? tempFileName
                : Path.Combine(parentDir, tempFileName);

            DateTime? preservedLastWriteUtc = null;
            UnixFileMode? preservedUnixMode = null;
            if (sourceProvider is LocalStorageProvider localSrc)
            {
                var srcIoPath = WindowsLongPath.ToIoPath(localSrc.ToNativePath(sourcePath));
                try
                {
                    preservedLastWriteUtc = File.GetLastWriteTimeUtc(srcIoPath);
                    if (!OperatingSystem.IsWindows())
                    {
                        preservedUnixMode = File.GetUnixFileMode(srcIoPath);
                    }
                }
                catch
                {
                    // Best-effort metadata capture; streaming will still surface missing/unreadable source files.
                }
            }
            else if (!OperatingSystem.IsWindows() && posixMode is int remotePosixMode)
            {
                preservedUnixMode = (UnixFileMode)(remotePosixMode & 0x0FFF);
            }

            var committed = false;
            try
            {
                await using (var tempFileStream = new FileStream(
                    tempIoPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 64 * 1024,
                    useAsync: true))
                await using (var progressDest = new ProgressTrackingStream(tempFileStream, trackReads: false, onProgress, leaveOpen: true))
                {
                    if (sourceProvider is IStreamForwardStorageProvider streamForwarder)
                    {
                        // NFS -> Local: stream via NfsClient.ReadAsync directly into local temp file.
                        await streamForwarder.CopyToStreamAsync(sourcePath, progressDest, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Local -> Local (copy or cross-volume move): bounded-buffer streaming copy.
                        await using var sourceStream = await sourceProvider.OpenReadAsync(sourcePath, ct).ConfigureAwait(false);
                        await CopyStreamBoundedAsync(sourceStream, progressDest, _streamBufferSize, ct).ConfigureAwait(false);
                    }

                    await tempFileStream.FlushAsync(ct).ConfigureAwait(false);
                    if (!MatchesTransferLength(sourceProvider, expectedLength, tempFileStream.Length))
                    {
                        throw new StorageException(
                            StorageErrorCode.IoError,
                            $"传输长度不匹配（预期 {expectedLength} 字节，实际 {tempFileStream.Length} 字节），未替换目标文件。",
                            sourceProvider.VolumeId,
                            sourcePath);
                    }
                }

                ct.ThrowIfCancellationRequested();

                // Restore source modification time and Unix permissions on the staged file before atomic commit.
                if (preservedUnixMode.HasValue && !OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(tempIoPath, preservedUnixMode.Value);
                    }
                    catch
                    {
                        // Best-effort permission restoration.
                    }
                }

                if (preservedLastWriteUtc.HasValue)
                {
                    try
                    {
                        File.SetLastWriteTimeUtc(tempIoPath, preservedLastWriteUtc.Value);
                    }
                    catch
                    {
                        // Best-effort timestamp restoration.
                    }
                }

                try
                {
                    if (allowOverwrite && File.Exists(destIoPath))
                    {
                        WindowsShellFileOperations.ClearReadOnlyAttribute(destIoPath);
                    }

                    File.Move(tempIoPath, destIoPath, overwrite: allowOverwrite);
                }
                catch (IOException ex) when (!allowOverwrite && File.Exists(destIoPath))
                {
                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标文件 '{destPath}' 已存在。",
                        destProvider.VolumeId,
                        destPath,
                        innerException: ex);
                }
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    TryDeleteLocalTempFile(tempIoPath);
                }
            }

            return;
        }

        // Case 2: Destination supports IStreamSinkStorageProvider (e.g., NfsStorageProvider via WriteSafelyAsync + COMMIT).
        if (destProvider is IStreamSinkStorageProvider streamSink)
        {
            await using var sourceStream = await sourceProvider.OpenReadAsync(sourcePath, ct).ConfigureAwait(false);
            await using var progressSource = new ProgressTrackingStream(sourceStream, trackReads: true, onProgress, leaveOpen: true);

            var writeOptions = new WriteFileOptions
            {
                Overwrite = allowOverwrite,
                ExpectedLength = expectedLength,
                PosixMode = destProvider.Capabilities.SupportsPosixMode ? posixMode : null,
            };

            await streamSink.WriteFromStreamAsync(destPath, progressSource, writeOptions, ct).ConfigureAwait(false);
            return;
        }

        // Case 3: Generic fallback for any future IStorageProvider implementing OpenReadAsync + OpenWriteAsync.
        await using (var sourceStream = await sourceProvider.OpenReadAsync(sourcePath, ct).ConfigureAwait(false))
        await using (var destStream = await destProvider.OpenWriteAsync(
            destPath,
            new WriteFileOptions
            {
                Overwrite = allowOverwrite,
                ExpectedLength = expectedLength,
                PosixMode = destProvider.Capabilities.SupportsPosixMode ? posixMode : null,
            },
            ct).ConfigureAwait(false))
        await using (var progressDest = new ProgressTrackingStream(destStream, trackReads: false, onProgress, leaveOpen: true))
        {
            await CopyStreamBoundedAsync(sourceStream, progressDest, _streamBufferSize, ct).ConfigureAwait(false);
            await destStream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task CopyStreamBoundedAsync(
        Stream source,
        Stream destination,
        int bufferSize,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var bytesRead = await source.ReadAsync(buffer.AsMemory(0, bufferSize), ct).ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<TransferPlan> BuildTransferPlanAsync(
        IStorageProvider sourceProvider,
        IStorageProvider destProvider,
        FileNodeDto sourceNode,
        string sourceRootPath,
        string destRootPath,
        CancellationToken ct)
    {
        var directories = new List<PlannedDirectory>();
        var files = new List<PlannedFile>();
        var plannedDestPaths = new HashSet<string>(
            destProvider.Capabilities.SupportsCaseSensitiveNames
                ? StringComparer.Ordinal
                : StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        var hasSkippedEntries = false;

        if (sourceNode.Kind != FileKind.Folder)
        {
            var size = Math.Max(0, sourceNode.SizeBytes);
            files.Add(new PlannedFile(sourceRootPath, destRootPath, size, sourceNode.PosixMode));
            return new TransferPlan(directories, files, size, HasSkippedEntries: false);
        }

        directories.Add(new PlannedDirectory(sourceRootPath, destRootPath, sourceNode.PosixMode));
        plannedDestPaths.Add(destRootPath);

        var stack = new Stack<(string SrcDir, string DstDir, int Depth)>();
        stack.Push((sourceRootPath, destRootPath, 0));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (currentSrcDir, currentDstDir, depth) = stack.Pop();
            if (depth > MaxDirectoryDepth)
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    $"目录嵌套层级超过安全上限（{MaxDirectoryDepth}），已中止遍历。",
                    sourceProvider.VolumeId,
                    currentSrcDir);
            }

            var listing = await sourceProvider.ListDirectoryAsync(
                currentSrcDir,
                new ListDirectoryOptions
                {
                    IncludeHidden = true,
                    ResolveSymlinks = false,
                    StrictAttributes = true,
                },
                ct).ConfigureAwait(false);

            foreach (var entry in listing.Entries)
            {
                ct.ThrowIfCancellationRequested();

                // Never recurse into symlinks or junctions to prevent directory cycles, and record
                // that entries were skipped so cross-volume Move preserves the source tree.
                if (IsSymlinkOrJunction(entry))
                {
                    hasSkippedEntries = true;
                    continue;
                }

                var childSrcPath = CombinePath(sourceProvider, currentSrcDir, entry.Name);
                var childDstPath = ValidateAndCombineChildDestinationPath(
                    destProvider,
                    currentDstDir,
                    destRootPath,
                    entry.Name);

                if (!plannedDestPaths.Add(childDstPath))
                {
                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标存储卷存在重名冲突路径 '{childDstPath}'（可能由大小写不敏感引起），已中止传输以防覆盖丢失数据。",
                        destProvider.VolumeId,
                        childDstPath);
                }

                if (entry.Kind == FileKind.Folder)
                {
                    directories.Add(new PlannedDirectory(childSrcPath, childDstPath, entry.PosixMode));
                    stack.Push((childSrcPath, childDstPath, depth + 1));
                }
                else
                {
                    var size = Math.Max(0, entry.SizeBytes);
                    files.Add(new PlannedFile(childSrcPath, childDstPath, size, entry.PosixMode));
                    totalBytes += size;
                }
            }
        }

        return new TransferPlan(directories, files, totalBytes, hasSkippedEntries);
    }

    private static string ValidateAndCombineChildDestinationPath(
        IStorageProvider destProvider,
        string parentDestPath,
        string destRootPath,
        string entryName)
    {
        if (string.IsNullOrEmpty(entryName) ||
            entryName is "." or ".." ||
            entryName.Contains('\0') ||
            entryName.Contains('/'))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"条目名称 '{entryName}' 不是合法的单级路径组件。",
                destProvider.VolumeId,
                parentDestPath);
        }

        if (destProvider.Category != StorageCategory.Nfs)
        {
            var enforceWindowsRules = OperatingSystem.IsWindows() || !destProvider.Capabilities.SupportsCaseSensitiveNames;
            WindowsLongPath.ValidateEntryName(
                entryName,
                isWindows: enforceWindowsRules,
                volumeId: destProvider.VolumeId,
                virtualPath: parentDestPath);
        }

        var childDstPath = CombinePath(destProvider, parentDestPath, entryName);
        var comparison = destProvider.Capabilities.SupportsCaseSensitiveNames
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        var actualParent = GetParentPath(destProvider, childDstPath);
        var requiredRootPrefix = destRootPath == StoragePath.Root ? StoragePath.Root : destRootPath + "/";
        if (!string.Equals(actualParent, parentDestPath, comparison) ||
            !childDstPath.StartsWith(requiredRootPrefix, comparison))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"条目名称 '{entryName}' 解析后超出目标目录范围，已拦截。",
                destProvider.VolumeId,
                childDstPath);
        }

        return childDstPath;
    }

    private static void ValidateDestinationPathSegments(IStorageProvider destProvider, string normalizedDestPath)
    {
        if (destProvider.Category == StorageCategory.Nfs)
        {
            return;
        }

        var enforceWindowsRules = OperatingSystem.IsWindows() || !destProvider.Capabilities.SupportsCaseSensitiveNames;
        foreach (var segment in StoragePath.GetSegments(normalizedDestPath))
        {
            WindowsLongPath.ValidateEntryName(
                segment,
                isWindows: enforceWindowsRules,
                volumeId: destProvider.VolumeId,
                virtualPath: normalizedDestPath);
        }
    }

    private async Task<TopLevelDestinationResolution> ResolveAndReserveTopLevelDestinationAsync(
        ManagedTransferTask task,
        IStorageProvider sourceProvider,
        IStorageProvider destProvider,
        string sourcePath,
        string destPath,
        bool sourceIsDir,
        ConflictResolution conflictResolution,
        CancellationToken ct)
    {
        await _destinationReservationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var destKey = MakeDestinationReservationKey(destProvider, destPath);
            var isReserved = _reservedDestinations.Contains(destKey);
            var existingDest = await TryGetNodeAsync(destProvider, destPath, ct).ConfigureAwait(false);

            if (existingDest is null && !isReserved)
            {
                _reservedDestinations.Add(destKey);
                return new TopLevelDestinationResolution(destPath, Skipped: false, DestAlreadyExistsAsDir: false, ReusingPartialRetryDir: false, destKey);
            }

            var destIsDir = existingDest?.Kind == FileKind.Folder;

            switch (conflictResolution)
            {
                case ConflictResolution.Fail:
                    // Allow retrying a directory transfer to safely reuse the partial destination
                    // directory created by this same task on an earlier failed/cancelled attempt.
                    if (!isReserved && sourceIsDir && destIsDir && task.MatchesCreatedDirectory(destKey))
                    {
                        _reservedDestinations.Add(destKey);
                        return new TopLevelDestinationResolution(destPath, Skipped: false, DestAlreadyExistsAsDir: true, ReusingPartialRetryDir: true, destKey);
                    }

                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标位置已存在同名项目 '{GetFileName(destProvider, destPath)}'。",
                        destProvider.VolumeId,
                        destPath);

                case ConflictResolution.Skip:
                    return new TopLevelDestinationResolution(destPath, Skipped: true, DestAlreadyExistsAsDir: destIsDir, ReusingPartialRetryDir: false, ReservationKey: null);

                case ConflictResolution.KeepBoth:
                    var uniquePath = await GenerateUniqueSiblingPathAsync(
                        destProvider,
                        destPath,
                        sourceIsDir,
                        checkReservations: true,
                        ct).ConfigureAwait(false);
                    var uniqueKey = MakeDestinationReservationKey(destProvider, uniquePath);
                    _reservedDestinations.Add(uniqueKey);
                    return new TopLevelDestinationResolution(uniquePath, Skipped: false, DestAlreadyExistsAsDir: false, ReusingPartialRetryDir: false, uniqueKey);

                case ConflictResolution.Overwrite:
                    if (isReserved)
                    {
                        throw new StorageException(
                            StorageErrorCode.AlreadyExists,
                            $"目标路径 '{destPath}' 正在被另一个传输任务写入，请稍后重试。",
                            destProvider.VolumeId,
                            destPath);
                    }

                    var overwriteComparison = destProvider.Capabilities.SupportsCaseSensitiveNames
                        ? StringComparison.Ordinal
                        : StringComparison.OrdinalIgnoreCase;

                    if (string.Equals(sourceProvider.VolumeId, destProvider.VolumeId, StringComparison.Ordinal))
                    {
                        if (string.Equals(sourcePath, destPath, overwriteComparison))
                        {
                            throw new StorageException(
                                StorageErrorCode.InvalidOperation,
                                $"无法将 '{GetFileName(sourceProvider, sourcePath)}' 覆盖复制到自身。",
                                destProvider.VolumeId,
                                destPath);
                        }

                        if (sourceIsDir && IsSourceInsideDestinationPath(sourcePath, destPath, overwriteComparison))
                        {
                            throw new StorageException(
                                StorageErrorCode.InvalidOperation,
                                $"无法将文件夹 '{GetFileName(sourceProvider, sourcePath)}' 覆盖复制到其祖先目录 '{GetFileName(destProvider, destPath)}'。",
                                destProvider.VolumeId,
                                destPath);
                        }
                    }

                    if (sourceProvider is LocalStorageProvider localSrcProvider &&
                        destProvider is LocalStorageProvider localDstProvider &&
                        AreLocalPathsOverlapping(
                            localSrcProvider.ToNativePath(sourcePath),
                            localDstProvider.ToNativePath(destPath),
                            overwriteComparison))
                    {
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"源路径与目标路径在本地磁盘上存在包含或重叠关系，禁止覆盖写入 '{GetFileName(destProvider, destPath)}'。",
                            destProvider.VolumeId,
                            destPath);
                    }

                    if (!sourceIsDir && destIsDir)
                    {
                        throw new StorageException(
                            StorageErrorCode.IsADirectory,
                            $"无法用文件覆盖现有文件夹 '{GetFileName(destProvider, destPath)}'。",
                            destProvider.VolumeId,
                            destPath);
                    }

                    if (sourceIsDir && !destIsDir)
                    {
                        throw new StorageException(
                            StorageErrorCode.NotADirectory,
                            $"无法用文件夹覆盖现有文件 '{GetFileName(destProvider, destPath)}'。",
                            destProvider.VolumeId,
                            destPath);
                    }

                    if (sourceIsDir && existingDest is not null && IsSymlinkOrJunction(existingDest))
                    {
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"目标路径 '{destPath}' 是符号链接或目录联接点，禁止穿透写入其指向目录。",
                            destProvider.VolumeId,
                            destPath);
                    }

                    _reservedDestinations.Add(destKey);
                    return new TopLevelDestinationResolution(destPath, Skipped: false, DestAlreadyExistsAsDir: destIsDir, ReusingPartialRetryDir: false, destKey);

                default:
                    throw new StorageException(
                        StorageErrorCode.InvalidOperation,
                        $"不支持的冲突处理策略：'{conflictResolution}'。",
                        destProvider.VolumeId,
                        destPath);
            }
        }
        finally
        {
            _destinationReservationGate.Release();
        }
    }

    private bool IsDestinationReserved(string key)
    {
        _destinationReservationGate.Wait();
        try
        {
            return _reservedDestinations.Contains(key);
        }
        finally
        {
            _destinationReservationGate.Release();
        }
    }

    private void ReleaseDestinationReservation(string key)
    {
        try
        {
            _destinationReservationGate.Wait();
            try
            {
                _reservedDestinations.Remove(key);
            }
            finally
            {
                _destinationReservationGate.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Manager was disposed while task was cleaning up.
        }
    }

    private static string MakeDestinationReservationKey(IStorageProvider provider, string normalizedPath)
    {
        var pathKey = provider.Capabilities.SupportsCaseSensitiveNames
            ? normalizedPath
            : normalizedPath.ToUpperInvariant();
        return $"{provider.VolumeId}\0{pathKey}";
    }

    private static bool IsSymlinkOrJunction(FileNodeDto node) =>
        node.Kind == FileKind.Symlink || node.IsSymlink == true || node.IsJunction == true;

    private static bool IsSourceInsideDestinationPath(
        string sourcePath,
        string destPath,
        StringComparison comparison)
    {
        if (destPath == StoragePath.Root)
        {
            return true;
        }

        return sourcePath.StartsWith(destPath + "/", comparison);
    }

    private static bool AreLocalPathsOverlapping(
        string sourceNativePath,
        string destNativePath,
        StringComparison comparison)
    {
        var srcFull = TrimTrailingDirectorySeparators(Path.GetFullPath(sourceNativePath));
        var dstFull = TrimTrailingDirectorySeparators(Path.GetFullPath(destNativePath));

        if (string.Equals(srcFull, dstFull, comparison))
        {
            return true;
        }

        var sep = Path.DirectorySeparatorChar;
        return srcFull.StartsWith(dstFull + sep, comparison) ||
            dstFull.StartsWith(srcFull + sep, comparison);
    }

    private static string TrimTrailingDirectorySeparators(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }

    private static async Task<bool> EnsureDirectoryCreatedAsync(
        IStorageProvider destProvider,
        string destPath,
        int? posixMode,
        CancellationToken ct)
    {
        var existing = await TryGetNodeAsync(destProvider, destPath, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (IsSymlinkOrJunction(existing))
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    $"目标路径 '{destPath}' 是符号链接或目录联接点，禁止穿透写入其指向目录。",
                    destProvider.VolumeId,
                    destPath);
            }

            if (existing.Kind != FileKind.Folder)
            {
                throw new StorageException(
                    StorageErrorCode.NotADirectory,
                    $"目标路径 '{destPath}' 已存在且不是文件夹。",
                    destProvider.VolumeId,
                    destPath);
            }

            return false;
        }

        await destProvider.CreateDirectoryAsync(
            destPath,
            new CreateDirectoryOptions
            {
                CreateParents = true,
                PosixMode = destProvider.Capabilities.SupportsPosixMode ? posixMode : null,
            },
            ct).ConfigureAwait(false);
        return true;
    }

    private async Task<string> GenerateUniqueSiblingPathAsync(
        IStorageProvider provider,
        string desiredPath,
        bool isDirectory,
        bool checkReservations,
        CancellationToken ct)
    {
        var parentPath = GetParentPath(provider, desiredPath);
        var fileName = GetFileName(provider, desiredPath);

        string stem;
        string extension;
        if (isDirectory)
        {
            stem = fileName;
            extension = string.Empty;
        }
        else
        {
            var dotIndex = fileName.LastIndexOf('.');
            if (dotIndex > 0)
            {
                stem = fileName[..dotIndex];
                extension = fileName[dotIndex..];
            }
            else
            {
                stem = fileName;
                extension = string.Empty;
            }
        }

        for (var index = 2; index <= 1000; index++)
        {
            ct.ThrowIfCancellationRequested();
            var candidateName = $"{stem} ({index}){extension}";
            var candidatePath = CombinePath(provider, parentPath, candidateName);
            if (checkReservations && _reservedDestinations.Contains(MakeDestinationReservationKey(provider, candidatePath)))
            {
                continue;
            }

            var existing = await TryGetNodeAsync(provider, candidatePath, ct).ConfigureAwait(false);
            if (existing is null)
            {
                return candidatePath;
            }
        }

        throw new StorageException(
            StorageErrorCode.AlreadyExists,
            $"无法为 '{fileName}' 生成可用的唯一名称。",
            provider.VolumeId,
            desiredPath);
    }

    private static async Task<FileNodeDto?> TryGetNodeAsync(
        IStorageProvider provider,
        string path,
        CancellationToken ct)
    {
        try
        {
            return await provider.GetNodeAsync(path, ct).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.PathNotFound)
        {
            return null;
        }
    }

    private static void ValidateHierarchy(
        IStorageProvider sourceProvider,
        IStorageProvider destProvider,
        string sourcePath,
        string destPath,
        bool sourceIsDir,
        TransferOperationKind operation)
    {
        if (!sourceIsDir || !string.Equals(sourceProvider.VolumeId, destProvider.VolumeId, StringComparison.Ordinal))
        {
            return;
        }

        var comparison = sourceProvider.Capabilities.SupportsCaseSensitiveNames
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        if (destPath.StartsWith(sourcePath + "/", comparison))
        {
            var verb = operation == TransferOperationKind.Move ? "移动" : "复制";
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                $"无法将文件夹 '{GetFileName(sourceProvider, sourcePath)}' {verb}到其自身子目录中。",
                destProvider.VolumeId,
                destPath);
        }
    }

    private static async Task<string> ResolveVolumeLabelAsync(IStorageProvider provider, CancellationToken ct)
    {
        try
        {
            var info = await provider.GetVolumeInfoAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(info.Name))
            {
                return info.Name;
            }
        }
        catch
        {
            // Fall back to volumeId if volume metadata lookup fails transiently.
        }

        return provider.VolumeId;
    }

    private static string BuildProtocolHint(
        IStorageProvider source,
        IStorageProvider dest,
        TransferOperationKind operation)
    {
        var sameVolume = string.Equals(source.VolumeId, dest.VolumeId, StringComparison.Ordinal);

        static string Protocol(IStorageProvider provider) =>
            provider is NfsStorageProvider nfs ? nfs.FileSystem : "NFSv3";

        return (source.Category, dest.Category, sameVolume, operation) switch
        {
            (StorageCategory.Local, StorageCategory.Local, true, TransferOperationKind.Move) =>
                "本地同卷快速移动 (Rename)",
            (StorageCategory.Local, StorageCategory.Local, _, _) =>
                "本地流式拷贝",
            (StorageCategory.Local, StorageCategory.Nfs, _, _) =>
                $"Local → {Protocol(dest)} 流式写入 (WRITE)",
            (StorageCategory.Nfs, StorageCategory.Local, _, _) =>
                $"{Protocol(source)} → Local 流式读取 (READ)",
            (StorageCategory.Nfs, StorageCategory.Nfs, true, TransferOperationKind.Move) =>
                $"{Protocol(source)} 同卷元数据移动 (RENAME)",
            (StorageCategory.Nfs, StorageCategory.Nfs, _, _) =>
                $"{Protocol(source)} ↔ {Protocol(dest)} 流式桥接 (READ → WRITE)",
            (StorageCategory.Local, StorageCategory.Cloud, _, _) =>
                "Local → 云盘流式上传 (PUT)",
            (StorageCategory.Cloud, StorageCategory.Local, _, _) =>
                "云盘 → Local 流式下载 (GET)",
            (StorageCategory.Cloud, StorageCategory.Cloud, true, TransferOperationKind.Move) =>
                "云盘同卷快速移动 (MOVE)",
            (StorageCategory.Cloud, StorageCategory.Cloud, true, TransferOperationKind.Copy) =>
                "云盘同卷服务端复制 (COPY)",
            (StorageCategory.Cloud, StorageCategory.Cloud, _, _) =>
                "云盘 ↔ 云盘流式桥接传输",
            (StorageCategory.Nfs, StorageCategory.Cloud, _, _) =>
                $"{Protocol(source)} → 云盘流式上传",
            (StorageCategory.Cloud, StorageCategory.Nfs, _, _) =>
                $"云盘 → {Protocol(dest)} 流式写入",
            _ =>
                $"{source.Category} → {dest.Category} 流式传输",
        };
    }

    private static void EnsureMovable(IStorageProvider provider, string path)
    {
        EnsureWritable(provider, path);
        if (provider.Capabilities.ManagedDavAccess == ManagedDavWriteAccess.UploadOnly)
            throw new StorageException(StorageErrorCode.PermissionDenied,
                "此云盘不支持移动或删除源文件；请改用复制。", provider.VolumeId, path);
    }

    private static void EnsureWritable(IStorageProvider provider, string path)
    {
        if (provider.Capabilities.IsReadOnly)
        {
            throw new StorageException(
                StorageErrorCode.ReadOnlyVolume,
                $"存储卷 '{provider.VolumeId}' 为只读挂载，无法执行写入操作。",
                provider.VolumeId,
                path);
        }
    }

    private static StorageAddress NormalizeForProvider(IStorageProvider provider, StorageAddress address) =>
        provider.Category == StorageCategory.Nfs
            ? StorageAddress.CreatePosix(provider.VolumeId, address.Path)
            : StorageAddress.Create(provider.VolumeId, address.Path);

    private static bool IsRoot(IStorageProvider provider, string normalizedPath) =>
        provider.Category == StorageCategory.Nfs
            ? StoragePath.IsRootPosix(normalizedPath)
            : StoragePath.IsRoot(normalizedPath);

    private static string CombinePath(IStorageProvider provider, string parent, string child) =>
        provider.Category == StorageCategory.Nfs
            ? StoragePath.CombinePosix(parent, child)
            : StoragePath.Combine(parent, child);

    private static string GetParentPath(IStorageProvider provider, string path) =>
        (provider.Category == StorageCategory.Nfs
            ? StoragePath.GetParentPathPosix(path)
            : StoragePath.GetParentPath(path)) ?? StoragePath.Root;

    private static string GetFileName(IStorageProvider provider, string path) =>
        provider.Category == StorageCategory.Nfs
            ? StoragePath.GetFileNamePosix(path)
            : StoragePath.GetFileName(path);

    private static void TryDeleteLocalTempFile(string tempIoPath)
    {
        try
        {
            if (File.Exists(tempIoPath))
            {
                File.Delete(tempIoPath);
            }
        }
        catch
        {
            // Best-effort cleanup for staging temp files.
        }
    }

    internal static string FormatSpeed(double bytesPerSecond)
    {
        if (!double.IsFinite(bytesPerSecond) || bytesPerSecond <= 0)
        {
            return "0 B/s";
        }

        const double kb = 1024d;
        const double mb = kb * 1024d;
        const double gb = mb * 1024d;

        if (bytesPerSecond >= gb)
        {
            return $"{(bytesPerSecond / gb).ToString("0.00", CultureInfo.InvariantCulture)} GB/s";
        }

        if (bytesPerSecond >= mb)
        {
            return $"{(bytesPerSecond / mb).ToString("0.0", CultureInfo.InvariantCulture)} MB/s";
        }

        if (bytesPerSecond >= kb)
        {
            return $"{(bytesPerSecond / kb).ToString("0.0", CultureInfo.InvariantCulture)} KB/s";
        }

        return $"{Math.Round(bytesPerSecond).ToString(CultureInfo.InvariantCulture)} B/s";
    }

    private void EmitTaskUpdated(TransferTaskDto snapshot)
    {
        try
        {
            TaskUpdated?.Invoke(this, snapshot);
        }
        catch
        {
            // Isolate event subscriber errors from transfer execution.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var task in _tasks.Values)
        {
            try
            {
                task.RequestCancel();
            }
            catch
            {
                // Ignore cancellation races during shutdown.
            }

            task.Dispose();
        }

        _concurrencyGate.Dispose();
        _destinationReservationGate.Dispose();
    }

    private sealed record TopLevelDestinationResolution(
        string FinalDestPath,
        bool Skipped,
        bool DestAlreadyExistsAsDir,
        bool ReusingPartialRetryDir,
        string? ReservationKey);

    private sealed record PlannedDirectory(string SourcePath, string DestPath, int? PosixMode);
    private sealed record PlannedFile(string SourcePath, string DestPath, long SizeBytes, int? PosixMode);
    private sealed record CopiedSourceFingerprint(
        string SourcePath,
        long SizeBytes,
        DateTimeOffset ModifiedAt,
        DateTimeOffset? ChangedAt,
        ulong? Inode,
        string? Etag = null);
    private sealed record TransferPlan(
        IReadOnlyList<PlannedDirectory> Directories,
        IReadOnlyList<PlannedFile> Files,
        long TotalBytes,
        bool HasSkippedEntries);

    private sealed class ManagedTransferTask : IDisposable
    {
        private readonly object _sync = new();
        private CancellationTokenSource _cts = new();
        private int _attemptGeneration = 1;
        private StorageAddress _target;
        private ConflictResolution _conflictResolution;
        private string? _createdDestinationDirKey;
        private HashSet<string>? _committedFiles;
        private long _totalBytes;
        private long _transferredBytes;
        private double? _bytesPerSecond;
        private string _speedLabel = "等待中...";
        private TransferTaskStatus _status = TransferTaskStatus.Pending;
        private StorageErrorPayload? _error;
        private int? _totalItems;
        private int? _completedItems;
        private string? _currentItemName;
        private DateTimeOffset _createdAtUtc = DateTimeOffset.UtcNow;
        private DateTimeOffset? _completedAtUtc;

        private long _startTimestamp;
        private long _lastSampleTimestamp;
        private long _lastSampleBytes;
        private long _lastEmitTimestamp;
        private bool _disposed;

        public ManagedTransferTask(
            string id,
            string title,
            string sourceLabel,
            string targetLabel,
            StorageAddress source,
            StorageAddress originalDestination,
            TransferOperationKind operation,
            ConflictResolution conflictResolution,
            string protocolHint,
            long initialTotalBytes)
        {
            Id = id;
            Title = title;
            SourceLabel = sourceLabel;
            TargetLabel = targetLabel;
            Source = source;
            OriginalDestination = originalDestination;
            _target = originalDestination;
            Operation = operation;
            _conflictResolution = conflictResolution;
            ProtocolHint = protocolHint;
            _totalBytes = initialTotalBytes;
        }

        public string Id { get; }
        public string Title { get; }
        public string SourceLabel { get; }
        public string TargetLabel { get; }
        public StorageAddress Source { get; }
        public StorageAddress OriginalDestination { get; }
        public TransferOperationKind Operation { get; }
        public string ProtocolHint { get; }

        public void RecordCreatedDirectory(string destinationKey)
        {
            lock (_sync)
            {
                _createdDestinationDirKey ??= destinationKey;
            }
        }

        public bool MatchesCreatedDirectory(string destinationKey)
        {
            lock (_sync)
            {
                return _createdDestinationDirKey is not null &&
                    string.Equals(_createdDestinationDirKey, destinationKey, StringComparison.Ordinal);
            }
        }

        public CancellationToken GetToken(int attemptGeneration)
        {
            lock (_sync)
            {
                if (_disposed || _attemptGeneration != attemptGeneration)
                {
                    return new CancellationToken(canceled: true);
                }

                return _cts.Token;
            }
        }

        public TransferTaskStatus GetStatus()
        {
            lock (_sync)
            {
                return _status;
            }
        }

        public ConflictResolution GetConflictResolution()
        {
            lock (_sync)
            {
                return _conflictResolution;
            }
        }

        public TransferTaskDto CreateSnapshot()
        {
            lock (_sync)
            {
                return CreateSnapshotNoLock();
            }
        }

        public TransferTaskDto? MarkRunning(int attemptGeneration)
        {
            lock (_sync)
            {
                if (_attemptGeneration != attemptGeneration ||
                    _status != TransferTaskStatus.Pending ||
                    _cts.IsCancellationRequested)
                {
                    return null;
                }

                var now = Stopwatch.GetTimestamp();
                _status = TransferTaskStatus.Running;
                _startTimestamp = now;
                _lastSampleTimestamp = now;
                _lastEmitTimestamp = now;
                _lastSampleBytes = 0;
                _speedLabel = "计算中...";
                _error = null;
                _completedAtUtc = null;
                return CreateSnapshotNoLock();
            }
        }

        public TransferTaskDto UpdatePlan(long totalBytes, int totalItems, string? currentItemName)
        {
            lock (_sync)
            {
                _totalBytes = Math.Max(0, totalBytes);
                _totalItems = Math.Max(0, totalItems);
                _completedItems = 0;
                _currentItemName = currentItemName;
                return CreateSnapshotNoLock();
            }
        }

        public void UpdateTarget(StorageAddress newTarget)
        {
            lock (_sync)
            {
                _target = newTarget;
            }
        }

        public void SetCurrentItem(string itemName)
        {
            lock (_sync)
            {
                _currentItemName = itemName;
            }
        }

        public bool HasCommittedFile(string path)
        {
            lock (_sync)
            {
                return _committedFiles?.Contains(path) == true;
            }
        }

        public void RecordItemCompleted(string? committedPath = null)
        {
            lock (_sync)
            {
                if (committedPath is not null && _createdDestinationDirKey is not null)
                {
                    (_committedFiles ??= new(StringComparer.Ordinal)).Add(committedPath);
                }
                _completedItems = (_completedItems ?? 0) + 1;
            }
        }

        public bool AddTransferredBytes(long delta, TimeSpan minEmitInterval, out TransferTaskDto? snapshot)
        {
            lock (_sync)
            {
                if (_status != TransferTaskStatus.Running)
                {
                    snapshot = null;
                    return false;
                }

                _transferredBytes += delta;
                if (_totalBytes > 0 && _transferredBytes > _totalBytes)
                {
                    _totalBytes = _transferredBytes;
                }

                var now = Stopwatch.GetTimestamp();
                var sampleElapsedSec = Stopwatch.GetElapsedTime(_lastSampleTimestamp, now).TotalSeconds;
                if (sampleElapsedSec >= 0.2)
                {
                    var bytesDelta = _transferredBytes - _lastSampleBytes;
                    var instantRate = bytesDelta / sampleElapsedSec;
                    _bytesPerSecond = _bytesPerSecond.HasValue
                        ? (_bytesPerSecond.Value * 0.65) + (instantRate * 0.35)
                        : instantRate;
                    _speedLabel = FormatSpeed(_bytesPerSecond.Value);
                    _lastSampleTimestamp = now;
                    _lastSampleBytes = _transferredBytes;
                }
                else if (!_bytesPerSecond.HasValue)
                {
                    var totalElapsedSec = Stopwatch.GetElapsedTime(_startTimestamp, now).TotalSeconds;
                    if (totalElapsedSec > 0.01)
                    {
                        var rate = _transferredBytes / totalElapsedSec;
                        _bytesPerSecond = rate;
                        _speedLabel = FormatSpeed(rate);
                    }
                }

                if (Stopwatch.GetElapsedTime(_lastEmitTimestamp, now) >= minEmitInterval)
                {
                    _lastEmitTimestamp = now;
                    snapshot = CreateSnapshotNoLock();
                    return true;
                }

                snapshot = null;
                return false;
            }
        }

        public TransferTaskDto? MarkCompleted(int attemptGeneration)
        {
            lock (_sync)
            {
                if (_attemptGeneration != attemptGeneration ||
                    _status is TransferTaskStatus.Cancelled or TransferTaskStatus.Failed)
                {
                    return null;
                }

                var now = Stopwatch.GetTimestamp();
                var totalElapsedSec = _startTimestamp > 0
                    ? Stopwatch.GetElapsedTime(_startTimestamp, now).TotalSeconds
                    : 0;

                if (_totalBytes > 0)
                {
                    _transferredBytes = _totalBytes;
                }

                if (_totalItems.HasValue)
                {
                    _completedItems = _totalItems;
                }

                if (totalElapsedSec > 0.001 && _transferredBytes > 0)
                {
                    _bytesPerSecond = _transferredBytes / totalElapsedSec;
                    _speedLabel = FormatSpeed(_bytesPerSecond.Value);
                }
                else
                {
                    _bytesPerSecond = null;
                    _speedLabel = "已完成";
                }

                _status = TransferTaskStatus.Completed;
                _committedFiles = null;
                _error = null;
                _completedAtUtc = DateTimeOffset.UtcNow;
                return CreateSnapshotNoLock();
            }
        }

        public TransferTaskDto? MarkCancelled(int attemptGeneration)
        {
            lock (_sync)
            {
                if (_attemptGeneration != attemptGeneration || _status == TransferTaskStatus.Completed)
                {
                    return null;
                }

                var alreadyCancelled = _status == TransferTaskStatus.Cancelled;
                _status = TransferTaskStatus.Cancelled;
                _bytesPerSecond = null;
                _speedLabel = "已取消";
                _error = null;
                _completedAtUtc ??= DateTimeOffset.UtcNow;
                return alreadyCancelled ? null : CreateSnapshotNoLock();
            }
        }

        public TransferTaskDto? MarkFailed(int attemptGeneration, StorageErrorPayload error)
        {
            lock (_sync)
            {
                if (_attemptGeneration != attemptGeneration || _status == TransferTaskStatus.Cancelled)
                {
                    return null;
                }

                _status = TransferTaskStatus.Failed;
                _bytesPerSecond = null;
                _speedLabel = "失败";
                _error = error;
                _completedAtUtc = DateTimeOffset.UtcNow;
                return CreateSnapshotNoLock();
            }
        }

        public (TransferTaskDto Snapshot, bool ShouldEmit) RequestCancel()
        {
            CancellationTokenSource? ctsToCancel = null;
            TransferTaskDto snapshot;
            bool shouldEmit = false;

            lock (_sync)
            {
                if (_status is TransferTaskStatus.Completed or TransferTaskStatus.Failed or TransferTaskStatus.Cancelled)
                {
                    return (CreateSnapshotNoLock(), false);
                }

                if (!_disposed)
                {
                    ctsToCancel = _cts;
                }

                if (_status == TransferTaskStatus.Pending)
                {
                    _status = TransferTaskStatus.Cancelled;
                    _bytesPerSecond = null;
                    _speedLabel = "已取消";
                    _completedAtUtc = DateTimeOffset.UtcNow;
                    shouldEmit = true;
                }
                else
                {
                    _speedLabel = "正在取消...";
                    shouldEmit = true;
                }

                snapshot = CreateSnapshotNoLock();
            }

            try
            {
                ctsToCancel?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore concurrent disposal.
            }

            return (snapshot, shouldEmit);
        }

        public (TransferTaskDto Snapshot, int Generation) PrepareRetry(ConflictResolution? overrideConflictResolution)
        {
            CancellationTokenSource? oldCts;
            TransferTaskDto snapshot;
            int nextGeneration;

            lock (_sync)
            {
                if (_status is not (TransferTaskStatus.Failed or TransferTaskStatus.Cancelled))
                {
                    throw new StorageException(
                        StorageErrorCode.InvalidOperation,
                        $"仅失败或已取消的传输任务支持重试（当前状态：{_status}）。");
                }

                oldCts = _cts;
                _cts = new CancellationTokenSource();
                _attemptGeneration++;
                nextGeneration = _attemptGeneration;
                _target = OriginalDestination;
                if (overrideConflictResolution.HasValue)
                {
                    _conflictResolution = overrideConflictResolution.Value;
                }

                _transferredBytes = 0;
                _bytesPerSecond = null;
                _speedLabel = "等待中...";
                _status = TransferTaskStatus.Pending;
                _error = null;
                _completedItems = 0;
                _currentItemName = null;
                _createdAtUtc = DateTimeOffset.UtcNow;
                _completedAtUtc = null;
                _startTimestamp = 0;
                _lastSampleTimestamp = 0;
                _lastSampleBytes = 0;
                _lastEmitTimestamp = 0;

                snapshot = CreateSnapshotNoLock();
            }

            oldCts.Dispose();
            return (snapshot, nextGeneration);
        }

        private TransferTaskDto CreateSnapshotNoLock() =>
            new()
            {
                Id = Id,
                Title = Title,
                SourceLabel = SourceLabel,
                TargetLabel = TargetLabel,
                Source = Source,
                Target = _target,
                Operation = Operation,
                ConflictResolution = _conflictResolution,
                TotalBytes = _totalBytes,
                TransferredBytes = _transferredBytes,
                BytesPerSecond = _bytesPerSecond,
                SpeedLabel = _speedLabel,
                Status = _status,
                ProtocolHint = ProtocolHint,
                Error = _error,
                TotalItems = _totalItems,
                CompletedItems = _completedItems,
                CurrentItemName = _currentItemName,
                CreatedAtUtc = _createdAtUtc,
                CompletedAtUtc = _completedAtUtc,
            };

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _cts.Dispose();
            }
        }
    }
}
