using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Xunit;

namespace Filer.Host.Tests;

public sealed class AppConfigStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public AppConfigStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"filer-config-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "config.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore best-effort temp cleanup failures.
        }
    }

    [Fact]
    public void TrayPreferences_OldConfigDefaultsAndTraySettingsSurviveRestart()
    {
        File.WriteAllText(_configPath, """{"schemaVersion":1,"ui":{"darkMode":true}}""");
        var store = new AppConfigStore(_configPath);
        Assert.True(store.GetSnapshot().Ui.Tray.ShowTrayIcon);
        Assert.False(store.GetSnapshot().Ui.Tray.LaunchAtStartup);
        store.UpdateUiPreferences(new UiPreferencesPatchDto
        {
            Tray = new()
            {
                CloseAction = "ask",
                TrayClickAction = "new_tab",
                StartMinimizedToTray = true,
                KeepMountsAliveInTray = false,
            },
        });
        store.UpdateUiPreferences(new UiPreferencesPatchDto { SidebarCollapsed = true });
        var snapshot = new AppConfigStore(_configPath).GetSnapshot();
        Assert.Equal("ask", snapshot.Ui.Tray.CloseAction);
        Assert.Equal("new_tab", snapshot.Ui.Tray.TrayClickAction);
        Assert.True(snapshot.Ui.Tray.StartMinimizedToTray);
        Assert.False(snapshot.Ui.Tray.KeepMountsAliveInTray);
        Assert.True(snapshot.Ui.SidebarCollapsed);
    }

    [Fact]
    public void Appearance_PreservesGlassAndDensityAcrossLegacyConfigPatchesAndRestarts()
    {
        File.WriteAllText(_configPath, """{ "schemaVersion": 1, "ui": { "darkMode": true } }""");
        var store = new AppConfigStore(_configPath);
        Assert.Equal("dark", store.GetSnapshot().Ui.AppearanceTheme);
        Assert.Null(store.GetSnapshot().Ui.UiDensity);

        var glass = store.UpdateUiPreferences(new UiPreferencesPatchDto
        {
            AppearanceTheme = "glass", DarkMode = true, UiDensity = "compact",
        });
        Assert.False(glass.DarkMode);
        store.UpdateUiPreferences(new UiPreferencesPatchDto { ShowHiddenFiles = true });
        store.UpdateUiPreferences(new UiPreferencesPatchDto { AppearanceTheme = "invalid", UiDensity = "invalid" });

        var restarted = new AppConfigStore(_configPath);
        var ui = restarted.GetSnapshot().Ui;
        Assert.Equal("glass", ui.AppearanceTheme);
        Assert.Equal("compact", ui.UiDensity);
        Assert.False(ui.DarkMode);
        Assert.True(ui.ShowHiddenFiles);

        var dark = restarted.UpdateUiPreferences(new UiPreferencesPatchDto { DarkMode = true });
        Assert.Equal("dark", dark.AppearanceTheme);
        Assert.True(dark.DarkMode);
        var light = restarted.UpdateUiPreferences(new UiPreferencesPatchDto { DarkMode = false });
        Assert.Equal("light", light.AppearanceTheme);
        Assert.Equal("compact", light.UiDensity);
    }

    [Fact]
    public void HiddenFiles_OptInSurvivesOtherPatchesAndRestart()
    {
        File.WriteAllText(_configPath, """{ "schemaVersion": 1, "ui": { "showJunctions": true } }""");
        var store = new AppConfigStore(_configPath);
        Assert.False(store.GetSnapshot().Ui.ShowHiddenFiles);

        store.UpdateUiPreferences(new UiPreferencesPatchDto { ShowHiddenFiles = true });
        store.UpdateUiPreferences(new UiPreferencesPatchDto { DarkMode = true });
        var restarted = new AppConfigStore(_configPath);
        Assert.True(restarted.GetSnapshot().Ui.ShowHiddenFiles);
        Assert.True(restarted.GetSnapshot().Ui.ShowJunctions);

        restarted.UpdateUiPreferences(new UiPreferencesPatchDto { ShowHiddenFiles = false });
        Assert.False(new AppConfigStore(_configPath).GetSnapshot().Ui.ShowHiddenFiles);
    }

    [Fact]
    public void ShowJunctions_DefaultsToFalse_AndPersistsAcrossUpdatesAndRestarts()
    {
        Assert.False(new AppConfigStore(_configPath).GetSnapshot().Ui.ShowJunctions);

        File.WriteAllText(_configPath, """{ "schemaVersion": 1, "ui": { "darkMode": true } }""");
        var store = new AppConfigStore(_configPath);
        Assert.True(store.GetSnapshot().Ui.DarkMode);
        Assert.False(store.GetSnapshot().Ui.ShowJunctions);

        store.UpdateUiPreferences(new UiPreferencesPatchDto { ShowJunctions = true });
        var restarted = new AppConfigStore(_configPath);
        Assert.True(restarted.GetSnapshot().Ui.ShowJunctions);
        restarted.UpdateUiPreferences(new UiPreferencesPatchDto { DarkMode = false });
        Assert.True(restarted.GetSnapshot().Ui.ShowJunctions);

        restarted.UpdateUiPreferences(new UiPreferencesPatchDto { ShowJunctions = false });
        Assert.False(new AppConfigStore(_configPath).GetSnapshot().Ui.ShowJunctions);
    }

    [Fact]
    public void UiPreferences_Session_WindowBounds_And_NfsMounts_PersistAcrossRestart()
    {
        var store1 = new AppConfigStore(_configPath);
        store1.UpdateUiPreferences(new UiPreferencesPatchDto
        {
            ViewMode = "columns",
            SortField = "modifiedAt",
            SortDirection = "desc",
            DarkMode = true,
            SidebarCollapsed = true,
            SidebarSections = new SidebarSectionCollapsedDto { Favorites = true, Nfs = true },
            InspectorOpen = false,
            RestoreTabsOnStartup = true,
            RememberWindowBounds = true,
        });

        store1.UpsertSavedNfsMount(new SavedNfsMountDto
        {
            VolumeId = "vol-nfs-nas1",
            DisplayName = "Studio NAS",
            Config = new NfsMountConfigDto
            {
                Host = "192.168.10.20",
                Port = 2049,
                PortmapPort = 111,
                ExportPath = "/srv/media",
                Protocol = "NFSv3 (TCP)",
                Uid = 1000,
                Gid = 1000,
                ReadOnly = false,
            },
            AutoMount = true,
            LastMountedAtUtc = DateTimeOffset.UtcNow,
        });

        store1.SetFavorites(
        [
            new PersistedPathEntryDto { VolumeId = "vol-local-c", Path = "/Users/dev/docs", DisplayName = "docs", Kind = FileKind.Folder },
            new PersistedPathEntryDto { VolumeId = "vol-local-c", Path = "/Users/dev/docs", DisplayName = "docs-dup", Kind = FileKind.Folder },
        ]);

        store1.SetRecents(
        [
            new PersistedPathEntryDto { VolumeId = "vol-local-c", Path = "/Users/dev/readme.md", DisplayName = "readme.md", Kind = FileKind.Document },
        ]);

        store1.UpdateSession(new SessionStateDto
        {
            Tabs =
            [
                new PersistedTabDto { Type = "folder", VolumeId = "vol-local-c", Path = "/Users/dev" },
                new PersistedTabDto { Type = "favorites" },
            ],
            ActiveTabIndex = 1,
        });

        store1.UpdateWindowBounds(new WindowBoundsDto
        {
            Left = 120,
            Top = 80,
            Width = 1440,
            Height = 900,
            IsMaximized = true,
        });

        // Simulate app restart by creating a fresh AppConfigStore on the same config file.
        var store2 = new AppConfigStore(_configPath);
        var snapshot = store2.GetSnapshot();

        Assert.Equal(AppConfigSchema.CurrentVersion, snapshot.SchemaVersion);
        Assert.False(snapshot.RecoveredFromCorruption);
        Assert.Equal("columns", snapshot.Ui.ViewMode);
        Assert.Equal("modifiedAt", snapshot.Ui.SortField);
        Assert.Equal("desc", snapshot.Ui.SortDirection);
        Assert.True(snapshot.Ui.DarkMode);
        Assert.True(snapshot.Ui.SidebarCollapsed);
        Assert.True(snapshot.Ui.SidebarSections.Favorites);
        Assert.True(snapshot.Ui.SidebarSections.Nfs);
        Assert.False(snapshot.Ui.InspectorOpen);
        Assert.True(snapshot.Ui.RestoreTabsOnStartup);
        Assert.True(snapshot.Ui.RememberWindowBounds);

        Assert.Single(snapshot.SavedNfsMounts);
        Assert.Equal("vol-nfs-nas1", snapshot.SavedNfsMounts[0].VolumeId);
        Assert.Equal("Studio NAS", snapshot.SavedNfsMounts[0].DisplayName);
        Assert.Equal("/srv/media", snapshot.SavedNfsMounts[0].Config.ExportPath);
        Assert.True(snapshot.SavedNfsMounts[0].AutoMount);

        Assert.Single(snapshot.Favorites);
        Assert.Equal("/Users/dev/docs", snapshot.Favorites[0].Path);

        Assert.Single(snapshot.Recents);
        Assert.Equal("/Users/dev/readme.md", snapshot.Recents[0].Path);

        Assert.Equal(2, snapshot.Session.Tabs.Count);
        Assert.Equal(1, snapshot.Session.ActiveTabIndex);

        Assert.NotNull(snapshot.WindowBounds);
        Assert.Equal(120, snapshot.WindowBounds!.Left);
        Assert.Equal(1440, snapshot.WindowBounds.Width);
        Assert.True(snapshot.WindowBounds.IsMaximized);
    }

    [Fact]
    public void CorruptJsonFile_BacksUpOldFile_AndFallsBackToDefaultsWithoutCrashing()
    {
        const string corruptContent = "{ \"schemaVersion\": 1, \"ui\": { broken json ...";
        File.WriteAllText(_configPath, corruptContent);

        var store = new AppConfigStore(_configPath);
        var snapshot = store.GetSnapshot();

        Assert.True(snapshot.RecoveredFromCorruption);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.BackupFilePath));
        Assert.True(File.Exists(snapshot.BackupFilePath));
        Assert.Equal(corruptContent, File.ReadAllText(snapshot.BackupFilePath!));

        // Clean defaults restored and persisted.
        Assert.Equal(AppConfigSchema.CurrentVersion, snapshot.SchemaVersion);
        Assert.Equal("list", snapshot.Ui.ViewMode);
        Assert.False(snapshot.Ui.DarkMode);
        Assert.True(snapshot.Ui.InspectorOpen);

        // Next restart reads the recovered clean file without corruption flag.
        var restarted = new AppConfigStore(_configPath);
        Assert.False(restarted.GetSnapshot().RecoveredFromCorruption);
    }

    [Fact]
    public void UnsupportedSchemaVersion_TriggersBackupAndCleanFallback()
    {
        File.WriteAllText(_configPath, """{ "schemaVersion": 999, "ui": { "darkMode": true } }""");

        var store = new AppConfigStore(_configPath);
        var snapshot = store.GetSnapshot();

        Assert.True(snapshot.RecoveredFromCorruption);
        Assert.NotNull(snapshot.BackupFilePath);
        Assert.True(File.Exists(snapshot.BackupFilePath!));
        Assert.Equal(AppConfigSchema.CurrentVersion, snapshot.SchemaVersion);
        Assert.False(snapshot.Ui.DarkMode);
    }

    [Fact]
    public void Credentials_AreStoredEncrypted_NeverPlaintextOnDisk_AndRoundTripAcrossRestart()
    {
        const string secretValue = "super-secret-kerberos-keytab-token-!@#";
        var protector = new AesGcmFallbackSecretProtector();

        var store1 = new AppConfigStore(_configPath, protector);
        var summary = store1.SetCredential("nfs:nas1:auth", secretValue, "NAS Auth");

        Assert.Equal("nfs:nas1:auth", summary.Key);
        Assert.Equal("NAS Auth", summary.Label);
        Assert.Equal(protector.Scheme, summary.Scheme);

        // Verify raw file on disk does NOT contain the plaintext secret.
        var rawFileText = File.ReadAllText(_configPath);
        Assert.DoesNotContain(secretValue, rawFileText, StringComparison.Ordinal);
        Assert.Contains("aesgcm:v1:", rawFileText, StringComparison.Ordinal);

        // Reload from disk and verify decryption succeeds.
        var store2 = new AppConfigStore(_configPath, protector);
        Assert.True(store2.HasCredential("nfs:nas1:auth"));
        Assert.True(store2.TryGetCredential("nfs:nas1:auth", out var decrypted));
        Assert.Equal(secretValue, decrypted);

        // Snapshot exposes only metadata, never secret material.
        var snapshotJson = JsonSerializer.Serialize(store2.GetSnapshot(), BridgeJsonOptions.Default);
        Assert.DoesNotContain(secretValue, snapshotJson, StringComparison.Ordinal);
        Assert.Single(store2.GetSnapshot().Credentials);

        // Delete credential works.
        Assert.True(store2.DeleteCredential("nfs:nas1:auth"));
        Assert.False(store2.HasCredential("nfs:nas1:auth"));
        Assert.False(store2.TryGetCredential("nfs:nas1:auth", out _));
    }

    [Fact]
    public void CorruptedCredentialCiphertext_ReturnsFalseGracefully()
    {
        var store = new AppConfigStore(_configPath);
        store.SetCredential("bad-key", "hello");

        // Tamper with the ciphertext on disk.
        var raw = File.ReadAllText(_configPath);
        var tampered = raw.Replace("aesgcm:v1:", "aesgcm:v1:AAAA", StringComparison.Ordinal);
        File.WriteAllText(_configPath, tampered);

        var reloaded = new AppConfigStore(_configPath);
        Assert.True(reloaded.HasCredential("bad-key"));
        Assert.False(reloaded.TryGetCredential("bad-key", out var value));
        Assert.Null(value);
    }

    [Fact]
    public async Task BridgeDispatcher_ConfigRpcs_And_ResolvePaths_HandleValidDeletedAndUnmountedEntries()
    {
        var workspaceDir = Path.Combine(_tempDir, "local-vol");
        Directory.CreateDirectory(workspaceDir);
        var existingFile = Path.Combine(workspaceDir, "notes.txt");
        await File.WriteAllTextAsync(existingFile, "hello filer");

        var registry = new StorageRegistry();
        var provider = new LocalStorageProvider(new LocalDriveSnapshot
        {
            VolumeId = "vol-local-test",
            Name = "Test Disk",
            RootNativePath = workspaceDir,
            FileSystem = "NTFS",
            DriveType = LocalDriveType.Fixed,
            TotalBytes = 10L * 1024 * 1024 * 1024,
            FreeBytes = 5L * 1024 * 1024 * 1024,
            IsReady = true,
            IsReadOnly = false,
        });
        registry.Register(provider);

        var configStore = new AppConfigStore(_configPath);
        using var dispatcher = new BridgeDispatcher(
            storageRegistry: registry,
            appConfigStore: configStore);

        // Update UI via RPC
        var uiResponse = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"config.updateUi","params":{"appearanceTheme":"dark","uiDensity":"comfortable","viewMode":"gallery","showJunctions":true,"showHiddenFiles":true,"restoreTabsOnStartup":false}}""");
        using (var doc = JsonDocument.Parse(uiResponse))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("darkMode").GetBoolean());
            Assert.Equal("dark", result.GetProperty("appearanceTheme").GetString());
            Assert.Equal("comfortable", result.GetProperty("uiDensity").GetString());
            Assert.Equal("gallery", result.GetProperty("viewMode").GetString());
            Assert.True(result.GetProperty("showJunctions").GetBoolean());
            Assert.True(result.GetProperty("showHiddenFiles").GetBoolean());
            Assert.False(result.GetProperty("restoreTabsOnStartup").GetBoolean());
        }

        // Resolve paths: 1 valid, 1 deleted (not_found), 1 unmounted volume (volume_not_mounted)
        var resolveResponse = await dispatcher.DispatchJsonAsync(
            """
            {
              "jsonrpc": "2.0",
              "id": 2,
              "method": "config.resolvePaths",
              "params": {
                "entries": [
                  { "volumeId": "vol-local-test", "path": "/notes.txt", "displayName": "notes.txt" },
                  { "volumeId": "vol-local-test", "path": "/deleted.txt", "displayName": "deleted.txt" },
                  { "volumeId": "vol-nfs-offline", "path": "/archive/file.bin", "displayName": "file.bin" }
                ]
              }
            }
            """);

        using (var doc = JsonDocument.Parse(resolveResponse))
        {
            var result = doc.RootElement.GetProperty("result");
            var valid = result.GetProperty("valid");
            var invalid = result.GetProperty("invalid");

            Assert.Equal(1, valid.GetArrayLength());
            Assert.Equal("notes.txt", valid[0].GetProperty("name").GetString());

            Assert.Equal(2, invalid.GetArrayLength());
            var reasons = invalid.EnumerateArray()
                .Select(i => i.GetProperty("reason").GetString())
                .ToArray();
            Assert.Contains("not_found", reasons);
            Assert.Contains("volume_not_mounted", reasons);
        }

        // Credential RPCs
        var setCredResp = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":3,"method":"config.setCredential","params":{"key":"test-cred","secret":"s3cr3t","label":"Test"}}""");
        using (var doc = JsonDocument.Parse(setCredResp))
        {
            Assert.Equal("test-cred", doc.RootElement.GetProperty("result").GetProperty("key").GetString());
        }

        var hasCredResp = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":4,"method":"config.hasCredential","params":{"key":"test-cred"}}""");
        using (var doc = JsonDocument.Parse(hasCredResp))
        {
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("exists").GetBoolean());
        }
    }

    [Fact]
    public void TwoConcurrentStores_OnSameConfigFile_PreserveUnrelatedChanges()
    {
        var protector = new AesGcmFallbackSecretProtector();
        var storeA = new AppConfigStore(_configPath, protector);
        var storeB = new AppConfigStore(_configPath, protector);

        // Instance A saves a favorite, an NFS mount, and a credential.
        storeA.SetFavorites(
        [
            new PersistedPathEntryDto
            {
                VolumeId = "vol-local-c",
                Path = "/Projects/Filer",
                DisplayName = "Filer",
                Kind = FileKind.Folder,
            },
        ]);
        storeA.UpsertSavedNfsMount(new SavedNfsMountDto
        {
            VolumeId = "vol-nfs-shared",
            DisplayName = "Shared NAS",
            Config = new NfsMountConfigDto { Host = "10.0.0.5", ExportPath = "/export/shared" },
            AutoMount = true,
        });
        storeA.SetCredential("nfs:shared", "top-secret");

        // Instance B (opened before A's writes) saves window bounds, session tabs, and darkMode.
        storeB.UpdateWindowBounds(new WindowBoundsDto
        {
            Left = 200,
            Top = 100,
            Width = 1280,
            Height = 800,
            IsMaximized = false,
        });
        storeB.UpdateUiPreferences(new UiPreferencesPatchDto { DarkMode = true });

        // Both instances and a fresh restart must see all changes from both A and B.
        var snapshot = new AppConfigStore(_configPath, protector).GetSnapshot();
        Assert.True(snapshot.Ui.DarkMode);
        Assert.NotNull(snapshot.WindowBounds);
        Assert.Equal(200, snapshot.WindowBounds!.Left);
        Assert.Single(snapshot.Favorites);
        Assert.Equal("/Projects/Filer", snapshot.Favorites[0].Path);
        Assert.Single(snapshot.SavedNfsMounts);
        Assert.Equal("vol-nfs-shared", snapshot.SavedNfsMounts[0].VolumeId);
        Assert.True(storeB.TryGetCredential("nfs:shared", out var secret));
        Assert.Equal("top-secret", secret);
    }
}
