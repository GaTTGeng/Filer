# Changelog

All notable changes to Filer will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Windows desktop host shell (`Filer.Desktop`, WPF + WebView2) and cross-platform JSON-RPC / loopback HTTP+WebSocket bridge (`Filer.Host`) with unit tests (`Filer.Host.Tests`).
- React + TypeScript + Tailwind CSS Finder-inspired desktop UI with WebView2/Loopback host bridge integration and native window controls.

### Changed

- Reorganized the repository to separate `frontend/` and `backend/` into dedicated directories managed by `Filer.sln`.
- Replaced embedded `NfsSharp` source projects with a NuGet `PackageReference` to `NfsSharp.Client`.
- Replaced migrated `NfsSharp` documentation, CI workflows, and GitHub templates with Filer-specific ones.
