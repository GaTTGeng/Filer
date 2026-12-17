# Filer

[English](README.md) | 简体中文

**Filer** 是一款面向 Windows 的类 macOS 访达（Finder）统一文件管理中心，采用 **.NET 10 + WPF + WebView2** 作为桌面宿主壳、**React + TypeScript + Tailwind CSS** 构建前端界面。你可以在同一个多标签页窗口内统一浏览、快速预览并跨卷传输 **Windows 本地磁盘** 与 **远程 Linux / NAS NFSv3 共享盘** 中的文件。

> [!NOTE]
> **Filer 与 NfsSharp 的区别：**
> - **Filer**（本仓库）是面向终端用户的 **Windows 桌面文件管理应用**。
> - **[NfsSharp](https://github.com/GaTTGeng/NfsSharp)** 是底层托管 .NET NFS 客户端协议库（通过 [NuGet `NfsSharp.Client`](https://www.nuget.org/packages/NfsSharp.Client) 引入）。如果你只需要在自己的 .NET 程序中调用 NFS SDK，请前往 [GaTTGeng/NfsSharp](https://github.com/GaTTGeng/NfsSharp)。

---

## 核心功能清单（v1.0）

- **Windows 本地磁盘与系统集成**：自动发现本地磁盘、可移动设备与容量统计，快捷直达桌面/文档/下载目录，支持 `FileSystemWatcher` 目录实时刷新、Windows 系统回收站、默认程序打开与资源管理器定位。
  废纸篓显示 Windows 回收站项目的原路径、删除时间和大小。可单选或多选，确认后放回原处或永久删除。原目录缺失或存在同名项目时，请先处理冲突，或打开系统回收站操作。
  映射网络驱动器优先显示资源管理器自定义名称或共享名，解析成功时显示 UNC 目标路径。删除映射盘文件前需要确认，文件不会进入本地回收站。
  在设置中开启「显示隐藏文件」，或按 `Ctrl+H` / `Ctrl+Shift+.`，目录和搜索结果将包含隐藏项目、系统项目和点号开头的文件与文件夹。该设置默认关闭，重启后保留。
  在可写目录中，点击工具栏或空白处右键菜单的「新建文件」，即可创建空白文本文件并直接重命名，不会覆盖同名文件。
  默认隐藏目录联接。打开右上角设置中的「显示目录联接（Junction）」后，所有视图与搜索结果都会立即显示目录联接。
- **原生 NFSv3 (TCP) 共享盘（基于 NfsSharp）**：支持 Portmap (`rpcbind`) 导出目录探测、`AUTH_SYS` UID/GID 身份配置、特权/非特权源端口切换、符号链接目标解析、POSIX 权限矩阵可视化读写（`SETATTR`）以及断线状态检测与一键重连。
- **[NFSv4.1（实验）](docs/nfs-troubleshooting.md#nfsv41)**：通过 AUTH_SYS 直连 TCP（默认 2049），支持伪根浏览、文件操作、QuickLook、跨卷传输、POSIX 权限修改、ACL 查看和手动重连。建议先只读试用。
- **统一异步传输引擎**：支持 `本地 ↔ 本地`、`本地 ↔ NFS`、`NFS ↔ NFS` 流式复制与移动，内置命名冲突交互决策（覆盖 / 保留两者 / 跳过 / 应用到全部）、实时速率与进度条、任务取消与重试。按 `Esc` 或点击传输队列外部可收起面板，不会中断传输。
- **QuickLook 快速预览（`Space`）**：支持文本/代码（大文件自动安全截断）、图片以及基于 HTTP Range 分片流式播放的音频与视频预览。预览时暂停文件操作快捷键，可用 `Ctrl+C` 复制选中文本，焦点在播放器上时按空格可播放或暂停，按 `Esc` 关闭预览。
- **内联预览**：画廊、分栏与简介面板支持预览本地和 NFS 文件的文本摘要（8 KiB）、图片及分辨率、音视频控件。图标与胶片条仅对可见项按需获取 160 像素缩略图，最多同时处理 2 张。本地 / NFS 缩略图的源文件上限分别为 8 / 2 MiB，内联图片预览上限为 16 / 8 MiB。云盘、映射盘与链接不自动读取，可按空格手动预览。
- **类访达多视图与效率工作流**：支持多标签页、图标/列表/分栏（Miller Columns）/画廊四种视图、异步搜索（当前目录或全部已挂载卷）、浅色/深色外观、完整键盘快捷键以及应用偏好与已挂载 NFS 配置本地持久化。
- **修改日期排序**：同一目录内的文件和文件夹按修改时间混排，升序和降序都将日期未知的项目放在最后。按名称、大小或种类排序时，文件夹仍排在前面。
- **当前目录工具栏**：点击「刷新」或按 `F5` 重新读取当前目录或系统回收站，不会重新挂载远程卷。「在系统资源管理器中打开」打开当前目录而非选中其父目录中的项目；远程卷需要当前会话中有效的 Windows 盘符映射。在废纸篓中则打开系统回收站。
- **手动刷新**：点击「本地磁盘」旁的「刷新磁盘」重新发现磁盘。将鼠标移至已挂载的 NFS 共享盘，点击「检查连接 / 刷新容量」，连接正常时会更新该卷的容量和空闲空间。
- **诊断与安装就绪**：启动自动检测 WebView2 Runtime 并引导安装；提供结构化滚动日志（`%LOCALAPPDATA%\Filer\logs`），可在工具栏一键打开日志目录。

### 地址栏与侧边栏快捷操作

- 用方向键移动，按住 `Shift` 配合方向键或单击可扩展、缩小连续选区，列表展开的子行也可选。按住 `Ctrl` 单击可逐项加选或取消。`Ctrl+A` 选中当前目录的直接子项，`Esc` 取消选择。
- `Alt+左/右` 后退或前进，`Alt+上` 或 `Backspace` 返回上级，`F5` 或 `Ctrl+R` 刷新，`Ctrl+Shift+N` 新建文件夹。按 `Ctrl+W` 或用鼠标中键单击可关闭标签页，最后一个标签页会保留。
- 分栏视图可在栏内拖动框选。画廊视图可把所选项目拖到胶片条中的文件夹上移动，也可右键单击空白处打开目录菜单。
- 点击地址栏空白处或按 `Ctrl+L` / `Alt+D`，输入已挂载卷的目录路径，例如 `C:\Users` 或 `nas:/export/docs`。按 `Enter` 跳转，按 `Esc` 取消。
- 拖到「桌面」「文稿」「下载」可移动项目，按住 `Ctrl` 拖动则复制。「废纸篓」只接收支持回收的本地项目，不会改为永久删除。
- 右键项目可收藏或取消收藏，右键空白处可刷新。在「最近使用」中右键移除单条记录，或在顶部清空记录，均不删除文件。

### 通过内置网关挂载 Google Drive

Google Drive 位于云盘选择器的第一格。已保存的坚果云挂载和凭据不变，新连接仍可使用自定义 WebDAV。在已配置的 Windows 桌面端选择 **Google Drive**，在系统浏览器中授权读写云端硬盘中的全部文件。额外的 `openid` 权限仅用于确认重新登录的是原账号，不请求邮箱或个人资料权限。Filer 使用 PKCE 和临时本机回调向 Google 交换一次性授权码。只有本机 OpenList 的 [GoogleDrive 驱动](https://github.com/OpenListTeam/OpenList/tree/v4.2.10/drivers/google_drive)调用 Drive API v3，并在本机刷新访问令牌，不经过 OpenList 公共授权中转服务。

- **部署前提：** 该入口默认禁用。发行方需在 Google Cloud 正式项目中启用 Drive API、配置[桌面 OAuth 客户端](https://developers.google.com/identity/protocols/oauth2/native-app)，并满足 Google 的 [Drive 受限权限要求](https://developers.google.com/workspace/drive/api/guides/api-specific-auth)。通过审核后，由发行方在受保护的 `%LOCALAPPDATA%\Filer\google-drive.production.json` 部署包含 `installed.client_id` 和 `installed.client_secret` 的桌面客户端 JSON，并将顶层布尔字段 `verifiedProduction` 设为 true。这是部署方的声明，不能替代 Google 审核。切勿提交或分享此文件。
- **本机存储：** OpenList 将包括刷新令牌在内的驱动配置保存在 `%LOCALAPPDATA%\Filer\gateway\data\data.db`。Filer 在添加授权前检查 Windows 私有访问权限和本机 SQLite 配置。**Filer 不加密这个数据库**，当前 Windows 用户、管理员和 SYSTEM 仍可读取，请保护个人目录及备份。Windows DPAPI 保护 Filer 中的网关管理员凭据和账号指纹，不保护 OpenList 数据库。
- **重新连接：** 重启后，已保存的挂载通过网关自动重连。启动或读取目录失败时，若网关明确返回 `invalid_grant`，Filer 会提示**重新登录**；其他错误可重试。仅在点击后才打开浏览器，请使用原 Google 账号。若要使用其他账号，请新建挂载。原位更新凭据保留存储 ID 和根目录，Filer 会复核配置并尝试读取目录。OpenList 的更新不是原子操作，验证失败时会尝试恢复原凭据；若无法确认恢复结果，请先检查连接。移除本机挂载不会撤销 Google 授权。

### v1.0 之后的后续规划

- Windows 盘符的完整读写支持（[#19](https://github.com/GaTTGeng/Filer/issues/19)）。[NFSv3 盘符实验版](docs/nfs-drive.md)需另装 Dokany 2.x。支持只读映射，关闭目录缓存的测试共享可单独确认读写；仅当前会话有效，Windows 编辑器实机验收待完成。
- NFSv4.1 完整挂载与文件系统语义
- 云盘与对象存储直连（OneDrive / S3 / WebDAV）

---

## 安装方式（Windows 终端用户）

### 系统要求

- **Windows 10 / Windows 11（64 位）**
- **[Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)**（Windows 11 默认预装；如缺失，Filer 启动和安装时会自动检测并引导下载）

### 从 GitHub Releases 下载

前往 [GitHub Releases](https://github.com/GaTTGeng/Filer/releases) 页面，按需选择以下任一发布包：

1. **标准安装包（推荐）**：`Filer-<version>-win-x64-setup.exe`
   - 支持无管理员权限的当前用户安装或系统级安装，自动创建开始菜单快捷方式（可选桌面快捷方式），支持干净卸载。
2. **便携压缩包**：`Filer-<version>-win-x64-portable.zip`
   - 解压至任意目录后直接双击 `Filer.Desktop.exe` 即可运行，无需安装。
3. **可选哈希校验**：在 PowerShell 中对照 `SHA256SUMS.txt` 核验文件完整性：
   ```powershell
   Get-FileHash .\Filer-1.0.0-win-x64-setup.exe -Algorithm SHA256
   ```

**重启更新**：支持的安装版会在后台下载并校验，设置按钮提示有新版本。可点击“重启更新”立即更新并重新打开 Filer，也可继续使用，到正常退出后后台更新，不会自动打开。更新未完成时保留原版本。不支持的安装可在应用内下载并校验安装包，再通过资源管理器手动安装；便携版仍使用发布页的 ZIP。若更新后无法启动，在安装根运行 `Filer.Desktop.exe --recovery` 可打开基座。详见[更新与恢复说明](docs/release-checklist.md)。

---

## 快速上手：连接第一台 NFSv3 服务端

1. 在 Linux / NAS 服务端确认 `rpcbind`（端口 `111`）、`nfsd`（端口 `2049`）和 `mountd` 已运行，并在 `/etc/exports` 中放行你的 Windows 网段与 `insecure`（或在 Filer 中开启特权源端口）：
   ```text
   /srv/datasets 192.168.10.0/24(rw,sync,no_subtree_check,insecure,all_squash,anonuid=1000,anongid=1000)
   ```
   执行 `sudo exportfs -ra` 使导出生效。
2. 启动 **Filer**，点击侧边栏「NFS 共享盘」旁的 **+**。
3. 输入服务端 IP 或主机名，点击 **「探测导出目录」**，选择导出路径并填写匹配的 `AUTH_SYS UID/GID`，点击 **「挂载 NFS」**。
4. 如需修改，将鼠标悬停在已保存的共享盘上，点击铅笔图标 **「编辑配置」**。保存不会中断当前连接，已挂载的共享盘需卸载后再挂载以应用新配置。非默认 `rpcbind` 端口填在「Portmap 端口」，TCP 端口保留 `2049`。

> 遇到 Windows 防火墙、Linux `/etc/exports` 的 `insecure`/UID 映射或 `rpcbind` 端口问题？请查阅 [NFSv3 连接与排障指南](docs/nfs-troubleshooting.md)。

---

## 从源码构建（开发者）

### 环境要求

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Node.js 22+](https://nodejs.org/) 与 `npm`
- Windows 10/11 及 WebView2 Runtime（运行 `Filer.Desktop` 所需；`Filer.Host` 与 `Filer.Host.Tests` 支持跨平台构建与测试）
- 可选：[Inno Setup 6](https://jrsoftware.org/isinfo.php)（在 Windows 上打包 `setup.exe` 安装包时使用）

### 仓库目录结构

```text
Filer/
├── Filer.sln                        # .NET 后端、桌面宿主与测试解决方案
├── NuGet.config                     # NuGet 包源配置
├── compose.integration.yml          # 用于端到端集成测试的 Docker NFSv3 服务端编排
├── frontend/                        # React 19 + Vite + TypeScript 前端工程
│   └── src/
│       ├── bridge/                  # WebView2 / Loopback HTTP+WS RPC 客户端
│       ├── components/              # 类访达 UI 组件
│       ├── services/                # 强类型 RPC API 客户端与 Demo 兜底
│       └── utils/                   # 路径归一化与格式化工具
├── backend/                         # .NET 10 后端与 Windows 桌面宿主工程
│   ├── Directory.Build.props        # 统一版本号（1.0.0）与构建属性
│   ├── src/
│   │   ├── Filer.Host/              # 跨平台 RPC 调度、存储/NFS/传输/配置/日志诊断核心
│   │   └── Filer.Desktop/           # Windows WPF + WebView2 桌面宿主壳
│   └── tests/
│       └── Filer.Host.Tests/        # xUnit 单元测试
├── tests/                           # 端到端集成测试（本地存储 + NFSv3）
├── packaging/windows/Filer.iss      # Inno Setup 6 Windows 安装包脚本
├── scripts/                         # 一体化发布脚本（build-release.ps1 / .sh）
└── docs/                            # 用户指南、NFS 排障指南与发布检查清单
```

### 1. 前端开发与测试

```bash
cd frontend
npm ci
npm run dev      # 启动 Vite 开发服务器（http://localhost:3000）
npm run lint     # TypeScript 类型检查（tsc --noEmit）
npm test         # 运行 Vitest 单元测试
npm run build    # 生产构建，输出至 frontend/dist/
```

### 2. 后端构建与单元测试

```bash
dotnet restore Filer.sln
dotnet build Filer.sln --configuration Release --no-restore
dotnet test Filer.sln --configuration Release --no-build --no-restore --filter "Category!=Integration"
```

当 `frontend/dist/index.html` 存在时，构建 `backend/src/Filer.Desktop` 会自动将 `frontend/dist/` 复制到桌面输出目录的 `dist/` 中。

### 3. 一体化发布打包

```powershell
# Windows 环境（自动构建前端、win-x64 自包含桌面程序、便携版 .zip、setup.exe 与 SHA256SUMS.txt）
pwsh -File scripts/build-release.ps1 -Version 1.0.0
```

```bash
# Linux/macOS 环境（构建前端、win-x64 便携版 .zip 与 SHA256SUMS.txt）
./scripts/build-release.sh 1.0.0
```

### 4. 在 Windows 上运行 `Filer.Desktop`

- **开发模式**（Debug 默认，或传入 `--dev` / `FILER_UI_MODE=dev`）：连接本地 Vite 开发服务器 `http://localhost:3000`（可通过 `--dev-url` 或 `FILER_DEV_SERVER_URL` 覆盖）。
- **发布模式**（Release 默认，或传入 `--prod` / `FILER_UI_MODE=prod`）：通过 WebView2 虚拟主机映射加载本地 `dist/` 静态资源（`https://app.filer.local/index.html`，可通过 `--dist-dir` 或 `FILER_DIST_DIR` 覆盖）。

---

## 文档导航

- [文档索引](docs/README.md)
- [NFSv3 连接与排障指南](docs/nfs-troubleshooting.md)
- [v1.0.0 发布说明与检查清单](docs/release-checklist.md)
- [贡献指南](CONTRIBUTING.md)
- [问题反馈与支持](SUPPORT.md)
- [安全策略](SECURITY.md)
- [变更日志](CHANGELOG.md)

## 相关项目

- [NfsSharp](https://github.com/GaTTGeng/NfsSharp) — Filer 所引用的托管 .NET NFS 客户端 SDK（`NfsSharp.Client` / `NfsSharp.Protocol`）。

## 许可证

MIT — 详见 [LICENSE](LICENSE)。
