#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Unified build and Windows release packaging script for Filer.

.DESCRIPTION
    1. Runs frontend `npm ci && npm run build` (producing `frontend/dist`).
    2. Publishes `Filer.Desktop` (`win-x64`, self-contained by default) with embedded frontend `dist/`.
    3. Creates portable archive `Filer-<Version>-win-x64-portable.zip`.
    4. Builds Inno Setup installer `Filer-<Version>-win-x64-setup.exe` (unless `-SkipInstaller`).
    5. Generates `SHA256SUMS.txt` for all produced release artifacts.

.EXAMPLE
    pwsh -File scripts/build-release.ps1 -Version 1.0.0
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputDir = "",
    [switch]$FrameworkDependent,
    [switch]$SkipFrontend,
    [switch]$SkipInstaller,
    [switch]$RequireMachineUpdater
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$FrontendDir = Join-Path $RepoRoot "frontend"
$FrontendDistDir = Join-Path $FrontendDir "dist"
$DesktopProject = Join-Path $RepoRoot "backend\src\Filer.Desktop\Filer.Desktop.csproj"
$UpdaterProject = Join-Path $RepoRoot "backend/src/Filer.MachineUpdater/Filer.MachineUpdater.csproj"
$InnoScript = Join-Path $RepoRoot "packaging\windows\Filer.iss"

$CleanVersion = $Version.TrimStart("v", "V")
if ([string]::IsNullOrWhiteSpace($CleanVersion)) {
    throw "Version cannot be empty."
}

$ArtifactsRoot = Join-Path $RepoRoot "artifacts"
$PublishDir = Join-Path $ArtifactsRoot "publish\$Runtime"
$StagingRoot = Join-Path $ArtifactsRoot "staging"
$ReleaseDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $ArtifactsRoot "release"
} else {
    $OutputDir
}

function Invoke-CheckedCommand {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $RepoRoot
    )

    Write-Host ">>> $FilePath $($Arguments -join ' ')" -ForegroundColor Cyan
    Push-Location $WorkingDirectory
    try {
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($Arguments -join ' ')"
        }
    } finally {
        Pop-Location
    }
}

function Find-InnoSetupCompiler {
    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }

    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    return $null
}

Write-Host "=== Filer Release Build (Version=$CleanVersion, Configuration=$Configuration, Runtime=$Runtime) ===" -ForegroundColor Green

# 1. Build frontend
if (-not $SkipFrontend) {
    $lockfile = Join-Path $FrontendDir "package-lock.json"
    if (Test-Path $lockfile) {
        Invoke-CheckedCommand -FilePath "npm" -Arguments @("--prefix", $FrontendDir, "ci") -WorkingDirectory $FrontendDir
    } else {
        Write-Warning "frontend/package-lock.json not found; falling back to 'npm install'."
        Invoke-CheckedCommand -FilePath "npm" -Arguments @("--prefix", $FrontendDir, "install") -WorkingDirectory $FrontendDir
    }

    Invoke-CheckedCommand -FilePath "npm" -Arguments @("--prefix", $FrontendDir, "run", "build") -WorkingDirectory $FrontendDir
}

$frontendIndex = Join-Path $FrontendDistDir "index.html"
if (-not (Test-Path $frontendIndex)) {
    throw "Frontend build output not found: $frontendIndex"
}

# 2. Clean previous publish & release directories
if (Test-Path $PublishDir) {
    Remove-Item -Path $PublishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
New-Item -ItemType Directory -Path $ReleaseDir -Force | Out-Null

# 3. Publish .NET desktop host
$selfContainedArg = if ($FrameworkDependent) { "false" } else { "true" }
$publishArgs = @(
    "publish",
    $DesktopProject,
    "--configuration", $Configuration,
    "--runtime", $Runtime,
    "--self-contained", $selfContainedArg,
    "-p:Version=$CleanVersion",
    "-p:DebugSymbols=false",
    "-p:DebugType=none",
    "--output", $PublishDir
)
Invoke-CheckedCommand -FilePath "dotnet" -Arguments $publishArgs

# 4. Verify frontend dist is bundled inside publish directory
$publishedDistDir = Join-Path $PublishDir "dist"
$publishedIndex = Join-Path $publishedDistDir "index.html"
if (-not (Test-Path $publishedIndex)) {
    Write-Host "Copying frontend/dist into publish directory..." -ForegroundColor Yellow
    New-Item -ItemType Directory -Path $publishedDistDir -Force | Out-Null
    Copy-Item -Path (Join-Path $FrontendDistDir "*") -Destination $publishedDistDir -Recurse -Force
}

$publishedExe = Join-Path $PublishDir "Filer.Desktop.exe"
if (-not (Test-Path $publishedExe)) {
    throw "Published executable not found: $publishedExe"
}
if (-not (Test-Path $publishedIndex)) {
    throw "Published frontend entry not found: $publishedIndex"
}

$desktopDll = Join-Path $PublishDir "Filer.Desktop.dll"
$desktopVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($desktopDll).ProductVersion
if (($desktopVersion -split '\+', 2)[0] -cne ($CleanVersion -split '\+', 2)[0]) {
    throw "Desktop version does not match the restart payload: $desktopVersion"
}

# Bundle built-in WebDAV gateway binary (OpenList) if staged in artifacts/gateway
$stagedGatewayExe = Join-Path $ArtifactsRoot "gateway\openlist.exe"
if (Test-Path $stagedGatewayExe) {
    $publishedGatewayDir = Join-Path $PublishDir "gateway"
    New-Item -ItemType Directory -Path $publishedGatewayDir -Force | Out-Null
    Copy-Item -Path $stagedGatewayExe -Destination (Join-Path $publishedGatewayDir "openlist.exe") -Force
    foreach ($name in @("OPENLIST-LICENSE.txt", "OPENLIST-SOURCE.md", "windows-google-proxy.patch", "prepare.sh")) {
        $doc = Join-Path $ArtifactsRoot "gateway\$name"
        if (Test-Path $doc) {
            Copy-Item -Path $doc -Destination (Join-Path $publishedGatewayDir $name) -Force
        }
    }
    Write-Host "Bundled built-in WebDAV gateway binary: gateway\openlist.exe" -ForegroundColor Green
}

# Include LICENSE and README in distributed directory
foreach ($docFile in @("LICENSE", "README.md", "README.zh-CN.md")) {
    $srcDoc = Join-Path $RepoRoot $docFile
    if (Test-Path $srcDoc) {
        Copy-Item -Path $srcDoc -Destination $PublishDir -Force
    }
}

# 5. Package portable ZIP archive
$portableRootName = "Filer-$CleanVersion-$Runtime"
$portableStagingDir = Join-Path $StagingRoot $portableRootName
$portableZipPath = Join-Path $ReleaseDir "Filer-$CleanVersion-$Runtime-portable.zip"

if (Test-Path $portableStagingDir) {
    Remove-Item -Path $portableStagingDir -Recurse -Force
}
New-Item -ItemType Directory -Path $portableStagingDir -Force | Out-Null
Copy-Item -Path (Join-Path $PublishDir "*") -Destination $portableStagingDir -Recurse -Force

if (Test-Path $portableZipPath) {
    Remove-Item -Path $portableZipPath -Force
}
Write-Host ">>> Creating portable archive: $portableZipPath" -ForegroundColor Cyan
Compress-Archive -Path $portableStagingDir -DestinationPath $portableZipPath -CompressionLevel Optimal

# 6. Build Inno Setup installer (.exe)
$producedFiles = [System.Collections.Generic.List[string]]::new()
$producedFiles.Add($portableZipPath)

if (-not $SkipInstaller) {
    $iscc = Find-InnoSetupCompiler
    if (-not $iscc) {
        throw "Inno Setup 6 compiler (ISCC.exe) was not found. Install Inno Setup 6 or pass -SkipInstaller."
    }

    $installerExePath = Join-Path $ReleaseDir "Filer-$CleanVersion-$Runtime-setup.exe"
    if (Test-Path $installerExePath) {
        Remove-Item -Path $installerExePath -Force
    }

    $innoArgs = @(
        "/DMyAppVersion=$CleanVersion",
        "/DPublishDir=$PublishDir",
        "/DOutputDir=$ReleaseDir"
    )
    if ($env:FILER_MACHINE_PUBLIC_KEY_PEM) {
        $pem = $env:FILER_MACHINE_PUBLIC_KEY_PEM.Trim()
        if ($pem -notmatch '\A-----BEGIN PUBLIC KEY-----[\r\n]+[A-Za-z0-9+/=\r\n]+-----END PUBLIC KEY-----\z' -or
            $pem.Length -gt 8192) {
            throw "FILER_MACHINE_PUBLIC_KEY_PEM must contain only an SPKI public key."
        }
        $updaterDir = Join-Path $ArtifactsRoot "publish/machine-updater"
        if (Test-Path $updaterDir) { Remove-Item -Recurse -Force $updaterDir }
        Invoke-CheckedCommand -FilePath "dotnet" -Arguments @(
            "publish", $UpdaterProject, "--configuration", $Configuration, "--runtime", "win-x64",
            "--self-contained", "true", "-p:Version=$CleanVersion", "--output", $updaterDir
        )
        [IO.File]::WriteAllText((Join-Path $updaterDir "machine-update-public.pem"), $pem + "`n")
        if (-not (Test-Path (Join-Path $updaterDir "Filer.MachineUpdater.exe"))) {
            throw "Machine update service executable missing."
        }
        $innoArgs += "/DMachineUpdaterDir=$updaterDir"
    } elseif ($RequireMachineUpdater) {
        throw "Set FILER_MACHINE_PUBLIC_KEY_PEM to the release public key before packaging a 1.4.0+ installer."
    }
    Invoke-CheckedCommand -FilePath $iscc -Arguments ($innoArgs + @($InnoScript))

    if (-not (Test-Path $installerExePath)) {
        throw "Expected installer was not produced: $installerExePath"
    }

    # The desktop host will never send a legacy in-place installer to a restart slot.
    $identity = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($installerExePath)
    # Inno Setup 6.7 leaves ASCII space padding in its version resource strings.
    $description = ([string]$identity.FileDescription).TrimEnd([char]' ')
    $productVersion = ([string]$identity.ProductVersion).TrimEnd([char]' ')
    if ($description -cne "Filer Setup (restart-v1)" -or $productVersion -cne $CleanVersion) {
        throw "Invalid installer resources: description='$description', version='$productVersion', expected version='$CleanVersion'."
    }
    $producedFiles.Add($installerExePath)
}

# 7. Generate SHA256SUMS.txt
$checksumPath = Join-Path $ReleaseDir "SHA256SUMS.txt"
$checksumLines = foreach ($file in ($producedFiles | Sort-Object { Split-Path $_ -Leaf })) {
    $hash = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = Split-Path $file -Leaf
    "$hash  $name"
}
[System.IO.File]::WriteAllLines($checksumPath, $checksumLines, [System.Text.UTF8Encoding]::new($false))

Write-Host "=== Release artifacts ready in: $ReleaseDir ===" -ForegroundColor Green
Get-Content $checksumPath | ForEach-Object { Write-Host "  $_" }
