# Contributing

Thank you for contributing to Filer!

## Development Setup

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Node.js 22+](https://nodejs.org/) and `npm`
- Windows 10/11 with WebView2 Runtime when running `Filer.Desktop`

### Frontend (`frontend/`)

```bash
cd frontend
npm install
npm run dev      # Vite dev server on http://localhost:3000
npm run lint     # TypeScript type check
npm run build    # Production build -> frontend/dist/
```

### Backend & Desktop Host (`backend/`)

```bash
dotnet restore Filer.sln
dotnet build Filer.sln --configuration Release --no-restore
dotnet test Filer.sln --configuration Release --no-build --no-restore
```

> [!NOTE]
> NFS protocol bugs or enhancements belong in [GaTTGeng/NfsSharp](https://github.com/GaTTGeng/NfsSharp). Filer consumes `NfsSharp.Client` via NuGet.

## GitHub Flow

`main` is the default branch and must remain buildable and releasable.

1. Update your local `main` from `origin/main`.
2. Create a short-lived feature branch from `main`.
3. Make focused commits and push your branch.
4. Open a pull request targeting `main` and link the relevant issue.
5. Wait for CI checks to pass and address review feedback.
6. Merge the pull request and delete the branch.

## Pull Requests

- Keep changes focused and well-scoped.
- Add or update unit tests in `backend/tests/Filer.Host.Tests` for backend/bridge changes.
- Verify `npm run lint && npm run build` in `frontend/` for frontend changes.
- Update documentation when changing directory layout, commands, or user-facing behavior.
