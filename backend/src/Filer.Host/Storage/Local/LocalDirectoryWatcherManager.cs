using System.Security;

namespace Filer.Host.Storage.Local;

/// <summary>
/// Manages OS <see cref="FileSystemWatcher"/> handles for active local directories,
/// coalescing high-frequency filesystem events with debouncing and automatically releasing
/// inactive or unmounted directory handles.
/// </summary>
public sealed class LocalDirectoryWatcherManager : IDisposable
{
    public const string DefaultWatchKey = "active";
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan DefaultMaxDebounceWait = TimeSpan.FromMilliseconds(500);

    private const int DefaultBufferSizeBytes = 32 * 1024;
    private const int MaxChangesPerEvent = 50;

    private readonly StorageRegistry _registry;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _maxDebounceWait;
    private readonly object _syncLock = new();
    private readonly Dictionary<string, DirectoryWatchSession> _sessions = new(StringComparer.Ordinal);
    private bool _disposed;

    public event EventHandler<DirectoryChangedEventDto>? DirectoryChanged;

    public LocalDirectoryWatcherManager(
        StorageRegistry registry,
        TimeSpan? debounceDelay = null,
        TimeSpan? maxDebounceWait = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _debounceDelay = debounceDelay is { } d && d >= TimeSpan.Zero ? d : DefaultDebounceDelay;
        _maxDebounceWait = maxDebounceWait is { } m && m >= _debounceDelay
            ? m
            : (_debounceDelay > DefaultMaxDebounceWait ? _debounceDelay : DefaultMaxDebounceWait);

        _registry.VolumesChanged += OnStorageVolumesChanged;
    }

    public int ActiveWatchCount
    {
        get
        {
            lock (_syncLock)
            {
                return _sessions.Count;
            }
        }
    }

    public bool TryGetWatchedAddress(string? watchKey, out StorageAddress? address)
    {
        var key = NormalizeWatchKey(watchKey);
        lock (_syncLock)
        {
            if (_sessions.TryGetValue(key, out var session) && !session.IsDisposed)
            {
                address = session.Address;
                return true;
            }

            address = null;
            return false;
        }
    }

    public DirectoryWatchResultDto WatchDirectory(StorageAddress address, string? watchKey = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        var normalized = address.Normalize();
        var key = NormalizeWatchKey(watchKey);

        var provider = _registry.GetProvider(normalized.VolumeId);
        if (!provider.Capabilities.SupportsDirectoryWatch || provider is not LocalStorageProvider localProvider)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"Storage volume '{normalized.VolumeId}' does not support real-time directory watching.",
                normalized.VolumeId,
                normalized.Path);
        }

        var nativePath = localProvider.ToNativePath(normalized.Path);
        if (!Directory.Exists(nativePath))
        {
            if (File.Exists(nativePath))
            {
                throw new StorageException(
                    StorageErrorCode.NotADirectory,
                    $"Path '{normalized.Path}' is not a directory.",
                    normalized.VolumeId,
                    normalized.Path);
            }

            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"Directory '{normalized.Path}' was not found.",
                normalized.VolumeId,
                normalized.Path);
        }

        DirectoryWatchSession? previousToDispose = null;
        DirectoryWatchSession? newSession = null;

        lock (_syncLock)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(LocalDirectoryWatcherManager));
            }

            if (_sessions.TryGetValue(key, out var existing) &&
                !existing.IsDisposed &&
                string.Equals(existing.Address.VolumeId, normalized.VolumeId, StringComparison.Ordinal) &&
                string.Equals(existing.Address.Path, normalized.Path, StringComparison.Ordinal))
            {
                return new DirectoryWatchResultDto
                {
                    Watching = true,
                    WatchKey = key,
                    VolumeId = normalized.VolumeId,
                    Path = normalized.Path,
                    FolderId = normalized.ToNodeId(),
                };
            }

            try
            {
                newSession = new DirectoryWatchSession(
                    key,
                    normalized,
                    nativePath,
                    _debounceDelay,
                    _maxDebounceWait,
                    OnSessionFlushed,
                    OnSessionFaulted);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
            {
                throw new StorageException(
                    StorageErrorCode.PermissionDenied,
                    $"没有权限监听目录 '{normalized.Path}'。",
                    normalized.VolumeId,
                    normalized.Path,
                    innerException: ex);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                throw new StorageException(
                    StorageErrorCode.PathNotFound,
                    $"Directory '{normalized.Path}' was not found.",
                    normalized.VolumeId,
                    normalized.Path,
                    innerException: ex);
            }
            catch (Exception ex)
            {
                throw StorageErrorMapper.FromException(ex, normalized.VolumeId, normalized.Path);
            }

            if (_sessions.TryGetValue(key, out previousToDispose))
            {
                _sessions[key] = newSession;
            }
            else
            {
                _sessions.Add(key, newSession);
            }
        }

        // Dispose the old watcher handle outside the lock to avoid deadlocks with watcher callbacks.
        previousToDispose?.Dispose();

        return new DirectoryWatchResultDto
        {
            Watching = true,
            WatchKey = key,
            VolumeId = normalized.VolumeId,
            Path = normalized.Path,
            FolderId = normalized.ToNodeId(),
        };
    }

    public bool UnwatchDirectory(string? watchKey = null)
    {
        var key = NormalizeWatchKey(watchKey);
        DirectoryWatchSession? removed;

        lock (_syncLock)
        {
            if (!_sessions.Remove(key, out removed))
            {
                return false;
            }
        }

        removed.Dispose();
        return true;
    }

    public int UnwatchVolume(string volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return 0;
        }

        List<DirectoryWatchSession>? toDispose = null;
        lock (_syncLock)
        {
            foreach (var pair in _sessions.ToArray())
            {
                if (string.Equals(pair.Value.Address.VolumeId, volumeId, StringComparison.Ordinal))
                {
                    _sessions.Remove(pair.Key);
                    toDispose ??= new List<DirectoryWatchSession>();
                    toDispose.Add(pair.Value);
                }
            }
        }

        if (toDispose is null)
        {
            return 0;
        }

        foreach (var session in toDispose)
        {
            session.Dispose();
        }

        return toDispose.Count;
    }

    private void OnStorageVolumesChanged(object? sender, StorageVolumesChangedEventArgs e)
    {
        if (string.Equals(e.Action, "unregistered", StringComparison.Ordinal))
        {
            UnwatchVolume(e.VolumeId);
        }
    }

    private void OnSessionFlushed(DirectoryChangedEventDto evt)
    {
        if (_disposed)
        {
            return;
        }

        DirectoryChanged?.Invoke(this, evt);
    }

    private void OnSessionFaulted(string watchKey, DirectoryWatchSession faultedSession)
    {
        lock (_syncLock)
        {
            if (_sessions.TryGetValue(watchKey, out var current) && ReferenceEquals(current, faultedSession))
            {
                _sessions.Remove(watchKey);
            }
        }

        faultedSession.Dispose();
    }

    private static string NormalizeWatchKey(string? watchKey) =>
        string.IsNullOrWhiteSpace(watchKey) ? DefaultWatchKey : watchKey.Trim();

    public void Dispose()
    {
        DirectoryWatchSession[] sessionsToDispose;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _registry.VolumesChanged -= OnStorageVolumesChanged;
            sessionsToDispose = _sessions.Values.ToArray();
            _sessions.Clear();
        }

        foreach (var session in sessionsToDispose)
        {
            session.Dispose();
        }
    }

    private sealed class DirectoryWatchSession : IDisposable
    {
        private readonly string _watchKey;
        private readonly TimeSpan _debounceDelay;
        private readonly TimeSpan _maxDebounceWait;
        private readonly Action<DirectoryChangedEventDto> _onFlush;
        private readonly Action<string, DirectoryWatchSession> _onFaulted;
        private readonly FileSystemWatcher _watcher;
        private readonly object _batchLock = new();
        private readonly List<DirectoryChangeItemDto> _pendingChanges = new();
        private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
        private Timer? _debounceTimer;
        private DateTimeOffset? _firstEventUtc;
        private int _rawEventCount;
        private bool _overflowed;
        private bool _requiresFullRefresh;
        private bool _disposed;

        public StorageAddress Address { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed);

        public DirectoryWatchSession(
            string watchKey,
            StorageAddress address,
            string nativePath,
            TimeSpan debounceDelay,
            TimeSpan maxDebounceWait,
            Action<DirectoryChangedEventDto> onFlush,
            Action<string, DirectoryWatchSession> onFaulted)
        {
            _watchKey = watchKey;
            Address = address;
            _debounceDelay = debounceDelay;
            _maxDebounceWait = maxDebounceWait;
            _onFlush = onFlush;
            _onFaulted = onFaulted;

            _watcher = new FileSystemWatcher(nativePath)
            {
                IncludeSubdirectories = false,
                InternalBufferSize = DefaultBufferSizeBytes,
                NotifyFilter =
                    NotifyFilters.FileName |
                    NotifyFilters.DirectoryName |
                    NotifyFilters.Size |
                    NotifyFilters.LastWrite |
                    NotifyFilters.Attributes |
                    NotifyFilters.CreationTime,
            };

            _watcher.Created += OnCreated;
            _watcher.Deleted += OnDeleted;
            _watcher.Changed += OnChanged;
            _watcher.Renamed += OnRenamed;
            _watcher.Error += OnError;
            _watcher.EnableRaisingEvents = true;
        }

        private void OnCreated(object sender, FileSystemEventArgs e) =>
            RecordChange(DirectoryChangeKind.Created, e.Name);

        private void OnDeleted(object sender, FileSystemEventArgs e) =>
            RecordChange(DirectoryChangeKind.Deleted, e.Name);

        private void OnChanged(object sender, FileSystemEventArgs e) =>
            RecordChange(DirectoryChangeKind.Changed, e.Name);

        private void OnRenamed(object sender, RenamedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Name))
            {
                return;
            }

            var name = ExtractDirectChildName(e.Name);
            var oldName = string.IsNullOrWhiteSpace(e.OldName) ? null : ExtractDirectChildName(e.OldName);
            var childPath = StoragePath.Combine(Address.Path, name);
            var oldPath = oldName is null ? null : StoragePath.Combine(Address.Path, oldName);

            RecordItem(new DirectoryChangeItemDto
            {
                Kind = DirectoryChangeKind.Renamed,
                Name = name,
                Path = childPath,
                OldName = oldName,
                OldPath = oldPath,
            });
        }

        private void OnError(object sender, ErrorEventArgs e)
        {
            var ex = e.GetException();
            if (ex is InternalBufferOverflowException)
            {
                lock (_batchLock)
                {
                    if (_disposed) return;
                    _overflowed = true;
                    _requiresFullRefresh = true;
                    _rawEventCount++;
                    ScheduleTimerLocked();
                }

                return;
            }

            // Directory was likely deleted or the volume disconnected; notify once and tear down.
            DirectoryChangedEventDto? finalEvent = null;
            lock (_batchLock)
            {
                if (_disposed) return;
                _requiresFullRefresh = true;
                _rawEventCount = Math.Max(1, _rawEventCount + 1);
                finalEvent = BuildEventAndResetLocked();
            }

            if (finalEvent is not null)
            {
                _onFlush(finalEvent);
            }

            _onFaulted(_watchKey, this);
        }

        private void RecordChange(DirectoryChangeKind kind, string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return;
            }

            var name = ExtractDirectChildName(rawName);
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            var childPath = StoragePath.Combine(Address.Path, name);
            RecordItem(new DirectoryChangeItemDto
            {
                Kind = kind,
                Name = name,
                Path = childPath,
            });
        }

        private void RecordItem(DirectoryChangeItemDto item)
        {
            lock (_batchLock)
            {
                if (_disposed)
                {
                    return;
                }

                _rawEventCount++;

                // Coalesce duplicate events for the same path+kind, or a Changed immediately following Created.
                var dedupeKey = $"{item.Kind}:{item.Path}:{item.OldPath}";
                var createdKey = $"{DirectoryChangeKind.Created}:{item.Path}:";
                if (item.Kind == DirectoryChangeKind.Changed && _seenKeys.Contains(createdKey))
                {
                    // Already recorded as Created in this burst; skip redundant Changed.
                }
                else if (_seenKeys.Add(dedupeKey))
                {
                    if (_pendingChanges.Count < MaxChangesPerEvent)
                    {
                        _pendingChanges.Add(item);
                    }
                    else
                    {
                        _requiresFullRefresh = true;
                    }
                }

                ScheduleTimerLocked();
            }
        }

        private void ScheduleTimerLocked()
        {
            var now = DateTimeOffset.UtcNow;
            _firstEventUtc ??= now;

            var elapsed = now - _firstEventUtc.Value;
            var remainingMax = _maxDebounceWait - elapsed;
            var dueTime = remainingMax <= TimeSpan.Zero
                ? TimeSpan.Zero
                : (_debounceDelay < remainingMax ? _debounceDelay : remainingMax);

            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(OnDebounceElapsed, null, dueTime, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _debounceTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnDebounceElapsed(object? state)
        {
            DirectoryChangedEventDto? evt;
            lock (_batchLock)
            {
                if (_disposed || (_rawEventCount == 0 && !_overflowed && !_requiresFullRefresh))
                {
                    return;
                }

                evt = BuildEventAndResetLocked();
            }

            if (evt is not null)
            {
                try
                {
                    _onFlush(evt);
                }
                catch
                {
                    // Isolate subscriber errors so watcher background threads never crash the host.
                }
            }
        }

        private DirectoryChangedEventDto BuildEventAndResetLocked()
        {
            var evt = new DirectoryChangedEventDto
            {
                VolumeId = Address.VolumeId,
                Path = Address.Path,
                FolderId = Address.ToNodeId(),
                Changes = _pendingChanges.ToArray(),
                RawEventCount = _rawEventCount,
                Overflowed = _overflowed,
                RequiresFullRefresh = _requiresFullRefresh || _overflowed,
                EmittedAtUtc = DateTimeOffset.UtcNow,
            };

            _pendingChanges.Clear();
            _seenKeys.Clear();
            _firstEventUtc = null;
            _rawEventCount = 0;
            _overflowed = false;
            _requiresFullRefresh = false;

            return evt;
        }

        private static string ExtractDirectChildName(string rawName)
        {
            var trimmed = rawName.Trim();
            var slashIdx = trimmed.LastIndexOfAny(['\\', '/']);
            return slashIdx >= 0 ? trimmed[(slashIdx + 1)..] : trimmed;
        }

        public void Dispose()
        {
            Timer? timerToDispose;
            lock (_batchLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                timerToDispose = _debounceTimer;
                _debounceTimer = null;
                _pendingChanges.Clear();
                _seenKeys.Clear();
                _rawEventCount = 0;
            }

            try
            {
                _watcher.EnableRaisingEvents = false;
            }
            catch
            {
                // Ignore if already disposed or directory is gone.
            }

            _watcher.Created -= OnCreated;
            _watcher.Deleted -= OnDeleted;
            _watcher.Changed -= OnChanged;
            _watcher.Renamed -= OnRenamed;
            _watcher.Error -= OnError;
            _watcher.Dispose();
            timerToDispose?.Dispose();
        }
    }
}
