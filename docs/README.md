# Filer Documentation

## Overview

Filer is a Windows desktop file manager split cleanly into two top-level stacks:

- **`frontend/`** — React 19 + TypeScript + Tailwind CSS UI bundled by Vite. Communicates with the desktop host via `frontend/src/bridge/hostBridge.ts` (WebView2 `WebMessage` with Loopback HTTP/WebSocket fallback, plus standalone browser demo mode via `?demo=1`).
- **`backend/`** — .NET 10 solution (`Filer.sln`):
  - `backend/src/Filer.Host` — Cross-platform host core containing the JSON-RPC 2.0 `BridgeDispatcher`, session-authenticated `LoopbackBridgeServer` (`/health`, `/rpc`, `/ws`, `/stream/{id}` with HTTP Range support), local Windows storage & NFSv3 providers, unified async transfer engine, config/credential store, structured logging, and WebView2 runtime probe. References [`NfsSharp.Client`](https://www.nuget.org/packages/NfsSharp.Client) via NuGet.
  - `backend/src/Filer.Desktop` — Windows WPF + WebView2 desktop shell with frameless `WindowChrome`, Win32 maximize/drag interop, WebView2 runtime detection, Windows Recycle Bin / Shell integration, and virtual host mapping for packaged `frontend/dist/` assets.
  - `backend/tests/Filer.Host.Tests` — xUnit unit test suite covering the host bridge, storage providers, transfer engine, config store, diagnostics, and WebView2 probe.
- **`tests/`** — End-to-end integration test suite (`Filer.IntegrationTests`) running against a real Dockerized NFSv3 server (`compose.integration.yml`).
- **`packaging/` & `scripts/`** — Inno Setup 6 Windows installer definition (`packaging/windows/Filer.iss`) and unified release build scripts (`scripts/build-release.ps1` / `scripts/build-release.sh`).

## User & Release Guides

- [Feedback service and privacy boundaries (简体中文)](../services/feedback/README.md) — Private feedback collection, configuration, deployment and tests.
- [Feedback diagnostics and acceptance checklist (简体中文)](feedback-diagnostics.md) — Trace failures across desktop operations, storage, update checks, and the feedback inbox.
- [NFSv3 Connection & Troubleshooting Guide (简体中文)](nfs-troubleshooting.md) — Linux `/etc/exports` (`insecure`, UID/GID mapping), `rpcbind` / `mountd` ports, Windows & Linux firewall rules, and common error diagnostics.
- [v1.0.0 Release Notes & Pre-Release Checklist (简体中文)](release-checklist.md) — Pre-release verification items, tag release flow, and v1.0.0 Release Notes template.

## External Dependencies

- **[NfsSharp](https://github.com/GaTTGeng/NfsSharp)** — Managed .NET NFSv3/NFSv4 client SDK (`NfsSharp.Client` / `NfsSharp.Protocol`) consumed by Filer via NuGet. If you are looking to embed NFS client capabilities in your own .NET application or inspect RFC protocol internals, refer directly to the [NfsSharp documentation](https://github.com/GaTTGeng/NfsSharp/tree/master/docs).

## Repository Guides

- [README (English)](../README.md) / [README (简体中文)](../README.zh-CN.md)
- [Contributing guide](../CONTRIBUTING.md)
- [Security policy](../SECURITY.md)
- [Support](../SUPPORT.md)
- [Changelog](../CHANGELOG.md)
