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

### 预览通道（独立于上面的正式发布）

- 合并或推送到 `main` 只跑 CI，不发预览。需要发预览时，进入 GitHub **Actions → Publish Windows preview → Run workflow**，分支选择 `main`。流程只为点击时的那一个提交发布预览；在前端、后端及 NFS 集成检查通过后才打包，不补发中间提交。从其他分支或标签启动不会发布。正式发布和签名提升入口不变。
- 版本来自 `backend/Directory.Build.props`，标签为 `v<版本>-pre.g<6 位 SHA>`，说明及目标提交记录完整 SHA。GitHub 发布为预发布且不设为 Latest。同一标签只复用核验过的已发布版本，若两个提交前 6 位相同，已有标签不会被覆盖，发布会中止；待人工核查。残留草稿同样不覆盖。重跑镜像同步取已发布的原始文件，不使用重新构建的字节。 首次发布此格式前，按[切换手册](preview-tag-cutover.md)更新镜像和离线签名脚本；已装旧预览的 Windows 需要覆盖安装一次。
- **GitHub 预览保留规则**：每次发布使用当次所选提交对应的独立预览标签，不覆盖资产。确认新的预览 Release 已发布且含校验清单后，立即清理已验证为当前提交祖先的旧预览 Release 与其附件；保留 Git 标签，不触碰正式版、草稿或未匹配的发布。发布与清理串行，迟到或重跑的旧提交不会重建已退休的预览。既不等待国内镜像，也不改变国内镜像自身的保留规则。
- **上线前**：私有仓库的匿名 GitHub Releases API 可能不可用，须先准备国内预览源。不要给客户端添加仓库令牌，也不要把预览包交给正式版接收器。使用专用低权限账户、独立目录和 SSH 强制命令，限制该密钥只能执行下述接收命令（Python 3.11+，示例路径按实际部署调整）：

  ```text
  python3 -I /opt/filer/preview_release.py receive /srv/filer/updates/preview https://124.222.25.118:8443/filer/updates/preview
  ```

  服务端脚本来自 `scripts/preview_release.py`，由管理员维护；接收账户只可写末级 `preview` 目录，不可写脚本或正式通道。只经现有固定公钥的 HTTPS 服务暴露 `preview/releases/latest`、`preview/releases/tags/<标签>`、`preview/releases/download/<标签>/<文件>`，不开放暂存目录、目录列表或重定向。元数据禁用缓存，预览包按标签不可变。配置仓库密钥 `TENCENT_PREVIEW_SSH_KEY`、变量 `TENCENT_PREVIEW_SSH_HOST`（`用户@主机`，SSH 22）及 `TENCENT_PREVIEW_KNOWN_HOSTS`（独立核验过的完整主机公钥行）。缺少专用密钥时只警告、跳过预览镜像，不借用正式发布密钥。
- 正式回归才读取历史。国内正式源可在原有 `/filer/updates/releases/history` 提供按 GitHub Releases 列表格式返回的完整正式版 JSON 数组（不得混入预览路径）；旧接收器无此接口时退回 `/releases/latest`。GitHub 端分页查询，选取关闭后发布时间最早、具备安装包及校验清单的正式版。若 GitHub 私有且国内只提供最新版本，离线期间跨过多个正式版时只能返回当前可见的正式版，因此正式上线应补齐历史接口。
- 本地离线验证：`cd scripts && python3 -B -m unittest test_preview_release`。接入测试环境后对比 GitHub 与国内的标签、目标提交、发布时刻、安装包及清单，核实正式 `releases/latest` 未被更改，并确认旧包重传不会回退预览指针。
- Windows 安装版：从“偏好设置与诊断”开启预览，确认按发布时间与发布编号选版、下载、校验、传输时等待、取消和重试；快速反复切换或中途关闭不得启动旧包。关闭后不立即降级，等待关闭时刻之后的新正式版，重启或后台定期检查时自动回归；只有新版成功启动才清除等待状态。便携版仍需手动下载。安装范围、更新确认和恢复按下节验收。

### Windows 重启更新（`restart-v1`）

- 从 `v1.3.1` 验证下一条预览线时，先手动安装经校验的 `v1.3.2-pre.g<6 位 SHA>`，保留原安装范围。随后用不同提交发布下一版预览；确认客户端不会把已安装正式版本更低或同版的预览当作升级。
- 系统级安装：在应用内下载并完成 SHA-256 校验，点击「在资源管理器中显示安装包」，从本机运行安装器；UAC 由 Windows 处理。此路径不启动后台管理员进程，不会静默覆盖系统目录。出现取消或失败时确认旧版本仍可用。
- 发行包目前只有 SHA-256，不具备可信发行方签名。系统级无提示更新不得使用此校验值代替签名；等签名与 Windows 管理员一次性迁移机制就绪后，另行实机验收。

- 新版安装包的 `FileDescription` 必须为 `Filer Setup (restart-v1)`，`ProductVersion` 与版本相同。打包脚本检查安装器和桌面 DLL 的版本。旧基座（含 v1.3.0）不会识别新协议，需先通过标准安装器按原范围升级一次；旧包不能用作隔离更新。镜像和 GitHub 都须提供同一可信发布目录下的 `Filer-<版本>-win-x64-setup.exe` 和 `SHA256SUMS.txt`，路径为 `releases/download/<标签>/`。
- 支持已登记的 Windows x64 当前用户安装，使用普通权限、本地非重解析目录。系统级、提升运行、安装范围不明或不支持协议的标准版，在应用内下载并校验后定位安装程序，遵循 Windows 提示手动安装；便携版使用发布页的 ZIP。没有新增服务、计划任务或开机重试。
- 后台下载、校验并缓存；传输队列空闲后锁定安装包并复验。正常关闭窗口、保存状态并释放宿主服务后，原进程等待 Inno 在安装根的独立新目录中解包，不覆盖基座，不重写卸载项、快捷方式或范围。新进程由原进程按原权限直接启动。仅当安装成功、版本和目录一致、前端恢复后，才原子切换至新版本。旧快捷方式仍指向基座，系统卸载项显示基座版本，实际版本以 Filer 设置为准。
- 启动失败只尝试一次返回原入口；启动慢时不强制结束或再开窗口。未确认的同版不会自动重试，可手动重试。若已激活版本后来损坏，可用安装根下的 `Filer.Desktop.exe --recovery` 只启动基座，再按原安装范围手动修复。卸载时清理隔离目录；用户配置保持原位置。

在独立 Windows 10/11 测试账号中使用测试包及隔离更新源逐项记录结果，不能以交叉编译或模拟测试代替：

- [ ] 正式版 → 正式版：开启启动检查，确认后台准备就绪后只需点击“重启更新”，不出现向导；核对版本、恢复开关、活动标签页、窗口位置及挂载，退出后从旧快捷方式再次启动。检查安装路径含空格、卸载入口、桌面图标及卸载清理。
- [ ] 正式版 → 预览 → 下一正式版：核对目标版本、用户权限、成功启动后才结束回归等待；在下载中切换通道、开始传输、等待时取消、再次重试，确保不丢传输或套用旧结果。
- [ ] 修改校验清单、替换缓存、断网、拒绝写入：下载或校验失败时不关闭窗口。分别在关闭前、安装中、待首次启动确认时中断，核对旧版可用、不自动循环；模拟安装非零退出、进程启动失败和前端未就绪。
- [ ] 系统级、管理员启动、旧包和便携版：提示手动操作，不静默覆盖、不改权限、不绕过系统提示。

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
