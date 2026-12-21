<#
.SYNOPSIS
    Smoke-test the published NativeAOT single-file hfs.exe.

.DESCRIPTION
    Starts hfs.exe on a free loopback port with an isolated temporary working
    directory, waits for /health, checks the /~/api dispatcher, then stops the
    process and removes the temporary directory. Intended to be run after
    scripts/publish.ps1.

.PARAMETER Exe
    Path to hfs.exe. Defaults to <repo>/artifacts/publish/win-x64/hfs.exe.

.PARAMETER WorkDir
    Working directory for the smoke run. A temporary directory is created when omitted.

.PARAMETER Port
    Loopback port. A free port is chosen automatically when omitted.

.PARAMETER TimeoutSec
    Maximum time to wait for the health endpoint.

.PARAMETER KeepWorkDir
    Keep the generated working directory for inspection.

.EXAMPLE
    pwsh scripts/publish.ps1
    pwsh scripts/smoke.ps1
#>
[CmdletBinding()]
param(
    [string]$Exe,
    [string]$WorkDir,
    [int]$Port = 0,
    [int]$TimeoutSec = 20,
    [switch]$KeepWorkDir
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $Exe) {
    $Exe = Join-Path $repoRoot 'artifacts/publish/win-x64/hfs.exe'
}
$Exe = [System.IO.Path]::GetFullPath($Exe)
if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
    throw "hfs.exe not found: $Exe (run scripts/publish.ps1 first)"
}

function Get-FreePort {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try {
        $endpoint = [System.Net.IPEndPoint]$listener.LocalEndpoint
        return $endpoint.Port
    }
    finally {
        $listener.Stop()
    }
}

function Invoke-SmokeRequest {
    param([string]$Url, [int]$ExpectedStatus)

    $response = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 3 -SkipHttpErrorCheck
    if ($response.StatusCode -ne $ExpectedStatus) {
        throw "$Url returned $([int]$response.StatusCode), expected $ExpectedStatus"
    }
    return $response.Content
}

$createdWorkDir = $false
if (-not $WorkDir) {
    $WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) ('hfs-smoke-' + [guid]::NewGuid().ToString('N'))
    $createdWorkDir = $true
}
$WorkDir = [System.IO.Path]::GetFullPath($WorkDir)
New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
if ($Port -le 0) {
    $Port = Get-FreePort
}

$process = $null
$exitCode = 0
try {
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $Exe
    $startInfo.WorkingDirectory = $repoRoot
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    [void]$startInfo.ArgumentList.Add('--cwd')
    [void]$startInfo.ArgumentList.Add($WorkDir)
    [void]$startInfo.ArgumentList.Add('--port')
    [void]$startInfo.ArgumentList.Add([string]$Port)

    Write-Host "==> Starting $Exe on 127.0.0.1:${Port} (cwd $WorkDir)" -ForegroundColor Cyan
    $process = [System.Diagnostics.Process]::Start($startInfo)

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSec)
    $healthBody = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($process.HasExited) {
            throw "hfs.exe exited early with code $($process.ExitCode)"
        }
        try {
            $healthBody = Invoke-SmokeRequest -Url "http://127.0.0.1:${Port}/health" -ExpectedStatus 200
            break
        }
        catch {
            Start-Sleep -Milliseconds 200
        }
    }
    if (-not $healthBody) {
        throw "/health did not respond within $TimeoutSec seconds"
    }

    $health = $healthBody | ConvertFrom-Json
    if ($health.status -ne 'ok') {
        throw "/health returned unexpected status: $healthBody"
    }

    $apiBody = Invoke-SmokeRequest -Url "http://127.0.0.1:${Port}/~/api/get_any" -ExpectedStatus 400
    if ($apiBody -notmatch 'invalid api') {
        throw "Unexpected API dispatcher response: $apiBody"
    }

    Write-Host "==> Smoke OK: health $($health.status) v$($health.version), API dispatcher reachable" -ForegroundColor Green
}
catch {
    $exitCode = 1
    Write-Host "==> Smoke FAILED: $($_.Exception.Message)" -ForegroundColor Red
    if ($process -and -not $process.HasExited) {
        try { $process.Kill($true) } catch { }
        $process.WaitForExit(5000) | Out-Null
    }
    if ($process) {
        try {
            $stdout = $process.StandardOutput.ReadToEnd()
            $stderr = $process.StandardError.ReadToEnd()
            if ($stdout) { Write-Host "--- hfs.exe stdout ---`n$stdout" }
            if ($stderr) { Write-Host "--- hfs.exe stderr ---`n$stderr" }
        }
        catch { }
    }
}
finally {
    if ($process -and -not $process.HasExited) {
        try {
            $process.CloseMainWindow() | Out-Null
            if (-not $process.WaitForExit(3000)) { $process.Kill($true) }
        }
        catch { }
    }
    if ($process) { $process.Dispose() }
    if ($createdWorkDir -and -not $KeepWorkDir) {
        Remove-Item -LiteralPath $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

exit $exitCode
