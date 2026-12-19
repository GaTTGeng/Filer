using System.Text.Json;
using System.Text.Json.Serialization;
using Filer.Host.Storage;

namespace Filer.Host.Config;

/// <summary>
/// Manages versioned JSON persistence of Filer application configuration, user preferences,
/// saved NFS mounts, favorites/recents path indexes, session tabs, window bounds, and
/// DPAPI-encrypted credentials under %LOCALAPPDATA%\Filer\config.json.
/// </summary>
public sealed class AppConfigStore
{
    private static readonly JsonSerializerOptions FileJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private static readonly HashSet<string> ValidViewModes = new(StringComparer.Ordinal)
    {
        "icons", "list", "columns", "gallery",
    };

    private static readonly HashSet<string> ValidSortFields = new(StringComparer.Ordinal)
    {
        "name", "modifiedAt", "size", "kind",
    };

    private static readonly HashSet<string> ValidSortDirections = new(StringComparer.Ordinal)
    {
        "asc", "desc",
    };

    private static readonly HashSet<string> ValidTabTypes = new(StringComparer.Ordinal)
    {
        "folder", "recents", "favorites", "trash",
    };

    private readonly object _gate = new();
    private readonly string? _configFilePath;
    private readonly ISecretProtector _secretProtector;

    private AppConfigDocument _document;
    private bool _recoveredFromCorruption;
    private string? _backupFilePath;
    private string? _warningMessage;

    public static string DefaultConfigDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Filer");

    public static string DefaultConfigFilePath =>
        Path.Combine(DefaultConfigDirectory, "config.json");

    public string? ConfigFilePath => _configFilePath;
    public bool IsPersistent => !string.IsNullOrWhiteSpace(_configFilePath);

    public AppConfigStore(string? configFilePath = null, ISecretProtector? secretProtector = null)
        : this(configFilePath ?? DefaultConfigFilePath, persistToDisk: true, secretProtector)
    {
    }

    private AppConfigStore(string? configFilePath, bool persistToDisk, ISecretProtector? secretProtector)
    {
        _configFilePath = persistToDisk ? configFilePath : null;
        _secretProtector = secretProtector ?? SecretProtectorFactory.CreateDefault();
        _document = new AppConfigDocument();

        if (persistToDisk)
        {
            LoadOrRecover();
        }
    }

    /// <summary>
    /// Creates an in-memory configuration store that never reads or writes the local filesystem.
    /// Useful for isolated unit tests and headless bridge instances.
    /// </summary>
    public static AppConfigStore CreateInMemory(ISecretProtector? secretProtector = null) =>
        new(configFilePath: null, persistToDisk: false, secretProtector);

    public AppConfigSnapshotDto GetSnapshot()
    {
        lock (_gate)
        {
            using var _ = AcquireCrossProcessLock();
            ReloadLatestFromDiskUnsafe();
            return ToSnapshotUnsafe(_document);
        }
    }

    public event EventHandler<UiPreferencesDto>? UiPreferencesUpdated;

    public UiPreferencesDto UpdateUiPreferences(UiPreferencesPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);

        var updated = MutateAndSave(doc =>
        {
            var current = doc.Ui;
            var merged = SanitizeUiPreferences(new UiPreferencesDto
            {
                ViewMode = patch.ViewMode ?? current.ViewMode,
                SortField = patch.SortField ?? current.SortField,
                SortDirection = patch.SortDirection ?? current.SortDirection,
                AppearanceTheme = ValidTheme(patch.AppearanceTheme) ?? (patch.DarkMode switch
                {
                    true => "dark",
                    false => "light",
                    null => current.AppearanceTheme,
                }),
                UiDensity = ValidDensity(patch.UiDensity) ?? current.UiDensity,
                SidebarCollapsed = patch.SidebarCollapsed ?? current.SidebarCollapsed,
                SidebarSections = patch.SidebarSections ?? current.SidebarSections,
                InspectorOpen = patch.InspectorOpen ?? current.InspectorOpen,
                ShowJunctions = patch.ShowJunctions ?? current.ShowJunctions,
                ShowHiddenFiles = patch.ShowHiddenFiles ?? current.ShowHiddenFiles,
                RestoreTabsOnStartup = patch.RestoreTabsOnStartup ?? current.RestoreTabsOnStartup,
                RememberWindowBounds = patch.RememberWindowBounds ?? current.RememberWindowBounds,
                Tray = TrayPreferencesDto.Merge(current.Tray, patch.Tray),
            });

            return (doc with { Ui = merged }, true, merged);
        });

        UiPreferencesUpdated?.Invoke(this, updated);
        return updated;
    }

    public UpdatePreferencesDto UpdateUpdatePreferences(UpdatePreferencesPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);

        return MutateAndSave(doc =>
        {
            var current = doc.Updates ?? new UpdatePreferencesDto();
            var skippedVersion = patch.ClearSkippedVersion == true
                ? null
                : patch.SkippedVersion is not null
                    ? (string.IsNullOrWhiteSpace(patch.SkippedVersion) ? null : patch.SkippedVersion.Trim())
                    : current.SkippedVersion;

            var enabled = patch.PreviewEnabled ?? current.PreviewEnabled;
            var changed = enabled != current.PreviewEnabled;
            var merged = SanitizeUpdatePreferences(current with
            {
                AutoCheckOnStartup = patch.AutoCheckOnStartup ?? current.AutoCheckOnStartup,
                PreviewEnabled = enabled,
                StableReturnAfterUtc = enabled ? null : changed ? DateTimeOffset.UtcNow : current.StableReturnAfterUtc,
                StableInstallTarget = changed ? null : current.StableInstallTarget,
                LastCheckedAtUtc = patch.LastCheckedAtUtc ?? current.LastCheckedAtUtc,
                SkippedVersion = skippedVersion,
            });

            return (doc with { Updates = merged }, true, merged);
        });
    }

    // Manual installs do not pass through RecordChannelInstall. Only advance the
    // publication floor when the running preview itself was observed on a feed.
    internal UpdatePreferencesDto RecordUpdateCheck(
        DateTimeOffset checkedAtUtc, DateTimeOffset? runningPreviewAtUtc, long releaseId)
    {
        return MutateAndSave(doc =>
        {
            var next = doc.Updates with { LastCheckedAtUtc = checkedAtUtc };
            if (next.PreviewEnabled && runningPreviewAtUtc is { } published &&
                (next.PreviewPublishedAtUtc is null || published > next.PreviewPublishedAtUtc ||
                 (published == next.PreviewPublishedAtUtc && releaseId > next.PreviewReleaseId)))
            {
                next = next with { PreviewPublishedAtUtc = published, PreviewReleaseId = releaseId };
            }
            return (doc with { Updates = next }, next != doc.Updates, next);
        });
    }

    // Installed version and publication order come from the host, never from RPC parameters.
    internal void RecordChannelInstall(string version, DateTimeOffset? previewPublishedAtUtc, long releaseId)
    {
        MutateAndSave(doc =>
        {
            var current = doc.Updates;
            var next = current.PreviewEnabled
                ? current with { PreviewPublishedAtUtc = previewPublishedAtUtc, PreviewReleaseId = releaseId }
                : current with { StableInstallTarget = version };
            return (doc with { Updates = next }, next != current, true);
        });
    }

    internal void ConfirmStableInstall(string currentVersion)
    {
        MutateAndSave(doc =>
        {
            var current = doc.Updates;
            if (current.StableReturnAfterUtc is null || current.StableInstallTarget != currentVersion)
            {
                return (doc, false, false);
            }

            var next = current with { StableReturnAfterUtc = null, StableInstallTarget = null };
            return (doc with { Updates = next }, true, true);
        });
    }

    public CloudGatewayPreferencesDto UpdateCloudGatewayPreferences(CloudGatewayPreferencesPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);

        return MutateAndSave(doc =>
        {
            var current = doc.CloudGateway ?? new CloudGatewayPreferencesDto();
            var customBinaryPath = patch.ClearCustomBinaryPath == true
                ? null
                : patch.CustomBinaryPath is not null
                    ? (string.IsNullOrWhiteSpace(patch.CustomBinaryPath) ? null : patch.CustomBinaryPath.Trim())
                    : current.CustomBinaryPath;

            var merged = SanitizeCloudGatewayPreferences(new CloudGatewayPreferencesDto
            {
                AutoStart = patch.AutoStart ?? current.AutoStart,
                Port = patch.Port ?? current.Port,
                CustomBinaryPath = customBinaryPath,
            });

            return (doc with { CloudGateway = merged }, true, merged);
        });
    }

    public IReadOnlyList<SavedNfsMountDto> UpsertSavedNfsMount(
        SavedNfsMountDto mount,
        bool preserveSavedConfig = false)
    {
        ArgumentNullException.ThrowIfNull(mount);
        var sanitized = SanitizeSavedNfsMount(mount)
            ?? throw new ArgumentException("Invalid NFS mount configuration.", nameof(mount));

        return MutateAndSave(doc =>
        {
            var list = doc.SavedNfsMounts.ToList();
            var index = list.FindIndex(m => string.Equals(m.VolumeId, sanitized.VolumeId, StringComparison.Ordinal));
            if (index < 0)
            {
                list.Add(sanitized);
            }
            else
            {
                // A live session can reconnect with its old settings after the user
                // has saved different ones for the next mount.
                list[index] = preserveSavedConfig
                    ? list[index] with { AutoMount = sanitized.AutoMount, LastMountedAtUtc = sanitized.LastMountedAtUtc }
                    : sanitized;
            }

            var nextDoc = doc with { SavedNfsMounts = list };
            return (nextDoc, true, nextDoc.SavedNfsMounts);
        });
    }

    public bool SetSavedNfsAutoMount(string volumeId, bool autoMount)
    {
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return false;
        }

        var normalizedId = volumeId.Trim();
        return MutateAndSave(doc =>
        {
            var found = false;
            var updated = new List<SavedNfsMountDto>(doc.SavedNfsMounts.Count);
            foreach (var item in doc.SavedNfsMounts)
            {
                if (string.Equals(item.VolumeId, normalizedId, StringComparison.Ordinal))
                {
                    found = true;
                    updated.Add(item with { AutoMount = autoMount });
                }
                else
                {
                    updated.Add(item);
                }
            }

            if (!found)
            {
                return (doc, false, false);
            }

            return (doc with { SavedNfsMounts = updated }, true, true);
        });
    }

    public bool RemoveSavedNfsMount(string volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return false;
        }

        var normalizedId = volumeId.Trim();
        return MutateAndSave(doc =>
        {
            var next = doc.SavedNfsMounts
                .Where(m => !string.Equals(m.VolumeId, normalizedId, StringComparison.Ordinal))
                .ToList();

            if (next.Count == doc.SavedNfsMounts.Count)
            {
                return (doc, false, false);
            }

            return (doc with { SavedNfsMounts = next }, true, true);
        });
    }

    public IReadOnlyList<SavedCloudMountDto> UpsertSavedCloudMount(SavedCloudMountDto mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        var sanitized = SanitizeSavedCloudMount(mount)
            ?? throw new ArgumentException("Invalid Cloud mount configuration.", nameof(mount));

        return MutateAndSave(doc =>
        {
            var list = (doc.SavedCloudMounts ?? Array.Empty<SavedCloudMountDto>())
                .Where(m => !string.Equals(m.VolumeId, sanitized.VolumeId, StringComparison.Ordinal))
                .ToList();
            list.Add(sanitized);

            var nextDoc = doc with { SavedCloudMounts = list };
            return (nextDoc, true, nextDoc.SavedCloudMounts);
        });
    }

    public bool SetSavedCloudAutoMount(string volumeId, bool autoMount)
    {
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return false;
        }

        var normalizedId = volumeId.Trim();
        return MutateAndSave(doc =>
        {
            var current = doc.SavedCloudMounts ?? Array.Empty<SavedCloudMountDto>();
            var found = false;
            var updated = new List<SavedCloudMountDto>(current.Count);
            foreach (var item in current)
            {
                if (string.Equals(item.VolumeId, normalizedId, StringComparison.Ordinal))
                {
                    found = true;
                    updated.Add(item with { AutoMount = autoMount });
                }
                else
                {
                    updated.Add(item);
                }
            }

            if (!found)
            {
                return (doc, false, false);
            }

            return (doc with { SavedCloudMounts = updated }, true, true);
        });
    }

    public bool RemoveSavedCloudMount(string volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return false;
        }

        var normalizedId = volumeId.Trim();
        return MutateAndSave(doc =>
        {
            var current = doc.SavedCloudMounts ?? Array.Empty<SavedCloudMountDto>();
            var next = current
                .Where(m => !string.Equals(m.VolumeId, normalizedId, StringComparison.Ordinal))
                .ToList();

            if (next.Count == current.Count)
            {
                return (doc, false, false);
            }

            return (doc with { SavedCloudMounts = next }, true, true);
        });
    }

    public IReadOnlyList<PersistedPathEntryDto> SetFavorites(IEnumerable<PersistedPathEntryDto> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sanitized = SanitizePathEntries(entries, AppConfigSchema.MaxFavoritesCount);

        return MutateAndSave(doc => (doc with { Favorites = sanitized }, true, sanitized));
    }

    public IReadOnlyList<PersistedPathEntryDto> SetRecents(IEnumerable<PersistedPathEntryDto> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sanitized = SanitizePathEntries(entries, AppConfigSchema.MaxRecentsCount);

        return MutateAndSave(doc => (doc with { Recents = sanitized }, true, sanitized));
    }

    public SessionStateDto UpdateSession(SessionStateDto session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var sanitized = SanitizeSession(session);

        return MutateAndSave(doc => (doc with { Session = sanitized }, true, sanitized));
    }

    public WindowBoundsDto? UpdateWindowBounds(WindowBoundsDto? bounds)
    {
        var sanitized = SanitizeWindowBounds(bounds);

        return MutateAndSave(doc => (doc with { WindowBounds = sanitized }, true, sanitized));
    }

    public CredentialSummaryDto SetCredential(string key, string plaintextSecret, string? label = null)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Credential key must not be empty.", nameof(key));
        }

        ArgumentNullException.ThrowIfNull(plaintextSecret);

        var normalizedKey = key.Trim();
        var protectedValue = _secretProtector.Protect(plaintextSecret);
        var now = DateTimeOffset.UtcNow;
        var record = new ProtectedCredentialRecord
        {
            Ciphertext = protectedValue,
            Scheme = _secretProtector.Scheme,
            Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
            UpdatedAtUtc = now,
        };

        return MutateAndSave(doc =>
        {
            var next = new Dictionary<string, ProtectedCredentialRecord>(doc.Credentials, StringComparer.Ordinal)
            {
                [normalizedKey] = record,
            };

            var summary = new CredentialSummaryDto
            {
                Key = normalizedKey,
                Label = record.Label,
                Scheme = record.Scheme,
                UpdatedAtUtc = record.UpdatedAtUtc,
            };

            return (doc with { Credentials = next }, true, summary);
        });
    }

    public bool TryGetCredential(string key, out string? plaintextSecret)
    {
        plaintextSecret = null;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        ProtectedCredentialRecord? record;
        lock (_gate)
        {
            using var _ = AcquireCrossProcessLock();
            ReloadLatestFromDiskUnsafe();
            if (!_document.Credentials.TryGetValue(key.Trim(), out record))
            {
                return false;
            }
        }

        if (record is null || string.IsNullOrWhiteSpace(record.Ciphertext))
        {
            return false;
        }

        try
        {
            plaintextSecret = _secretProtector.Unprotect(record.Ciphertext);
            return true;
        }
        catch
        {
            plaintextSecret = null;
            return false;
        }
    }

    public bool HasCredential(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_gate)
        {
            using var _ = AcquireCrossProcessLock();
            ReloadLatestFromDiskUnsafe();
            return _document.Credentials.ContainsKey(key.Trim());
        }
    }

    public bool DeleteCredential(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var normalizedKey = key.Trim();
        return MutateAndSave(doc =>
        {
            if (!doc.Credentials.ContainsKey(normalizedKey))
            {
                return (doc, false, false);
            }

            var next = new Dictionary<string, ProtectedCredentialRecord>(doc.Credentials, StringComparer.Ordinal);
            next.Remove(normalizedKey);
            return (doc with { Credentials = next }, true, true);
        });
    }

    private TResult MutateAndSave<TResult>(
        Func<AppConfigDocument, (AppConfigDocument Next, bool Changed, TResult Result)> mutator)
    {
        lock (_gate)
        {
            using var _ = AcquireCrossProcessLock();
            ReloadLatestFromDiskUnsafe();

            var (next, changed, result) = mutator(_document);
            if (changed)
            {
                _document = next;
                SaveUnsafe();
            }

            return result;
        }
    }

    private void LoadOrRecover()
    {
        if (string.IsNullOrWhiteSpace(_configFilePath))
        {
            _document = new AppConfigDocument();
            return;
        }

        lock (_gate)
        {
            using var _ = AcquireCrossProcessLock();
            if (!File.Exists(_configFilePath))
            {
                _document = new AppConfigDocument();
                return;
            }

            try
            {
                var rawJson = File.ReadAllText(_configFilePath);
                var parsed = ParseAndValidateConfigDocument(rawJson);
                _document = SanitizeDocument(parsed);
            }
            catch (Exception ex)
            {
                var backupPath = TryBackupCorruptFile(_configFilePath);
                _document = new AppConfigDocument();
                _recoveredFromCorruption = true;
                _backupFilePath = backupPath;
                _warningMessage = backupPath is not null
                    ? $"检测到配置文件损坏（{ex.Message}），已备份至 {Path.GetFileName(backupPath)} 并恢复默认配置。"
                    : $"检测到配置文件损坏（{ex.Message}），已回退至默认配置。";

                try
                {
                    SaveUnsafe();
                }
                catch
                {
                    // Never crash startup even if config directory is temporarily read-only.
                }
            }
        }
    }

    private void ReloadLatestFromDiskUnsafe()
    {
        if (string.IsNullOrWhiteSpace(_configFilePath) || !File.Exists(_configFilePath))
        {
            return;
        }

        try
        {
            var rawJson = File.ReadAllText(_configFilePath);
            var parsed = ParseAndValidateConfigDocument(rawJson);
            _document = SanitizeDocument(parsed);
        }
        catch
        {
            // Keep the last known valid in-memory document if another process is mid-transition or file is unreadable.
        }
    }

    private static AppConfigDocument ParseAndValidateConfigDocument(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            throw new JsonException("Configuration file is empty.");
        }

        using (var jsonDoc = JsonDocument.Parse(rawJson))
        {
            if (jsonDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Configuration root must be a JSON object.");
            }

            if (!jsonDoc.RootElement.TryGetProperty("schemaVersion", out var versionProp) ||
                versionProp.ValueKind != JsonValueKind.Number ||
                !versionProp.TryGetInt32(out var version) ||
                version < 1 ||
                version > AppConfigSchema.CurrentVersion)
            {
                throw new JsonException(
                    $"Unsupported or missing configuration schemaVersion (expected 1..{AppConfigSchema.CurrentVersion}).");
            }
        }

        return JsonSerializer.Deserialize<AppConfigDocument>(rawJson, FileJsonOptions)
            ?? throw new JsonException("Deserialized configuration document was null.");
    }

    private IDisposable? AcquireCrossProcessLock()
    {
        if (string.IsNullOrWhiteSpace(_configFilePath))
        {
            return null;
        }

        try
        {
            var directory = Path.GetDirectoryName(_configFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var lockPath = $"{_configFilePath}.lock";
            var deadline = Environment.TickCount64 + 2000;
            while (true)
            {
                try
                {
                    return new FileStream(
                        lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None);
                }
                catch (IOException) when (Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(15);
                }
            }
        }
        catch
        {
            // Fall back to in-process synchronization if lock file cannot be created (e.g., read-only directory).
            return null;
        }
    }

    private static string? TryBackupCorruptFile(string configPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(configPath);
            var fileName = Path.GetFileName(configPath);
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            var backupPath = Path.Combine(directory, $"{fileName}.corrupt.{stamp}.bak");
            var suffix = 1;
            while (File.Exists(backupPath))
            {
                backupPath = Path.Combine(directory, $"{fileName}.corrupt.{stamp}.{suffix++}.bak");
            }

            File.Copy(configPath, backupPath, overwrite: false);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }

    private void SaveUnsafe()
    {
        if (string.IsNullOrWhiteSpace(_configFilePath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(_configFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{_configFilePath}.tmp.{Guid.NewGuid():N}";
        var json = JsonSerializer.Serialize(_document, FileJsonOptions);
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _configFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort temp file cleanup.
                }
            }
        }
    }

    private AppConfigSnapshotDto ToSnapshotUnsafe(AppConfigDocument doc)
    {
        var credentialSummaries = doc.Credentials
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new CredentialSummaryDto
            {
                Key = kv.Key,
                Label = kv.Value.Label,
                Scheme = kv.Value.Scheme,
                UpdatedAtUtc = kv.Value.UpdatedAtUtc,
            })
            .ToArray();

        return new AppConfigSnapshotDto
        {
            SchemaVersion = doc.SchemaVersion,
            Ui = doc.Ui,
            Updates = doc.Updates ?? new UpdatePreferencesDto(),
            CloudGateway = doc.CloudGateway ?? new CloudGatewayPreferencesDto(),
            SavedNfsMounts = doc.SavedNfsMounts,
            SavedCloudMounts = doc.SavedCloudMounts ?? Array.Empty<SavedCloudMountDto>(),
            Favorites = doc.Favorites,
            Recents = doc.Recents,
            Session = doc.Session,
            WindowBounds = doc.WindowBounds,
            Credentials = credentialSummaries,
            RecoveredFromCorruption = _recoveredFromCorruption,
            BackupFilePath = _backupFilePath,
            WarningMessage = _warningMessage,
        };
    }

    private static AppConfigDocument SanitizeDocument(AppConfigDocument doc)
    {
        var savedMounts = (doc.SavedNfsMounts ?? Array.Empty<SavedNfsMountDto>())
            .Select(SanitizeSavedNfsMount)
            .Where(m => m is not null)
            .Select(m => m!)
            .GroupBy(m => m.VolumeId, StringComparer.Ordinal)
            .Select(g => g.Last())
            .ToArray();

        var savedCloudMounts = (doc.SavedCloudMounts ?? Array.Empty<SavedCloudMountDto>())
            .Select(SanitizeSavedCloudMount)
            .Where(m => m is not null)
            .Select(m => m!)
            .GroupBy(m => m.VolumeId, StringComparer.Ordinal)
            .Select(g => g.Last())
            .ToArray();

        var credentials = new Dictionary<string, ProtectedCredentialRecord>(StringComparer.Ordinal);
        if (doc.Credentials is not null)
        {
            foreach (var (key, record) in doc.Credentials)
            {
                if (string.IsNullOrWhiteSpace(key) ||
                    record is null ||
                    string.IsNullOrWhiteSpace(record.Ciphertext))
                {
                    continue;
                }

                credentials[key.Trim()] = record;
            }
        }

        return new AppConfigDocument
        {
            SchemaVersion = AppConfigSchema.CurrentVersion,
            Ui = SanitizeUiPreferences(doc.Ui),
            Updates = SanitizeUpdatePreferences(doc.Updates),
            CloudGateway = SanitizeCloudGatewayPreferences(doc.CloudGateway),
            SavedNfsMounts = savedMounts,
            SavedCloudMounts = savedCloudMounts,
            Favorites = SanitizePathEntries(doc.Favorites ?? Array.Empty<PersistedPathEntryDto>(), AppConfigSchema.MaxFavoritesCount),
            Recents = SanitizePathEntries(doc.Recents ?? Array.Empty<PersistedPathEntryDto>(), AppConfigSchema.MaxRecentsCount),
            Session = SanitizeSession(doc.Session),
            WindowBounds = SanitizeWindowBounds(doc.WindowBounds),
            Credentials = credentials,
        };
    }

    private static UpdatePreferencesDto SanitizeUpdatePreferences(UpdatePreferencesDto? updates)
    {
        if (updates is null)
        {
            return new UpdatePreferencesDto();
        }

        var skipped = string.IsNullOrWhiteSpace(updates.SkippedVersion)
            ? null
            : updates.SkippedVersion.Trim();
        if (skipped is not null && skipped.Length > 64)
        {
            skipped = skipped[..64];
        }

        return updates with
        {
            StableReturnAfterUtc = updates.PreviewEnabled ? null : updates.StableReturnAfterUtc,
            StableInstallTarget = updates.PreviewEnabled || updates.StableReturnAfterUtc is null
                ? null : updates.StableInstallTarget,
            SkippedVersion = skipped,
        };
    }

    private static CloudGatewayPreferencesDto SanitizeCloudGatewayPreferences(CloudGatewayPreferencesDto? prefs)
    {
        if (prefs is null)
        {
            return new CloudGatewayPreferencesDto();
        }

        var port = prefs.Port is >= 1024 and <= 65535 ? prefs.Port : 15244;
        var customPath = string.IsNullOrWhiteSpace(prefs.CustomBinaryPath)
            ? null
            : prefs.CustomBinaryPath.Trim();
        if (customPath is not null && customPath.Length > 1024)
        {
            customPath = customPath[..1024];
        }

        return new CloudGatewayPreferencesDto
        {
            AutoStart = prefs.AutoStart,
            Port = port,
            CustomBinaryPath = customPath,
        };
    }

    private static string? ValidTheme(string? theme) => theme is "light" or "dark" or "glass" ? theme : null;

    private static string? ValidDensity(string? density) => density is "comfortable" or "compact" ? density : null;

    private static UiPreferencesDto SanitizeUiPreferences(UiPreferencesDto? ui)
    {
        ui ??= new UiPreferencesDto();
        var theme = ValidTheme(ui.AppearanceTheme) ?? (ui.DarkMode ? "dark" : null);
        return new UiPreferencesDto
        {
            ViewMode = ValidViewModes.Contains(ui.ViewMode ?? string.Empty) ? ui.ViewMode! : "list",
            SortField = ValidSortFields.Contains(ui.SortField ?? string.Empty) ? ui.SortField! : "name",
            SortDirection = ValidSortDirections.Contains(ui.SortDirection ?? string.Empty) ? ui.SortDirection! : "asc",
            AppearanceTheme = theme,
            UiDensity = ValidDensity(ui.UiDensity),
            DarkMode = theme == "dark",
            SidebarCollapsed = ui.SidebarCollapsed,
            SidebarSections = ui.SidebarSections ?? new SidebarSectionCollapsedDto(),
            InspectorOpen = ui.InspectorOpen,
            ShowJunctions = ui.ShowJunctions,
            ShowHiddenFiles = ui.ShowHiddenFiles,
            RestoreTabsOnStartup = ui.RestoreTabsOnStartup,
            RememberWindowBounds = ui.RememberWindowBounds,
            Tray = TrayPreferencesDto.Merge(ui.Tray, null),
        };
    }

    private static SavedNfsMountDto? SanitizeSavedNfsMount(SavedNfsMountDto? mount)
    {
        if (mount is null || mount.Config is null || string.IsNullOrWhiteSpace(mount.Config.Host))
        {
            return null;
        }

        var volumeId = string.IsNullOrWhiteSpace(mount.VolumeId)
            ? string.Empty
            : mount.VolumeId.Trim();
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return null;
        }

        var exportPath = string.IsNullOrWhiteSpace(mount.Config.ExportPath)
            ? StoragePath.Root
            : StoragePath.NormalizePosix(mount.Config.ExportPath);

        var normalizedConfig = mount.Config with
        {
            Host = mount.Config.Host.Trim(),
            Port = mount.Config.Port is > 0 and <= 65535 ? mount.Config.Port : 2049,
            PortmapPort = mount.Config.PortmapPort is > 0 and <= 65535 ? mount.Config.PortmapPort : 111,
            ExportPath = exportPath,
            Protocol = string.IsNullOrWhiteSpace(mount.Config.Protocol) ? "NFSv3 (TCP)" : mount.Config.Protocol.Trim(),
            AuthMode = string.IsNullOrWhiteSpace(mount.Config.AuthMode) ? "AUTH_SYS" : mount.Config.AuthMode.Trim(),
        };

        var displayName = string.IsNullOrWhiteSpace(mount.DisplayName)
            ? $"{normalizedConfig.Host}:{normalizedConfig.ExportPath}"
            : mount.DisplayName.Trim();

        return new SavedNfsMountDto
        {
            VolumeId = volumeId,
            DisplayName = displayName,
            Config = normalizedConfig,
            AutoMount = mount.AutoMount,
            CredentialKey = string.IsNullOrWhiteSpace(mount.CredentialKey) ? null : mount.CredentialKey.Trim(),
            LastMountedAtUtc = mount.LastMountedAtUtc,
        };
    }

    private static SavedCloudMountDto? SanitizeSavedCloudMount(SavedCloudMountDto? mount)
    {
        if (mount is null || mount.Config is null)
        {
            return null;
        }

        var volumeId = string.IsNullOrWhiteSpace(mount.VolumeId)
            ? string.Empty
            : mount.VolumeId.Trim();
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return null;
        }

        var provider = string.IsNullOrWhiteSpace(mount.Config.Provider)
            ? "WebDAV"
            : mount.Config.Provider.Trim();

        string rootPath;
        try
        {
            rootPath = string.IsNullOrWhiteSpace(mount.Config.BucketOrRoot)
                ? StoragePath.Root
                : StoragePath.Normalize(mount.Config.BucketOrRoot);
        }
        catch
        {
            rootPath = StoragePath.Root;
        }

        var normalizedConfig = mount.Config with
        {
            Provider = provider,
            Endpoint = string.IsNullOrWhiteSpace(mount.Config.Endpoint) ? string.Empty : mount.Config.Endpoint.Trim().TrimEnd('/'),
            BucketOrRoot = rootPath,
            Account = string.IsNullOrWhiteSpace(mount.Config.Account) ? string.Empty : mount.Config.Account.Trim(),
            SyncMode = string.IsNullOrWhiteSpace(mount.Config.SyncMode) ? "直连挂载" : mount.Config.SyncMode.Trim(),
            ReadOnly = mount.Config.ReadOnly,
            AllowInsecureTls = mount.Config.AllowInsecureTls,
        };

        var displayName = string.IsNullOrWhiteSpace(mount.DisplayName)
            ? provider
            : mount.DisplayName.Trim();

        return new SavedCloudMountDto
        {
            VolumeId = volumeId,
            DisplayName = displayName,
            Config = normalizedConfig,
            AutoMount = mount.AutoMount,
            CredentialKey = string.IsNullOrWhiteSpace(mount.CredentialKey) ? null : mount.CredentialKey.Trim(),
            LastMountedAtUtc = mount.LastMountedAtUtc,
        };
    }

    private static IReadOnlyList<PersistedPathEntryDto> SanitizePathEntries(
        IEnumerable<PersistedPathEntryDto> entries,
        int maxCount)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PersistedPathEntryDto>();

        foreach (var entry in entries)
        {
            if (result.Count >= maxCount)
            {
                break;
            }

            if (entry is null || string.IsNullOrWhiteSpace(entry.VolumeId))
            {
                continue;
            }

            var volumeId = entry.VolumeId.Trim();
            string normalizedPath;
            try
            {
                normalizedPath = volumeId.StartsWith("vol-nfs-", StringComparison.OrdinalIgnoreCase)
                    ? StoragePath.NormalizePosix(entry.Path)
                    : StoragePath.Normalize(entry.Path);
            }
            catch
            {
                continue;
            }

            var dedupeKey = $"{volumeId}|{normalizedPath}";
            if (!seen.Add(dedupeKey))
            {
                continue;
            }

            result.Add(new PersistedPathEntryDto
            {
                VolumeId = volumeId,
                Path = normalizedPath,
                DisplayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? null : entry.DisplayName.Trim(),
                Kind = entry.Kind,
                UpdatedAtUtc = entry.UpdatedAtUtc == default ? DateTimeOffset.UtcNow : entry.UpdatedAtUtc,
            });
        }

        return result;
    }

    private static SessionStateDto SanitizeSession(SessionStateDto? session)
    {
        if (session?.Tabs is null || session.Tabs.Count == 0)
        {
            return new SessionStateDto();
        }

        var tabs = new List<PersistedTabDto>();
        foreach (var tab in session.Tabs)
        {
            if (tabs.Count >= AppConfigSchema.MaxSavedTabsCount)
            {
                break;
            }

            if (tab is null || string.IsNullOrWhiteSpace(tab.Type))
            {
                continue;
            }

            var type = tab.Type.Trim();
            if (!ValidTabTypes.Contains(type))
            {
                continue;
            }

            if (string.Equals(type, "folder", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(tab.VolumeId))
                {
                    continue;
                }

                var volumeId = tab.VolumeId.Trim();
                string normalizedPath;
                try
                {
                    normalizedPath = volumeId.StartsWith("vol-nfs-", StringComparison.OrdinalIgnoreCase)
                        ? StoragePath.NormalizePosix(tab.Path)
                        : StoragePath.Normalize(tab.Path);
                }
                catch
                {
                    normalizedPath = StoragePath.Root;
                }

                tabs.Add(new PersistedTabDto
                {
                    Type = "folder",
                    VolumeId = volumeId,
                    Path = normalizedPath,
                });
            }
            else
            {
                tabs.Add(new PersistedTabDto { Type = type });
            }
        }

        var activeIndex = tabs.Count == 0
            ? 0
            : Math.Clamp(session.ActiveTabIndex, 0, tabs.Count - 1);

        return new SessionStateDto
        {
            Tabs = tabs,
            ActiveTabIndex = activeIndex,
        };
    }

    private static WindowBoundsDto? SanitizeWindowBounds(WindowBoundsDto? bounds)
    {
        if (bounds is null)
        {
            return null;
        }

        if (!double.IsFinite(bounds.Left) ||
            !double.IsFinite(bounds.Top) ||
            !double.IsFinite(bounds.Width) ||
            !double.IsFinite(bounds.Height) ||
            bounds.Width < 400 ||
            bounds.Height < 300)
        {
            return null;
        }

        return bounds;
    }
}
