<#
.SYNOPSIS
    Build the two single-file HfsSharp UI pages and write gzip artefacts to src/HfsSharp/WebUI.

.DESCRIPTION
    1. Install dependencies in web-quasar/ (npm ci when package-lock.json exists, else npm install)
    2. npm run typecheck
    3. Vite single-file builds for admin and frontend
    4. scripts/postbuild.mjs writes admin.index.html.gz and frontend.index.html.gz
    Artefacts are checked in so daily dotnet build/publish does not require Node.

.PARAMETER SkipInstall
    Skip dependency installation when node_modules is already present.
#>
[CmdletBinding()]
param([switch]$SkipInstall)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$webRoot = Join-Path $repoRoot 'web-quasar'
if (-not (Test-Path -LiteralPath $webRoot)) {
    throw "Frontend project not found: $webRoot"
}

Push-Location $webRoot
try {
    if (-not $SkipInstall) {
        if (Test-Path 'package-lock.json') {
            Write-Host '==> npm ci' -ForegroundColor Cyan
            npm ci --include=dev --no-audit --no-fund
        }
        else {
            Write-Host '==> npm install' -ForegroundColor Cyan
            npm install --include=dev --no-audit --no-fund
        }
        if ($LASTEXITCODE -ne 0) {
            throw "Dependency install failed (exit $LASTEXITCODE)"
        }
    }

    Write-Host '==> npm run typecheck' -ForegroundColor Cyan
    npm run typecheck
    if ($LASTEXITCODE -ne 0) {
        throw "Typecheck failed (exit $LASTEXITCODE)"
    }

    Write-Host '==> npm run build' -ForegroundColor Cyan
    npm run build
    if ($LASTEXITCODE -ne 0) {
        throw "Frontend build failed (exit $LASTEXITCODE)"
    }
}
finally {
    Pop-Location
}

$webUi = Join-Path $repoRoot 'src/HfsSharp/WebUI'
Write-Host ''
Write-Host "Done: $webUi" -ForegroundColor Green
Write-Host 'Next: dotnet build / dotnet publish embeds both .gz files into hfs.exe.' -ForegroundColor Green
