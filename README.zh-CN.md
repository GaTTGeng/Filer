# Filer

[English](README.md) | 简体中文

**Filer** 是一款面向 Windows 的类 macOS 访达（Finder）统一文件管理中心，采用 **.NET 8 + WPF + WebView2** 作为桌面宿主壳、**React + TypeScript + Tailwind CSS** 构建前端界面。它在一个工作区内统一管理 Windows 本地磁盘与远程 NFS 共享盘，并通过 NuGet 引用 [`NfsSharp.Client`](https://github.com/GaTTGeng/NfsSharp) 提供托管 NFS 协议能力。

> [!NOTE]
> 本仓库仅通过 NuGet 引用 [`NfsSharp.Client`](https://www.nuget.org/packages/NfsSharp.Client)。底层 NFS 协议库本身位于独立仓库 [GaTTGeng/NfsSharp](https://github.com/GaTTGeng/NfsSharp) 中开发与维护。

## 仓库目录结构

```text
Filer/
├── Filer.sln                        # .NET 后端与桌面宿主解决方案
├── NuGet.config                     # NuGet 包源配置
├── frontend/                        # React + Vite + TypeScript 前端工程
│   ├── index.html
│   ├── package.json
│   ├── tsconfig.json
│   ├── vite.config.ts
│   └── src/
│       ├── bridge/                  # WebView2 / Loopback HTTP+WS RPC 客户端
│       ├── components/              # 类访达 UI 组件
│       ├── data/                    # 初始/原型数据（M2-M4 逐步替换为真实后端数据）
│       ├── assets/                  # 静态预览资源
│       └── utils/
├── backend/                         # .NET 8 后端与桌面宿主工程
│   ├── Directory.Build.props
│   ├── src/
│   │   ├── Filer.Host/              # 跨平台 JSON-RPC 调度器、Loopback HTTP/WS 服务与宿主核心
│   │   └── Filer.Desktop/           # Windows WPF + WebView2 桌面宿主壳
│   └── tests/
│       └── Filer.Host.Tests/        # 后端核心与桥接层 xUnit 单元测试
└── docs/                            # 项目文档
```

## 环境要求

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（用于构建 `Filer.Host`、`Filer.Desktop` 与运行后端测试）
- [Node.js 22+](https://nodejs.org/) 与 `npm`（用于前端开发与打包）
- Windows 10/11 及 Microsoft Edge WebView2 Runtime（运行 `Filer.Desktop` 所需；`Filer.Host` 与 `Filer.Host.Tests` 支持跨平台构建与测试）

## 快速开始

### 1. 前端开发与构建

```bash
cd frontend
npm install
npm run dev      # 启动 Vite 开发服务器（http://localhost:3000）
npm run lint     # TypeScript 类型检查（tsc --noEmit）
npm run build    # 生产构建，输出至 frontend/dist/
```

### 2. 后端构建与测试

```bash
dotnet restore Filer.sln
dotnet build Filer.sln --configuration Release --no-restore
dotnet test Filer.sln --configuration Release --no-build --no-restore
```

当 `frontend/dist/index.html` 存在时，构建 `backend/src/Filer.Desktop` 会自动将 `frontend/dist/` 复制到桌面输出目录的 `dist/` 中。

### 3. 在 Windows 上运行 `Filer.Desktop`

- **开发模式**（Debug 默认，或传入 `--dev` / `FILER_UI_MODE=dev`）：连接本地 Vite 开发服务器 `http://localhost:3000`（可通过 `--dev-url` 或 `FILER_DEV_SERVER_URL` 覆盖）。
- **发布模式**（Release 默认，或传入 `--prod` / `FILER_UI_MODE=prod`）：通过 WebView2 虚拟主机映射加载本地 `dist/` 静态资源（`https://app.filer.local/index.html`，可通过 `--dist-dir` 或 `FILER_DIST_DIR` 覆盖）。

## 文档导航

- [文档索引](docs/README.md)
- [贡献指南](CONTRIBUTING.md)
- [问题反馈与支持](SUPPORT.md)
- [安全策略](SECURITY.md)
- [变更日志](CHANGELOG.md)

## 相关项目

- [NfsSharp](https://github.com/GaTTGeng/NfsSharp) — Filer 所引用的托管 .NET NFS 客户端 SDK（`NfsSharp.Client` / `NfsSharp.Protocol`）。

## 许可证

MIT — 详见 [LICENSE](LICENSE)。
