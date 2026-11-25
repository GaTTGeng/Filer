# Filer

English | [简体中文](README.zh-CN.md)

**Filer** is a macOS Finder-inspired unified file manager for Windows, built with a **.NET 8 + WPF + WebView2** desktop host and a **React + TypeScript + Tailwind CSS** frontend. It manages local Windows volumes and remote NFS shares in one workspace, using [`NfsSharp.Client`](https://github.com/GaTTGeng/NfsSharp) via NuGet for managed NFS protocol access.

> [!NOTE]
> Filer consumes [`NfsSharp.Client`](https://www.nuget.org/packages/NfsSharp.Client) as a NuGet dependency. The NFS protocol library itself is developed and maintained in the separate [GaTTGeng/NfsSharp](https://github.com/GaTTGeng/NfsSharp) repository.

## Repository Structure

```text
Filer/
├── Filer.sln                        # .NET solution for backend and desktop host
├── NuGet.config                     # NuGet package sources
├── frontend/                        # React + Vite + TypeScript UI
│   ├── index.html
│   ├── package.json
│   ├── tsconfig.json
│   ├── vite.config.ts
│   └── src/
│       ├── bridge/                  # WebView2 / Loopback HTTP+WS RPC client
│       ├── components/              # Finder-style UI components
│       ├── data/                    # Initial/mock workspace data (being replaced in M2-M4)
│       ├── assets/                  # Static preview assets
│       └── utils/
├── backend/                         # .NET 8 desktop host and bridge services
│   ├── Directory.Build.props
│   ├── src/
│   │   ├── Filer.Host/              # Cross-platform JSON-RPC dispatcher, loopback HTTP/WS server, host helpers
│   │   └── Filer.Desktop/           # Windows WPF + WebView2 desktop shell
│   └── tests/
│       └── Filer.Host.Tests/        # xUnit tests for host & bridge core
└── docs/                            # Project documentation
```

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (for building `Filer.Host`, `Filer.Desktop`, and running backend tests)
- [Node.js 22+](https://nodejs.org/) and `npm` (for developing and building the frontend)
- Windows 10/11 with Microsoft Edge WebView2 Runtime (required to run `Filer.Desktop`; `Filer.Host` and `Filer.Host.Tests` run cross-platform)

## Quick Start

### 1. Frontend

```bash
cd frontend
npm install
npm run dev      # Start Vite dev server at http://localhost:3000
npm run lint     # TypeScript type-check (tsc --noEmit)
npm run build    # Production build -> frontend/dist/
```

### 2. Backend & Desktop Host

```bash
dotnet restore Filer.sln
dotnet build Filer.sln --configuration Release --no-restore
dotnet test Filer.sln --configuration Release --no-build --no-restore
```

When `frontend/dist/index.html` exists, building `backend/src/Filer.Desktop` automatically bundles `frontend/dist/` into the desktop output directory (`dist/`).

### 3. Running `Filer.Desktop` on Windows

- **Development mode** (Debug build default, or `--dev` / `FILER_UI_MODE=dev`): loads the Vite dev server at `http://localhost:3000` (override with `--dev-url` or `FILER_DEV_SERVER_URL`).
- **Production mode** (Release build default, or `--prod` / `FILER_UI_MODE=prod`): serves `dist/` via WebView2 virtual host mapping (`https://app.filer.local/index.html`, override with `--dist-dir` or `FILER_DIST_DIR`).

## Documentation

- [Documentation index](docs/README.md)
- [Contributing guide](CONTRIBUTING.md)
- [Support](SUPPORT.md)
- [Security policy](SECURITY.md)
- [Changelog](CHANGELOG.md)

## Related Projects

- [NfsSharp](https://github.com/GaTTGeng/NfsSharp) — Managed .NET NFS client SDK (`NfsSharp.Client` / `NfsSharp.Protocol`) used by Filer for NFSv3/NFSv4 connectivity.

## License

MIT — see [LICENSE](LICENSE).
