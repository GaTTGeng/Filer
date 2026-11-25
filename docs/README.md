# Filer Documentation

## Overview

Filer is split cleanly into two top-level stacks:

- **`frontend/`** — React 19 + TypeScript + Tailwind CSS UI bundled by Vite. Communicates with the desktop host via `frontend/src/bridge/hostBridge.ts` (WebView2 `WebMessage` with Loopback HTTP/WebSocket fallback, plus standalone browser preview mode).
- **`backend/`** — .NET 8 solution (`Filer.sln`):
  - `backend/src/Filer.Host` — Cross-platform host core containing the JSON-RPC 2.0 `BridgeDispatcher`, session-authenticated `LoopbackBridgeServer` (`/health`, `/rpc`, `/ws`, `/stream/{id}` with HTTP Range support), and `FrontendTargetResolver`. References [`NfsSharp.Client`](https://www.nuget.org/packages/NfsSharp.Client) via NuGet.
  - `backend/src/Filer.Desktop` — Windows WPF + WebView2 desktop shell with frameless `WindowChrome`, Win32 maximize/drag interop, and virtual host mapping for packaged `frontend/dist/` assets.
  - `backend/tests/Filer.Host.Tests` — xUnit test suite covering the dispatcher, loopback bridge server, and frontend target resolution.

## External Dependencies

- **[NfsSharp](https://github.com/GaTTGeng/NfsSharp)** — Managed .NET NFSv3/NFSv4 client library consumed via NuGet (`NfsSharp.Client`). For NFS protocol internals, RFC compatibility, and SDK documentation, refer directly to the [NfsSharp documentation](https://github.com/GaTTGeng/NfsSharp/tree/master/docs).

## Repository Guides

- [README (English)](../README.md) / [README (简体中文)](../README.zh-CN.md)
- [Contributing guide](../CONTRIBUTING.md)
- [Security policy](../SECURITY.md)
- [Support](../SUPPORT.md)
- [Changelog](../CHANGELOG.md)
