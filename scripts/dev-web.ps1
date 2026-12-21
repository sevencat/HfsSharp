<#
.SYNOPSIS
    Start the frontend dev server and proxy API/static requests to the Kestrel backend.

.PARAMETER Backend
    Backend address, default http://127.0.0.1:8080.
#>
[CmdletBinding()]
param([string]$Backend = 'http://127.0.0.1:8080')

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$webRoot = Join-Path $repoRoot 'web-quasar'
if (-not (Test-Path -LiteralPath $webRoot)) {
    throw "Frontend project not found: $webRoot"
}

$env:HFS_BACKEND = $Backend
Push-Location $webRoot
try {
    if (-not (Test-Path 'node_modules')) {
        Write-Host '==> npm install' -ForegroundColor Cyan
        npm install --include=dev --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) {
            throw "Dependency install failed (exit $LASTEXITCODE)"
        }
    }
    Write-Host "==> npm run dev (backend: $Backend)" -ForegroundColor Cyan
    npm run dev
}
finally {
    Pop-Location
}
