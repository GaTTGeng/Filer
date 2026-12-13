# Filer v1.0.0 Release Notes & 发布检查清单

本文档用于指导 `v1.0.0` 正式版的发布前核验、Tag 触发流程以及 GitHub Release Notes 的最终审校。

---

## 1. 发布前检查清单（Pre-Release Checklist）

### 1.1 范围收敛与交互体验
- [x] `MountModal` 已隐藏 v1.0 未实现的「云盘 / 对象存储」标签页与「映射盘符」下拉项，聚焦 NFSv3 (TCP) 挂载。
- [x] `Sidebar` 在无已挂载云盘卷时默认隐藏「云盘存储」分组，底部入口明确为「挂载 NFS 共享盘」。
- [x] 移除仅修改内存状态的假交互入口（如云盘外链共享开关）。
- [x] 所有界面快捷键提示（`Enter`、`Space`、`F2`、`Del`、`Shift+Del`、`Ctrl+C/X/V/F/I/B/T`、`Esc`、`←/→`）与右键菜单动作均已绑定真实行为。
- [x] NFS 右键菜单准确展示「删除…」并弹出不可恢复确认弹窗，不误导用户以为会进入回收站。

### 1.2 自动化验证与打包产物
- [ ] 前端校验通过：`cd frontend && npm ci && npm run lint && npm test && npm run build`
- [ ] 后端编译与单元测试通过：`dotnet build Filer.sln -c Release && dotnet test Filer.sln -c Release --no-build --filter "Category!=Integration"`
- [ ] NFSv3 端到端集成测试通过（CI `integration-nfs` Job 或本地 Docker `compose.integration.yml`）。
- [ ] Windows 发布脚本验证通过（`scripts/build-release.ps1 -Version 1.0.0`）：
  - [ ] `Filer-1.0.0-win-x64-setup.exe`（Inno Setup 6 安装包，含开始菜单快捷方式、可选桌面快捷方式与干净卸载）
  - [ ] `Filer-1.0.0-win-x64-portable.zip`（解压后含 `Filer.Desktop.exe` 与 `dist/index.html`）
  - [ ] `SHA256SUMS.txt` 校验全部通过
- [ ] 目标 Windows 10/11 环境手工冒烟：
  - [ ] 首次启动正常加载本地磁盘、系统目录（桌面/文档/下载）与图标/列表/分栏/画廊四种视图
  - [ ] 四种视图中，选中文件按 `F2`、右键「重命名」或新建文件夹均可就地编辑名称；`Enter` 或失焦提交，`Esc` 取消，退出编辑后 `Enter` 可打开所选项
  - [ ] 分栏单击目录可在右侧预览并保留父列，双击或按 `Enter` 进入；各列排序一致，权限错误可就地重试，空目录和废纸篓仍有对应操作入口
  - [ ] 成功探测并挂载一台真实 Linux NFSv3 服务端，完成目录浏览、QuickLook 预览、POSIX 权限修改与跨卷复制/移动
  - [ ] 重启应用后 UI 偏好、标签页与已保存 NFS 挂载自动恢复
  - [ ] 在独立 Windows 测试账号、可用回收站的本地临时目录下运行 PowerShell：`$env:FILER_RUN_WINDOWS_RECYCLE='1'; dotnet test Filer.sln -c Release --filter FullyQualifiedName~WindowsRecycleBin_RestoreAndDiscardOnlyOwnDisposableItems`。该测试只选择自行创建的唯一临时路径，不清空回收站。
  - [ ] WebView2：将一次性文件及文件夹移入回收站，核对侧边栏计数、原路径、删除时间和大小。测试同名冲突及原目录缺失提示，取消操作后文件不变；多选还原、单条永久删除后与资源管理器一致。仅在回收站内全为一次性测试数据时测试清空与空状态。
  - [ ] 卸载后无残留进程与多余文件

### 1.3 文档与仓库就绪
- [x] `README.md` 与 `README.zh-CN.md` 已区分桌面应用 **Filer** 与底层协议库 **NfsSharp**，并补充安装方式、功能清单与快速连接指南。
- [x] `docs/nfs-troubleshooting.md` 已覆盖 Windows 防火墙、Linux `/etc/exports`（`insecure` / UID 映射）、`rpcbind` 与 `mountd` 端口说明。
- [x] `CHANGELOG.md` 已整理完整的 `[1.0.0]` 变更记录。
- [x] `backend/Directory.Build.props` 与 `frontend/package.json` 版本号均为 `1.0.0`。

---

## 2. 发布操作步骤

1. 确认 `main` 分支 CI（`CI` 工作流，含前后端单测与 NFSv3 集成测试）全绿。
2. 创建并推送版本 Tag：
   ```bash
   git checkout main
   git pull origin main
   git tag -a v1.0.0 -m "Release Filer v1.0.0"
   git push origin v1.0.0
   ```
3. 等待 `.github/workflows/release.yml` 自动完成 `verify` → `build-windows` → `release-draft`。
4. 在 GitHub Releases 中打开生成的 **Filer v1.0.0** Draft，将下方 Release Notes 模板与自动生成的 `SHA256SUMS.txt` 合并审校后点击 **Publish release**。
5. 发布后 `.github/workflows/sync-mirror.yml` 会自动将正式版元数据、安装包与 `SHA256SUMS.txt` 同步至腾讯云国内更新端点（也可在本地执行 `pwsh -File scripts/sync-tencent-mirror.ps1 -Tag v1.0.0` 手动同步）。
6. 从旧版本「偏好设置与诊断 → 检查更新」核对更新说明。浅色和深色下，标题与列表应分层显示，长链接应折行，SHA256 围栏代码块可独立横向滚动。仅 Filer 仓库、默认国内发布页和下方 WebView2 官方下载页的链接可通过桌面宿主打开；其他链接只显示文字。

---

## 3. v1.0.0 Release Notes 模板

```markdown
## Filer v1.0.0 (Windows x64)

Filer 是一款面向 Windows 的类 macOS 访达（Finder）统一文件管理中心，基于 **.NET 8 + WPF + WebView2** 与 **React + TypeScript** 构建，通过 [`NfsSharp.Client`](https://github.com/GaTTGeng/NfsSharp) 在同一窗口内无缝管理本地 Windows 磁盘与远程 Linux / NAS NFSv3 共享盘。

### 下载方式

- **标准安装包（推荐）**：`Filer-1.0.0-win-x64-setup.exe` — 支持当前用户或系统级安装、开始菜单/桌面快捷方式及干净卸载。
- **便携压缩包**：`Filer-1.0.0-win-x64-portable.zip` — 解压后直接运行 `Filer.Desktop.exe`，无需安装。
- **哈希校验文件**：`SHA256SUMS.txt`

### 核心亮点

- **本地 Windows 磁盘管理**：自动发现本地/可移动磁盘与容量统计，快捷访问桌面/文档/下载，支持 `FileSystemWatcher` 实时目录刷新、Windows 系统回收站、默认程序打开与资源管理器定位。
- **原生 NFSv3 (TCP) 支持（基于 NfsSharp）**：支持 Portmap 导出目录自动探测、`AUTH_SYS` UID/GID 配置、符号链接追踪、POSIX 权限矩阵可视化修改（`SETATTR`）及断线自动检测与一键重连。
- **统一异步传输引擎**：支持 Local ↔ Local、Local ↔ NFS、NFS ↔ NFS 流式复制与移动，内置冲突处理弹窗（覆盖/保留两者/跳过/全部应用）、实时速率进度与取消/重试队列。
- **QuickLook 快速预览**：选中文件按 `Space` 即可预览文本/代码、图片及音视频（支持 HTTP Range 流式播放与大文件安全截断）。
- **Finder 风格多视图与工作流**：支持多标签页、图标/列表/分栏（Miller Columns）/画廊视图、异步搜索、深浅色主题、完整快捷键以及应用偏好与挂载配置本地持久化。
- **开箱即用诊断体验**：启动前置检测 WebView2 Runtime 并提供下载引导；支持结构化滚动日志（`%LOCALAPPDATA%\Filer\logs`）一键打开。

### 系统要求

- Windows 10 / Windows 11 (64-bit)
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)（Windows 11 默认预装；如缺失，Filer 启动与安装阶段将自动引导下载）

### 已知范围与后续规划

- v1.0 专注于 **Windows 本地磁盘** 与 **NFSv3 (TCP)**。
- 将 NFS 挂载映射为 Windows 系统盘符（如 `W:\`，见 #19）、NFSv4.1 完整语义以及云盘/对象存储直连将在后续版本逐步推进。
- 首次连接 Linux / NAS NFSv3 遇到防火墙或权限问题，请参考 [NFSv3 连接与排障指南](https://github.com/GaTTGeng/Filer/blob/main/docs/nfs-troubleshooting.md)。
```
