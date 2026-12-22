<#
.SYNOPSIS
    Smoke-test the published NativeAOT single-file hfs.exe.

.DESCRIPTION
    Starts hfs.exe on a free loopback port with an isolated temporary working
    directory and a minimal child environment (no .NET SDK/runtime variables).
    Verifies single-file output, first-run data directory, /, /~/admin/, the
    /~/api dispatcher, admin creation through --create-admin, login and applied
    configuration, then stops the process and removes the temporary directory.
    Intended to be run after scripts/publish.ps1.

.PARAMETER Exe
    Path to hfs.exe. Defaults to <repo>/artifacts/publish/win-x64/hfs.exe.

.PARAMETER WorkDir
    Working directory for the smoke run. A temporary directory is created when omitted.

.PARAMETER Port
    Loopback port. A free port is chosen automatically when omitted.

.PARAMETER TimeoutSec
    Maximum time to wait for the health endpoint.

.PARAMETER AdminPassword
    Password passed as --create-admin for the first-run admin account.

.PARAMETER Title
    Title passed as --title and verified through the admin get_config API.

.PARAMETER NoCleanEnvironment
    Keep the inherited environment for the child process. By default only a
    minimal Windows environment is passed, so no dotnet.exe/DOTNET_ROOT is needed.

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
    [string]$AdminPassword = 'Smoke-Pass-123!',
    [string]$Title = 'HfsSharp Smoke',
    [switch]$NoCleanEnvironment,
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

$publishDir = Split-Path -Parent $Exe
$runtimeFiles = @(Get-ChildItem -LiteralPath $publishDir -Force -File | Where-Object {
    $_.Extension -in '.dll', '.deps.json', '.runtimeconfig.json'
})
$runtimeDirs = @(Get-ChildItem -LiteralPath $publishDir -Force -Directory | Where-Object {
    $_.Name -eq 'runtimes'
})
if ($runtimeFiles.Count -gt 0 -or $runtimeDirs.Count -gt 0) {
    $names = @($runtimeFiles + $runtimeDirs | ForEach-Object Name) -join ', '
    throw "Publish directory is not single-file clean: $names"
}
$entries = @(Get-ChildItem -LiteralPath $publishDir -Force | ForEach-Object Name) -join ', '
Write-Host "==> Publish: $Exe ($([math]::Round((Get-Item -LiteralPath $Exe).Length / 1MB, 2)) MB), entries: $entries" -ForegroundColor Cyan
Write-Host "==> Host: $([System.Environment]::OSVersion.VersionString) $([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)" -ForegroundColor Cyan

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
    [void]$startInfo.ArgumentList.Add('--create-admin')
    [void]$startInfo.ArgumentList.Add($AdminPassword)
    [void]$startInfo.ArgumentList.Add('--title')
    [void]$startInfo.ArgumentList.Add($Title)

    if (-not $NoCleanEnvironment) {
        $startInfo.Environment.Clear()
        $startInfo.Environment['SystemRoot'] = $env:SystemRoot
        $startInfo.Environment['PATH'] = Join-Path $env:SystemRoot 'System32'
        $startInfo.Environment['TEMP'] = $env:TEMP
        $startInfo.Environment['TMP'] = $env:TMP
        $startInfo.Environment['USERPROFILE'] = $env:USERPROFILE
        Write-Host '==> Child environment: minimal (no DOTNET_ROOT / dotnet on PATH)' -ForegroundColor Cyan
    }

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

    $null = Invoke-SmokeRequest -Url "http://127.0.0.1:${Port}/" -ExpectedStatus 200
    $null = Invoke-SmokeRequest -Url "http://127.0.0.1:${Port}/~/admin/" -ExpectedStatus 200

    $database = Join-Path $WorkDir 'hfs.blite'
    if (-not (Test-Path -LiteralPath $database -PathType Leaf)) {
        throw "First run did not create hfs.blite in $WorkDir"
    }
    if ((Get-Item -LiteralPath $database).Length -le 0) {
        throw "Generated hfs.blite is empty: $database"
    }

    $loginBody = @{ username = 'admin'; password = $AdminPassword } | ConvertTo-Json -Compress
    $login = Invoke-WebRequest `
        -Uri "http://127.0.0.1:${Port}/~/api/login" `
        -Method Post `
        -Headers @{ 'x-hfs-anti-csrf' = '1' } `
        -ContentType 'application/json' `
        -Body $loginBody `
        -SessionVariable smokeSession `
        -UseBasicParsing `
        -TimeoutSec 3 `
        -SkipHttpErrorCheck
    if ($login.StatusCode -ne 200) {
        throw "Admin login returned $([int]$login.StatusCode): $($login.Content)"
    }

    $configResponse = Invoke-WebRequest `
        -Uri "http://127.0.0.1:${Port}/~/api/get_config" `
        -WebSession $smokeSession `
        -UseBasicParsing `
        -TimeoutSec 3 `
        -SkipHttpErrorCheck
    if ($configResponse.StatusCode -ne 200) {
        throw "get_config returned $([int]$configResponse.StatusCode): $($configResponse.Content)"
    }
    $config = $configResponse.Content | ConvertFrom-Json
    if ($config.title -ne $Title) {
        throw "Config did not apply: title='$($config.title)', expected '$Title'"
    }
    if ($config.'create-admin' -ne '') {
        throw "create-admin trigger was not cleared after first-run admin creation"
    }

    Write-Host "==> Smoke OK: single exe, first-run data, /, /~/admin/, admin login and --title applied (v$($health.version))" -ForegroundColor Green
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
