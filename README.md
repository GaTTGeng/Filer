# Filer

English | [简体中文](README.zh-CN.md)

**Filer** is a macOS Finder-inspired unified file manager for Windows, built with a **.NET 10 + WPF + WebView2** desktop host and a **React + TypeScript + Tailwind CSS** frontend. It lets you browse, preview, and transfer files across **Windows local drives** and **remote Linux / NAS NFSv3 shares** inside one clean, multi-tabbed workspace.

> [!NOTE]
> **Filer vs. NfsSharp:**
> - **Filer** (this repository) is the end-user **Windows desktop application**.
> - **[NfsSharp](https://github.com/GaTTGeng/NfsSharp)** is the underlying managed .NET NFS client SDK (`NfsSharp.Client` on [NuGet](https://www.nuget.org/packages/NfsSharp.Client)) that Filer consumes for NFSv3 protocol access. If you only need a .NET NFS client library in your own code, head to [GaTTGeng/NfsSharp](https://github.com/GaTTGeng/NfsSharp).

---

## Features (v1.0)

- **Windows Local Storage & Shell Integration**: Automatic discovery of fixed/removable/network drives with capacity stats, quick access to Desktop/Documents/Downloads, real-time `FileSystemWatcher` directory refresh, Windows Recycle Bin integration, "Open with default app", and "Reveal in File Explorer".
  The Recycle Bin lists Windows Shell items with their original location, deletion time and size. Select one or more to restore or permanently delete after confirmation. For missing folders or name conflicts, resolve them first or open the system Recycle Bin.
  Mapped drives show the Explorer label or share name and the UNC target when available. Deleting from a mapped drive requires confirmation and bypasses the local Recycle Bin.
  Use **显示隐藏文件** in settings, `Ctrl+H` or `Ctrl+Shift+.` to include hidden, system and dot-prefixed items in directory listings and searches. This preference is saved and off by default.
  In a writable folder, use **新建文件** on the toolbar or right-click empty space to create and immediately rename a blank text file. Existing files are never overwritten.
  Directory junctions are hidden by default. Turn on **显示目录联接（Junction）** in the toolbar settings to show them across all views and search results.
- **Native NFSv3 (TCP) via NfsSharp**: Portmap (`rpcbind`) export discovery, `AUTH_SYS` UID/GID credentials, privileged/non-privileged source port toggle, symlink target resolution, interactive POSIX permission (`SETATTR`) matrix, and automatic disconnect detection with one-click reconnect.
- **[Experimental NFSv4.1](docs/nfs-troubleshooting.md#nfsv41)**: Direct TCP (default 2049), AUTH_SYS, pseudo-root browsing, file operations, QuickLook, cross-volume transfers, POSIX mode changes, read-only ACL inspection and explicit reconnect. Try a read-only mount first.
- **Unified Async Transfer Engine**: Streaming copy and move across `Local ↔ Local`, `Local ↔ NFS`, and `NFS ↔ NFS`, with conflict resolution prompts (Overwrite / Keep Both / Skip / Apply to All), live progress & speed telemetry, and task cancel/retry. Press `Esc` or click outside the transfer queue to dismiss it without cancelling tasks.
- **QuickLook Preview (`Space`)**: Instant preview for text/code files (with safe truncation for large files), images, and audio/video via HTTP Range streaming. File shortcuts are suspended while previewing. Use `Ctrl+C` to copy selected text, `Space` on the player to toggle playback, or `Esc` to close.
- **Inline previews**: Gallery, Columns and Inspector show text excerpts (8 KiB), images with dimensions, and audio/video controls for local and NFS files. Icons and the filmstrip request visible thumbnails only (160 px, two at a time). Source limits are 8 MiB locally / 2 MiB on NFS for thumbnails and 16 MiB / 8 MiB for inline images. Cloud files, mapped drives and links are not fetched automatically. Use QuickLook for a manual preview.
- **Finder-Inspired Workspace**: Multi-tab browsing, 4 view modes (Icons, List, Miller Columns, Gallery), async search (current folder or all mounted volumes), light/dark themes, keyboard shortcuts, and persisted UI/session/mount preferences.
- **Date modified**: Files and folders share one chronological order within each directory. Missing dates stay last in either direction. Sorting by name, size or kind still puts folders first.
- **Current folder toolbar**: Click **刷新** or press `F5` to reload the current directory or Recycle Bin without remounting remote volumes. **在系统资源管理器中打开** opens the current folder itself, not its parent. Remote folders require a live Windows drive mapping. In Trash, this opens the system Recycle Bin.
- **Manual refresh**: Use **刷新磁盘** next to Local Disks to rescan drives. On a mounted NFS share, use **检查连接 / 刷新容量** to check that share and update its space usage when connected.
- **Diagnostics & Reliability**: Startup WebView2 Runtime probe with guided download, structured rolling logs (`%LOCALAPPDATA%\Filer\logs`) accessible directly from the toolbar.

### Navigation and sidebar shortcuts

- Move with the arrow keys. Extend or shrink a range with `Shift` + arrows or `Shift` + click, including expanded list rows. Use `Ctrl` + click to toggle items, `Ctrl+A` for all direct entries, and `Esc` to clear the selection.
- Use `Alt+Left/Right` for history, `Alt+Up` or `Backspace` for the parent folder, `F5` or `Ctrl+R` to refresh, and `Ctrl+Shift+N` to create a folder. Close a tab with `Ctrl+W` or a middle click. The last tab stays open.
- Drag a selection rectangle within a column. In Gallery, drop selected items on a folder in the filmstrip to move them, or right-click the background for folder actions.
- Click an empty part of the path bar or press `Ctrl+L` / `Alt+D`. Enter a folder path such as `C:\Users` or `nas:/export/docs` on a mounted volume. Press `Enter` to navigate or `Esc` to cancel.
- Drag items to Desktop, Documents or Downloads to move them. Hold `Ctrl` to copy. The Trash shortcut accepts only local items that can be recycled; it never switches to permanent deletion.
- Right-click an item to star or unstar it, or right-click empty space to refresh. In Recents, remove an individual entry via its menu or clear the history from the header. Neither action deletes files.

### Google Drive through the built-in gateway

Google Drive occupies the first cloud picker slot. Existing Jianguoyun mounts and credentials are unchanged; new Jianguoyun connections can still use custom WebDAV. On a configured Windows desktop, choose **Google Drive** and sign in using your system browser. Authorization covers all Drive files, including writes. The additional `openid` scope binds re-login to the same Google account without requesting email or profile permissions. Filer exchanges a one-time code with Google using PKCE and a temporary loopback callback. Only the local OpenList [GoogleDrive driver](https://github.com/OpenListTeam/OpenList/tree/v4.2.10/drivers/google_drive) calls Drive API v3. It refreshes access locally without the public OpenList OAuth relay.

- **Deployment prerequisite:** This entry is disabled by default. The publisher must enable Drive API in a production Google Cloud project, provision a [Desktop OAuth client](https://developers.google.com/identity/protocols/oauth2/native-app) and meet Google's [restricted Drive scope requirements](https://developers.google.com/workspace/drive/api/guides/api-specific-auth). Provision the desktop client JSON privately at `%LOCALAPPDATA%\Filer\google-drive.production.json` with its `installed.client_id`, `installed.client_secret` and a top-level `verifiedProduction` boolean set to true only after approval. This is a deployment attestation, not a Google verification check. Never commit or share the file.
- **Local storage:** OpenList saves its driver settings, including the refresh token, in `%LOCALAPPDATA%\Filer\gateway\data\data.db`. Filer checks for private Windows permissions and local SQLite before adding a grant. The database is **not encrypted by Filer**: the Windows user, administrators and SYSTEM can read it. Protect the profile and backups. Windows DPAPI protects the gateway admin credential and local account fingerprint in Filer, not the OpenList database.
- **Reconnect:** Saved mounts reconnect through the gateway after restart. An explicit `invalid_grant` at startup or during a failed directory listing offers **Sign in again**; other errors offer retry. The browser opens only on a click. Use the original account. A different account needs a new mount. An in-place credential update keeps the storage ID and root; Filer checks the new settings and listing and attempts to restore the previous credentials on failure. OpenList updates are not transactional. If the gateway cannot confirm recovery, check the connection before retrying. Removing a local mount does not revoke Google consent.

### Planned Beyond v1.0

- Full read/write support for NFS drive letters ([#19](https://github.com/GaTTGeng/Filer/issues/19)). The [experimental NFSv3 adapter](docs/nfs-drive.md) supports read-only mapping and opt-in writes on uncached test shares. Install Dokany 2.x separately. Mappings are session-only; Windows editor validation is pending.
- Full NFSv4.1 mounting semantics
- Direct cloud & object storage providers (OneDrive / S3 / WebDAV)

---

## Installation (Windows End Users)

### System Requirements

- **Windows 10 / Windows 11 (64-bit)**
- **[Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)** (pre-installed on Windows 11; Filer automatically checks on startup and guides installation if missing)

### Download from GitHub Releases

Visit the [GitHub Releases](https://github.com/GaTTGeng/Filer/releases) page and choose one of the two packages:

1. **Standard Installer (Recommended):** `Filer-<version>-win-x64-setup.exe`
   - Supports per-user (no admin required) or system-wide installation, Start Menu / optional Desktop shortcut, and clean uninstall.
2. **Portable Archive:** `Filer-<version>-win-x64-portable.zip`
   - Extract anywhere and run `Filer.Desktop.exe` directly without installation.
3. **Verify Integrity (Optional):** Check the downloaded file against `SHA256SUMS.txt` in PowerShell:
   ```powershell
   Get-FileHash .\Filer-1.0.0-win-x64-setup.exe -Algorithm SHA256
   ```

**Restart to update:** Supported installations prepare and verify updates in the background and show a badge in Settings. Click **重启更新** to apply the update and reopen Filer, or exit normally to apply it without reopening. An unfinished or failed update leaves the previous version available. Older or unsupported installations can reveal a verified installer in Explorer for manual installation. Portable versions use the release ZIP. If startup fails, run `Filer.Desktop.exe --recovery` from the installation root to open the base version.

---

## Quick Start: Connecting to an NFSv3 Server

1. On your Linux / NAS NFSv3 server, ensure `rpcbind` (port `111`), `nfsd` (port `2049`), and `mountd` are running and `/etc/exports` allows your Windows subnet with `insecure` (or enable privileged source port in Filer):
   ```text
   /srv/datasets 192.168.10.0/24(rw,sync,no_subtree_check,insecure,all_squash,anonuid=1000,anongid=1000)
   ```
   Apply with `sudo exportfs -ra`.
2. Open **Filer** and click **+** next to **「NFS 共享盘」** in the sidebar.
3. Enter the server hostname or IP, click **「探测导出目录」**, choose the export, enter matching `AUTH_SYS UID/GID` values, and click **「挂载 NFS」**.
4. To edit a saved share, hover over it and click the pencil **「编辑配置」**. Saving does not interrupt a live connection. Unmount and mount again to apply changes. For a custom `rpcbind` port, edit **「Portmap 端口」** and leave the TCP port at `2049`.

> Encountering firewall, `insecure`, UID/GID, or `rpcbind` port issues? See the [NFSv3 Connection & Troubleshooting Guide](docs/nfs-troubleshooting.md).

---

## Building from Source (Developers)

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Node.js 22+](https://nodejs.org/) and `npm`
- Windows 10/11 + WebView2 Runtime (to run `Filer.Desktop`; `Filer.Host` and `Filer.Host.Tests` build and test cross-platform)
- Optional: [Inno Setup 6](https://jrsoftware.org/isinfo.php) (for building `setup.exe` on Windows)

### Repository Structure

```text
Filer/
├── Filer.sln                        # .NET solution for backend, desktop host, and tests
├── NuGet.config                     # NuGet package sources
├── compose.integration.yml          # Dockerized NFSv3 server for integration tests
├── frontend/                        # React 19 + Vite + TypeScript UI
│   └── src/
│       ├── bridge/                  # WebView2 / Loopback HTTP+WS RPC client
│       ├── components/              # Finder-style UI components
│       ├── services/                # Typed RPC API client & demo fallback
│       └── utils/                   # Path normalization & formatting helpers
├── backend/                         # .NET 10 host and Windows desktop shell
│   ├── Directory.Build.props        # Shared version (1.0.0) & build settings
│   ├── src/
│   │   ├── Filer.Host/              # Cross-platform RPC dispatcher, storage/NFS/transfer/config/diagnostics
│   │   └── Filer.Desktop/           # Windows WPF + WebView2 desktop shell
│   └── tests/
│       └── Filer.Host.Tests/        # xUnit unit tests
├── tests/                           # End-to-end integration tests (Local + NFSv3)
├── packaging/windows/Filer.iss      # Inno Setup 6 Windows installer script
├── scripts/                         # Unified release scripts (build-release.ps1 / .sh)
└── docs/                            # User guides, NFS troubleshooting & release checklist
```

### 1. Frontend

```bash
cd frontend
npm ci
npm run dev      # Start Vite dev server at http://localhost:3000
npm run lint     # TypeScript type-check (tsc --noEmit)
npm test         # Run Vitest unit tests
npm run build    # Production build -> frontend/dist/
```

### 2. Backend & Unit Tests

```bash
dotnet restore Filer.sln
dotnet build Filer.sln --configuration Release --no-restore
dotnet test Filer.sln --configuration Release --no-build --no-restore --filter "Category!=Integration"
```

When `frontend/dist/index.html` exists, building `backend/src/Filer.Desktop` automatically bundles `frontend/dist/` into the desktop output directory (`dist/`).

### 3. Packaging a Windows Release

```powershell
# On Windows (builds frontend, win-x64 self-contained desktop app, portable .zip, setup.exe, and SHA256SUMS.txt)
pwsh -File scripts/build-release.ps1 -Version 1.0.0
```

```bash
# On Linux/macOS (builds frontend, win-x64 portable .zip, and SHA256SUMS.txt)
./scripts/build-release.sh 1.0.0
```

### 4. Running `Filer.Desktop` on Windows

- **Development mode** (Debug build default, or `--dev` / `FILER_UI_MODE=dev`): loads Vite dev server at `http://localhost:3000` (override via `--dev-url` or `FILER_DEV_SERVER_URL`).
- **Production mode** (Release build default, or `--prod` / `FILER_UI_MODE=prod`): serves `dist/` via WebView2 virtual host mapping (`https://app.filer.local/index.html`, override via `--dist-dir` or `FILER_DIST_DIR`).

---

## Documentation

- [Documentation Index](docs/README.md)
- [NFSv3 Connection & Troubleshooting Guide](docs/nfs-troubleshooting.md)
- [v1.0.0 Release Notes & Checklist](docs/release-checklist.md)
- [Contributing Guide](CONTRIBUTING.md)
- [Support](SUPPORT.md)
- [Security Policy](SECURITY.md)
- [Changelog](CHANGELOG.md)

## Related Projects

- [NfsSharp](https://github.com/GaTTGeng/NfsSharp) — Managed .NET NFS client SDK (`NfsSharp.Client` / `NfsSharp.Protocol`) used by Filer.

## License

MIT — see [LICENSE](LICENSE).
