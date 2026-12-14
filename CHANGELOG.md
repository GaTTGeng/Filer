# Changelog

All notable changes to Filer will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Added an opt-in Google Drive mount through the local OpenList gateway, with system-browser consent, local token refresh, and in-place sign-in for an invalid grant. The first preset replaces Jianguoyun in the picker without changing existing Jianguoyun mounts or credentials.

## [1.2.0] - 2026-12-11

### Added

- Added in-app OAuth sign-in and automatic mounting for Baidu Netdisk, Aliyun Drive, and OneDrive directly inside Filer, with automatic local service initialization, saved auto-reconnect, and automatic cleanup of local account records when removing a managed cloud drive (#74).

### Changed

- Simplified the cloud mount flow by hiding the standalone built-in gateway entry, manual service controls, admin password handoff, and underlying transport labels for managed cloud drives (#74).

## [1.1.1] - 2026-12-11

### Added

- Added a built-in local loopback (`127.0.0.1`) OpenList WebDAV gateway service with bundled `gateway/openlist.exe` packaging in Windows releases, automatic SHA256-verified fallback download, DPAPI-encrypted admin credentials, automatic gateway startup and port rebinding for managed cloud mounts, and graceful process cleanup on exit (#72).

### Changed

- Connected the Built-in Cloud Gateway, Baidu Netdisk, Aliyun Drive, and OneDrive presets directly to the built-in WebDAV gateway with one-click start/connect and admin console access, and removed the Advanced Settings panel from the cloud mount modal in favor of optimal defaults (#72).

## [1.1.0] - 2026-12-11

### Added

- Added WebDAV-based cloud storage mounting with in-app WebView2 web login auto-capture, built-in presets (Baidu Netdisk, Aliyun Drive, OneDrive, Jianguoyun, Nextcloud, and custom WebDAV), DPAPI-encrypted credential persistence, auto-reconnect on startup, range-streamed QuickLook previews, and unified cross-volume transfer support (#48, #65).
- Added native Windows 11 DWM rounded window corners, immersive dark mode borders, and hardware-accelerated drop shadows with updated desktop frame policies.

## [1.0.2] - 2026-12-11

### Added

- Added built-in application auto-update support with automatic and manual update checks against GitHub Releases, release notes preview, progress-tracked installer download, SHA256 verification against `SHA256SUMS.txt`, and silent Inno Setup upgrade with install-scope detection (#46, #61).
- Added a domestic release mirror endpoint with HTTPS + SPKI public-key pinning, automatic primary/fallback failover during update checks and downloads, and a GitHub Actions workflow (`sync-mirror.yml`) to sync published releases to the mirror (#63).

### Fixed

- Fixed list view folder expansion arrows to lazy-load subdirectories on demand with per-folder request generation tracking, cache reconciliation across rename/move/delete/transfer operations, and proper loading/error state cleanup (#47, #59).
- Fixed narrow-window layout issues where the right Inspector panel could be pushed out of view, and prevented WebView2 from occluding native window edge resize hit zones (#60, #62).

## [1.0.1] - 2026-12-11

### Fixed

- Fixed `storage.listVolumes` 15-second timeout on systems with slow, sleeping, or disconnected network drives by bounding per-drive probing, preserving cached snapshots on timeout, and asynchronously registering late-completing slow drives (#43).

### Changed

- Removed UI copy and code preview snippets that exposed the underlying `NfsSharp` protocol library name in the desktop interface (#44).

## [1.0.0] - 2026-12-10

First stable release of **Filer** — a macOS Finder-inspired unified file manager for Windows managing local drives and remote NFSv3 shares via [`NfsSharp.Client`](https://github.com/GaTTGeng/NfsSharp).

### Added

- **Desktop Host & Unified Storage Bridge (M1)**
  - Windows WPF + WebView2 desktop host (`Filer.Desktop`) with frameless `WindowChrome`, native window controls, and virtual host mapping for packaged frontend assets.
  - Cross-platform JSON-RPC 2.0 `BridgeDispatcher` and session-authenticated `LoopbackBridgeServer` (`/health`, `/rpc`, `/ws`, `/stream/{id}` with HTTP Range support) in `Filer.Host`.
  - Unified `IStorageProvider` abstraction and typed frontend-backend contracts (`StorageAddress`, `StorageVolume`, `FileNode`, `StorageError`).
- **Windows Local Storage & Shell Integration (M2)**
  - Automatic Windows volume discovery, capacity reporting, and system folder mapping (Desktop, Documents, Downloads).
  - Real-time directory metadata listing and debounced `FileSystemWatcher` directory change notifications.
  - Local create/rename/move/copy/delete operations with Windows Recycle Bin integration (`Microsoft.VisualBasic.FileIO` / Shell).
  - Local QuickLook previews (text/code, images, audio/video streaming) and Windows Shell actions ("Open with default app", "Reveal in Explorer", native path resolution).
- **Native NFSv3 Support via NfsSharp (M3)**
  - NFSv3 (TCP) connection management, Portmap (`rpcbind`) export discovery, and mount/unmount lifecycle.
  - Remote directory browsing, symlink target resolution, and interactive POSIX permission (`SETATTR`) editing in the Inspector panel.
  - Remote file/folder mutations (create, rename, move, delete with non-reversible confirmation) and chunked/range-streamed QuickLook previews over NFS.
- **Unified Async Transfer Engine & Full Backend Integration (M4)**
  - Unified asynchronous transfer queue supporting `Local ↔ Local`, `Local ↔ NFS`, and `NFS ↔ NFS` streaming copy/move with live byte/speed progress, conflict resolution prompts (Overwrite / Keep Both / Skip / Apply to All), cancellation, and retry.
  - Removed frontend prototype mocks in favor of live backend state across volumes, directories, async search, favorites, recents, and trash views.
- **Persistence, Diagnostics, Testing, Packaging & Release Docs (M5)**
  - Persistent user configuration (UI preferences, open tabs, window bounds, saved NFS mounts with auto-mount on startup) and DPAPI-protected credential storage.
  - Global frontend/backend error handling, structured rolling log files (`%LOCALAPPDATA%\Filer\logs`) with toolbar shortcut to open the log directory, and NFS disconnect detection with one-click reconnect.
  - Automated unit test suites (xUnit + Vitest) and Docker-backed NFSv3 end-to-end integration tests (`tests/Filer.IntegrationTests`, `compose.integration.yml`).
  - Windows `win-x64` release pipeline: Inno Setup 6 installer (`setup.exe`), portable archive (`.zip`), `SHA256SUMS.txt`, multi-size Windows app icon, WebView2 Runtime startup probe, and tag-triggered GitHub Release Draft CI workflow.
  - User and release documentation: updated bilingual `README.md` / `README.zh-CN.md`, [NFSv3 Connection & Troubleshooting Guide](docs/nfs-troubleshooting.md), and [v1.0.0 Release Checklist](docs/release-checklist.md).

### Changed

- Reorganized the repository into `frontend/` and `backend/` managed by `Filer.sln`, consuming `NfsSharp.Client` via NuGet instead of embedded source projects.
- Converged v1.0 UI scope by hiding unimplemented Cloud / Object Storage mount tabs, Windows drive-letter placeholders, and in-memory-only cloud share toggles, and ensuring all keyboard shortcuts (`Enter`, `Space`, `F2`, `Del`, `Shift+Del`, `Ctrl+C/X/V/F/I/B/T`, `Esc`, `←/→`) and context menu actions map to real operations.

[Unreleased]: https://github.com/GaTTGeng/Filer/compare/v1.2.0...HEAD
[1.2.0]: https://github.com/GaTTGeng/Filer/compare/v1.1.1...v1.2.0
[1.1.1]: https://github.com/GaTTGeng/Filer/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/GaTTGeng/Filer/compare/v1.0.2...v1.1.0
[1.0.2]: https://github.com/GaTTGeng/Filer/compare/v1.0.1...v1.0.2
[1.0.1]: https://github.com/GaTTGeng/Filer/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/GaTTGeng/Filer/releases/tag/v1.0.0
