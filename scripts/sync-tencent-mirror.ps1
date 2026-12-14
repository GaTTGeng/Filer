#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Syncs a Filer release (metadata + binaries + SHA256SUMS.txt) to the Tencent Cloud domestic update mirror.

.DESCRIPTION
    Packages release metadata (`meta.json`) and release artifacts (`assets/*`, including `SHA256SUMS.txt`)
    into a tar stream and uploads them over SSH to `/usr/local/bin/filer-mirror-receive.py` on the mirror host.
    The server verifies every file against `SHA256SUMS.txt` before atomically updating `releases/latest`.

    Can either:
    - Pull an existing GitHub Release via `gh` CLI (when `-AssetsDir` is omitted), or
    - Push local release artifacts produced by `scripts/build-release.ps1` (when `-AssetsDir` is provided).

.EXAMPLE
    pwsh -File scripts/sync-tencent-mirror.ps1 -Tag v1.0.1

.EXAMPLE
    pwsh -File scripts/sync-tencent-mirror.ps1 -Tag v1.2.0 -AssetsDir artifacts/release -IdentityFile ~/.ssh/id_ed25519
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Tag,

    [string]$AssetsDir = "",
    [string]$Title = "",
    [string]$ReleaseNotes = "",
    [string]$ReleaseNotesFile = "",
    [string]$PublishedAtUtc = "",
    [switch]$Prerelease,
    [string]$Repo = "",

    [string]$MirrorHost = "124.222.25.118",
    [int]$MirrorSshPort = 22,
    [string]$MirrorUser = "ubuntu",
    [string]$IdentityFile = "",
    [string]$PublicBaseUrl = "https://124.222.25.118:8443/filer/updates",
    [string]$PinnedSpkiSha256 = "a199d804f898f405e6eeb61177cccb61b39f345bb81997fcdd9107aeb98b09c3",
    [switch]$SkipHttpVerify
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$NormalizedTag = if ($Tag.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
    "v" + $Tag.Substring(1)
} else {
    "v$Tag"
}

if ($Prerelease -or $NormalizedTag -match '-release(\.|$)') {
    throw "Preview builds cannot be sent to the stable mirror."
}

$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("filer-mirror-sync-" + [Guid]::NewGuid().ToString("N"))
$StageAssetsDir = Join-Path $TempRoot "assets"
New-Item -ItemType Directory -Path $StageAssetsDir -Force | Out-Null

try {
    $metaName = $Title
    $metaBody = $ReleaseNotes
    $metaPublishedAt = $PublishedAtUtc
    $metaPrerelease = [bool]$Prerelease

    if (-not [string]::IsNullOrWhiteSpace($ReleaseNotesFile)) {
        $metaBody = [System.IO.File]::ReadAllText((Resolve-Path $ReleaseNotesFile).Path, [System.Text.Encoding]::UTF8)
    }

    if ([string]::IsNullOrWhiteSpace($AssetsDir)) {
        Write-Host ">>> Fetching GitHub Release $NormalizedTag via gh CLI..." -ForegroundColor Cyan
        $repoArgs = if ([string]::IsNullOrWhiteSpace($Repo)) { @() } else { @("--repo", $Repo) }

        $viewJson = & gh release view $NormalizedTag @repoArgs --json tagName,name,body,publishedAt,isDraft,isPrerelease
        if ($LASTEXITCODE -ne 0) {
            throw "gh release view failed for $NormalizedTag (exit $LASTEXITCODE)."
        }
        $ghRelease = $viewJson | ConvertFrom-Json
        if ($ghRelease.isDraft) {
            throw "Release $NormalizedTag is still a Draft on GitHub. Publish it before syncing to the public mirror."
        }

        if ([string]::IsNullOrWhiteSpace($metaName)) { $metaName = $ghRelease.name }
        if ([string]::IsNullOrWhiteSpace($metaBody)) { $metaBody = $ghRelease.body }
        if ([string]::IsNullOrWhiteSpace($metaPublishedAt) -and $ghRelease.publishedAt) {
            $metaPublishedAt = ([DateTimeOffset]$ghRelease.publishedAt).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
        }
        if ($ghRelease.isPrerelease) { throw "Prereleases cannot be sent to the stable mirror." }

        & gh release download $NormalizedTag @repoArgs --dir $StageAssetsDir --clobber
        if ($LASTEXITCODE -ne 0) {
            throw "gh release download failed for $NormalizedTag (exit $LASTEXITCODE)."
        }
    } else {
        $resolvedAssets = (Resolve-Path $AssetsDir).Path
        Write-Host ">>> Staging local release assets from $resolvedAssets..." -ForegroundColor Cyan
        Get-ChildItem -Path $resolvedAssets -File | ForEach-Object {
            Copy-Item -Path $_.FullName -Destination (Join-Path $StageAssetsDir $_.Name) -Force
        }
    }

    $sumsFile = Join-Path $StageAssetsDir "SHA256SUMS.txt"
    if (-not (Test-Path $sumsFile)) {
        throw "SHA256SUMS.txt is missing in staged assets ($StageAssetsDir)."
    }

    if ([string]::IsNullOrWhiteSpace($metaName)) {
        $metaName = "Filer $NormalizedTag"
    }
    if ([string]::IsNullOrWhiteSpace($metaPublishedAt)) {
        $metaPublishedAt = [DateTimeOffset]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
    }

    $metaObj = [ordered]@{
        tag_name     = $NormalizedTag
        name         = $metaName
        body         = $metaBody
        draft        = $false
        prerelease   = $metaPrerelease
        published_at = $metaPublishedAt
    }

    $metaPath = Join-Path $TempRoot "meta.json"
    $metaJson = $metaObj | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($metaPath, $metaJson, [System.Text.UTF8Encoding]::new($false))

    $tarPath = Join-Path $TempRoot "release-bundle.tar"
    & tar -cf $tarPath -C $TempRoot "meta.json" "assets"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $tarPath)) {
        throw "Failed to create release bundle tar archive."
    }

    $bundleSizeMb = [Math]::Round((Get-Item $tarPath).Length / 1MB, 2)
    Write-Host ">>> Uploading $NormalizedTag ($bundleSizeMb MB) to ${MirrorUser}@${MirrorHost}:${MirrorSshPort}..." -ForegroundColor Cyan

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = "ssh"
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    foreach ($arg in @(
        "-p", "$MirrorSshPort",
        "-o", "BatchMode=yes",
        "-o", "StrictHostKeyChecking=accept-new",
        "-o", "ConnectTimeout=15"
    )) {
        $psi.ArgumentList.Add($arg)
    }

    if (-not [string]::IsNullOrWhiteSpace($IdentityFile)) {
        $resolvedKey = (Resolve-Path $IdentityFile).Path
        $psi.ArgumentList.Add("-i")
        $psi.ArgumentList.Add($resolvedKey)
    }

    $psi.ArgumentList.Add("${MirrorUser}@${MirrorHost}")
    $psi.ArgumentList.Add("/usr/local/bin/filer-mirror-receive.py")

    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) {
        throw "Failed to start ssh process."
    }

    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()

    $fs = [System.IO.File]::OpenRead($tarPath)
    try {
        $fs.CopyTo($proc.StandardInput.BaseStream)
        $proc.StandardInput.BaseStream.Flush()
    } finally {
        $fs.Dispose()
        $proc.StandardInput.Close()
    }

    $proc.WaitForExit()
    $stdoutText = $stdoutTask.GetAwaiter().GetResult().Trim()
    $stderrText = $stderrTask.GetAwaiter().GetResult().Trim()

    if (-not [string]::IsNullOrWhiteSpace($stdoutText)) {
        Write-Host $stdoutText
    }
    if ($proc.ExitCode -ne 0) {
        throw "Remote mirror publish failed (exit $($proc.ExitCode)): $stderrText"
    }

    if (-not $SkipHttpVerify -and -not [string]::IsNullOrWhiteSpace($PublicBaseUrl)) {
        $trimmedBase = $PublicBaseUrl.TrimEnd("/")
        $tagUrl = "$trimmedBase/releases/tags/$NormalizedTag"
        Write-Host ">>> Verifying mirror HTTPS endpoint: $tagUrl" -ForegroundColor Cyan

        if (-not ("FilerMirrorHttpsVerifier" -as [type])) {
            Add-Type -TypeDefinition @"
using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

public static class FilerMirrorHttpsVerifier
{
    public static string GetString(string url, string pinnedHost, string pinnedSpkiSha256, int timeoutSeconds)
    {
        using var handler = new HttpClientHandler();
        if (!string.IsNullOrWhiteSpace(pinnedSpkiSha256))
        {
            var expectedBytes = Convert.FromHexString(pinnedSpkiSha256.Trim());
            handler.ServerCertificateCustomValidationCallback = (request, cert, _, sslErrors) =>
            {
                if (cert is null)
                {
                    return false;
                }

                if (string.Equals(request.RequestUri?.Host, pinnedHost, StringComparison.OrdinalIgnoreCase))
                {
                    if ((sslErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    {
                        return false;
                    }

                    var nowUtc = DateTime.UtcNow;
                    if (nowUtc < cert.NotBefore.ToUniversalTime() || nowUtc > cert.NotAfter.ToUniversalTime())
                    {
                        return false;
                    }

                    var actualBytes = SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo());
                    return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
                }

                return sslErrors == SslPolicyErrors.None;
            };
        }

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
        };
        return client.GetStringAsync(url).GetAwaiter().GetResult();
    }
}
"@
        }

        $jsonText = [FilerMirrorHttpsVerifier]::GetString($tagUrl, $MirrorHost, $PinnedSpkiSha256, 15)
        $resp = $jsonText | ConvertFrom-Json
        if ($resp.tag_name -ne $NormalizedTag) {
            throw "Mirror verification mismatch: expected tag_name=$NormalizedTag, got $($resp.tag_name)"
        }
        Write-Host "=== Verified domestic HTTPS mirror for $NormalizedTag ($($resp.assets.Count) assets) ===" -ForegroundColor Green
    }
} finally {
    if (Test-Path $TempRoot) {
        Remove-Item -Path $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
