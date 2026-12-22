<#
.SYNOPSIS
    Reproducible baseline benchmark for the published NativeAOT hfs.exe.

.DESCRIPTION
    Starts hfs.exe with an isolated BLite store and a VFS backed by generated
    sample files, then measures startup time, working set, request latency,
    small/large download throughput, concurrent downloads and WebDAV PUT upload
    throughput. Prints a markdown table; all temporary state is removed.

    The WebDAV PUT benchmark is intentionally anonymous: force_webdav_login and
    webdav_initial_auth are disabled for this isolated run so the measurement is
    not dominated by an authentication challenge.

.PARAMETER Exe
    Path to hfs.exe. Defaults to <repo>/artifacts/publish/win-x64/hfs.exe.

.PARAMETER PayloadMB
    Size of the large download / upload payload in MiB.

.PARAMETER Requests
    Number of /health requests used for latency average.

.PARAMETER KeepWorkDir
    Keep the generated working directory for inspection.

.EXAMPLE
    pwsh scripts/publish.ps1
    pwsh scripts/bench.ps1 -PayloadMB 32 -Requests 20
#>
[CmdletBinding()]
param(
    [string]$Exe,
    [int]$PayloadMB = 32,
    [int]$Requests = 20,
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

function Measure-MbPerSecond {
    param([long]$Bytes, [System.Diagnostics.Stopwatch]$Watch)
    if ($Watch.Elapsed.TotalSeconds -le 0) { return 0 }
    return [math]::Round($Bytes / 1MB / $Watch.Elapsed.TotalSeconds, 2)
}

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ('hfs-bench-' + [guid]::NewGuid().ToString('N'))
$sampleDir = Join-Path $workDir 'sample'
New-Item -ItemType Directory -Path $sampleDir -Force | Out-Null
$port = Get-FreePort

$smallPath = Join-Path $sampleDir 'small.txt'
[System.IO.File]::WriteAllText($smallPath, ('hfs bench ' + ('x' * 4096)))

$payloadBytes = [byte[]]::new($PayloadMB * 1MB)
$random = [Random]::new(1234)
$random.NextBytes($payloadBytes)
$largePath = Join-Path $sampleDir 'large.bin'
[System.IO.File]::WriteAllBytes($largePath, $payloadBytes)

$vfs = @{
    source     = $sampleDir
    can_read   = $true
    can_list   = $true
    can_upload = $true
    can_delete = $true
} | ConvertTo-Json -Compress

$process = $null
try {
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $Exe
    $startInfo.WorkingDirectory = $repoRoot
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    [void]$startInfo.ArgumentList.Add('--cwd')
    [void]$startInfo.ArgumentList.Add($workDir)
    [void]$startInfo.ArgumentList.Add('--port')
    [void]$startInfo.ArgumentList.Add([string]$port)
    [void]$startInfo.ArgumentList.Add('--vfs')
    [void]$startInfo.ArgumentList.Add($vfs)
    [void]$startInfo.ArgumentList.Add('--force_webdav_login')
    [void]$startInfo.ArgumentList.Add('false')
    [void]$startInfo.ArgumentList.Add('--webdav_initial_auth')
    [void]$startInfo.ArgumentList.Add('false')

    $startupWatch = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($startInfo)
    $healthBody = $null
    while ($startupWatch.Elapsed.TotalSeconds -lt 20) {
        if ($process.HasExited) {
            throw "hfs.exe exited early with code $($process.ExitCode)"
        }
        try {
            $healthBody = Invoke-WebRequest -Uri "http://127.0.0.1:${port}/health" -UseBasicParsing -TimeoutSec 2 -SkipHttpErrorCheck
            if ($healthBody.StatusCode -eq 200) { break }
        }
        catch { }
        Start-Sleep -Milliseconds 100
    }
    $startupWatch.Stop()
    if (-not $healthBody -or $healthBody.StatusCode -ne 200) {
        throw "/health did not respond within 20 seconds"
    }

    $procInfo = Get-Process -Id $process.Id
    $workingSetMB = [math]::Round($procInfo.WorkingSet64 / 1MB, 2)
    $privateMB = [math]::Round($procInfo.PrivateMemorySize64 / 1MB, 2)

    $latencyWatch = [System.Diagnostics.Stopwatch]::new()
    $totalLatency = [double]0
    for ($i = 0; $i -lt $Requests; $i++) {
        $latencyWatch.Restart()
        [void](Invoke-WebRequest -Uri "http://127.0.0.1:${port}/health" -UseBasicParsing -TimeoutSec 5)
        $latencyWatch.Stop()
        $totalLatency += $latencyWatch.Elapsed.TotalMilliseconds
    }
    $avgLatency = [math]::Round($totalLatency / $Requests, 2)

    $smallBytes = 0
    $smallWatch = [System.Diagnostics.Stopwatch]::StartNew()
    $smallBytes = (Invoke-WebRequest -Uri "http://127.0.0.1:${port}/small.txt" -UseBasicParsing -TimeoutSec 10).RawContentLength
    $smallWatch.Stop()

    $largeWatch = [System.Diagnostics.Stopwatch]::StartNew()
    $largeBytes = (Invoke-WebRequest -Uri "http://127.0.0.1:${port}/large.bin" -UseBasicParsing -TimeoutSec 30).RawContentLength
    $largeWatch.Stop()

    $client = [System.Net.Http.HttpClient]::new()
    $tasks = [System.Collections.Generic.List[System.Threading.Tasks.Task[byte[]]]]::new()
    $concurrentWatch = [System.Diagnostics.Stopwatch]::StartNew()
    foreach ($i in 1..4) {
        $tasks.Add($client.GetByteArrayAsync("http://127.0.0.1:${port}/large.bin"))
    }
    [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]$tasks.ToArray())
    $concurrentWatch.Stop()
    $concurrentBytes = 0
    foreach ($task in $tasks) { $concurrentBytes += $task.Result.Length }
    $client.Dispose()

    $uploadWatch = [System.Diagnostics.Stopwatch]::StartNew()
    $upload = Invoke-WebRequest -Uri "http://127.0.0.1:${port}/upload.bin" -Method Put -Body $payloadBytes `
        -ContentType 'application/octet-stream' -UseBasicParsing -TimeoutSec 30 -SkipHttpErrorCheck
    $uploadWatch.Stop()
    if ($upload.StatusCode -notin 200, 201, 204) {
        throw "WebDAV PUT returned $([int]$upload.StatusCode)"
    }

    $exeMB = [math]::Round((Get-Item -LiteralPath $Exe).Length / 1MB, 2)
    $adminGz = [math]::Round((Get-Item -LiteralPath (Join-Path $repoRoot 'src/HfsSharp/WebUI/admin.index.html.gz')).Length / 1KB, 1)
    $frontendGz = [math]::Round((Get-Item -LiteralPath (Join-Path $repoRoot 'src/HfsSharp/WebUI/frontend.index.html.gz')).Length / 1KB, 1)

    Write-Host ''
    Write-Host '| 指标 | 结果 |'
    Write-Host '| --- | ---: |'
    Write-Host "| Single-file hfs.exe | $exeMB MB |"
    Write-Host "| WebUI gzip (admin / frontend) | $adminGz KB / $frontendGz KB |"
    Write-Host "| Startup to /health 200 | $([math]::Round($startupWatch.Elapsed.TotalMilliseconds, 0)) ms |"
    Write-Host "| Working set / private (warm) | $workingSetMB MB / $privateMB MB |"
    Write-Host "| /health avg latency ($Requests requests) | $avgLatency ms |"
    Write-Host "| Small file download | $(Measure-MbPerSecond -Bytes $smallBytes -Watch $smallWatch) MB/s |"
    Write-Host "| Large file download ($PayloadMB MB) | $(Measure-MbPerSecond -Bytes $largeBytes -Watch $largeWatch) MB/s |"
    Write-Host "| 4 concurrent downloads (aggregate) | $(Measure-MbPerSecond -Bytes $concurrentBytes -Watch $concurrentWatch) MB/s |"
    Write-Host "| WebDAV PUT upload ($PayloadMB MB) | $(Measure-MbPerSecond -Bytes $payloadBytes.Length -Watch $uploadWatch) MB/s |"
    Write-Host ''
}
catch {
    Write-Host "==> Benchmark FAILED: $($_.Exception.Message)" -ForegroundColor Red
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
    exit 1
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
    if (-not $KeepWorkDir) {
        Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
