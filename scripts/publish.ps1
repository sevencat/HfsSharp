<#
.SYNOPSIS
    Publish HfsSharp as a self-contained NativeAOT single-file executable (win-x64).

.DESCRIPTION
    NativeAOT on Windows requires the MSVC linker and the Windows SDK import libraries
    (advapi32.lib, ws2_32.lib, ...). If the Windows SDK is not installed, this script
    falls back to the import libraries restored from the NuGet package
    Microsoft.Windows.SDK.CPP.x64 (declared as PackageDownload in HfsSharp.csproj).

    After publishing, the script rejects IL/AOT warnings, verifies --version against
    HfsInfo.Version, asserts the output directory contains only hfs.exe, and writes a
    sibling <output>.manifest.json with size, SHA256, version and host information.

.PARAMETER Output
    Output directory. Defaults to <repo>/artifacts/publish/win-x64.

.PARAMETER ExtraProperties
    Extra MSBuild -p:Name=Value arguments, e.g. '-p:DebugType=none'.

.EXAMPLE
    pwsh scripts/publish.ps1
    pwsh scripts/publish.ps1 -Output artifacts/publish/size
#>
[CmdletBinding()]
param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$Output,
    [string[]]$ExtraProperties = @()
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'src/HfsSharp/HfsSharp.csproj'
if (-not $Output) {
    $Output = Join-Path $repoRoot "artifacts/publish/$Runtime"
}
$Output = [System.IO.Path]::GetFullPath($Output)

# --- NativeAOT linker import libraries -------------------------------------------------------
function Get-NuGetGlobalPackagesFolder {
    $lines = & dotnet nuget locals global-packages --list 2>&1
    foreach ($line in $lines) {
        if ($line -match 'global-packages:\s*(.+)$') {
            return $Matches[1].Trim()
        }
    }
    return $null
}

$sdks = @(
    "${env:ProgramFiles(x86)}\Windows Kits\10\Lib",
    "$env:ProgramFiles\Windows Kits\10\Lib"
)
$hasWindowsSdk = $false
foreach ($sdk in $sdks) {
    if ($sdk -and (Test-Path -LiteralPath $sdk)) {
        $hasWindowsSdk = $true
        break
    }
}

if (-not $hasWindowsSdk) {
    $nugetRoot = Get-NuGetGlobalPackagesFolder
    $pattern = if ($nugetRoot) { Join-Path $nugetRoot 'microsoft.windows.sdk.cpp.x64/*/c' } else { $null }
    $pkgDir = if ($pattern) { Get-ChildItem -Path $pattern -Directory -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1 } else { $null }
    if (-not $pkgDir) {
        # Trigger restore so the PackageDownload entry is fetched into the global packages folder
        Write-Host '==> Restoring NuGet packages (Windows SDK import libraries)' -ForegroundColor Cyan
        & dotnet restore $project | Out-Null
        $pkgDir = if ($pattern) { Get-ChildItem -Path $pattern -Directory -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1 } else { $null }
    }
    if (-not $pkgDir) {
        throw 'Windows SDK not found. Install the Windows SDK, or make sure Microsoft.Windows.SDK.CPP.x64 was restored.'
    }
    $um = Join-Path $pkgDir.FullName 'um/x64'
    $ucrt = Join-Path $pkgDir.FullName 'ucrt/x64'
    $env:LIB = "$um;$ucrt;$env:LIB"
    Write-Host "==> Using Windows SDK import libraries from NuGet: $($pkgDir.FullName)" -ForegroundColor Cyan
}

Write-Host "==> dotnet publish ($Configuration, $Runtime) -> $Output" -ForegroundColor Cyan
$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '-o', $Output,
    '--nologo'
)
foreach ($p in $ExtraProperties) {
    $publishArgs += "-p:$p"
}

$publishOutput = & dotnet @publishArgs 2>&1
$publishOutput | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed (exit $LASTEXITCODE)"
}

$aotWarnings = @($publishOutput | Where-Object { "$_" -match '(?i)\bwarning IL\d+:' })
if ($aotWarnings.Count -gt 0) {
    throw "NativeAOT publish produced $($aotWarnings.Count) IL/AOT warning(s):`n$($aotWarnings -join "`n")"
}

$exe = Join-Path $Output 'hfs.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw "Expected executable not found: $exe"
}

# Single-file output: drop the separate symbols file unless explicitly requested
$pdb = Join-Path $Output 'hfs.pdb'
if (-not $ExtraProperties.Contains('KeepSymbols=true') -and (Test-Path -LiteralPath $pdb)) {
    Remove-Item -LiteralPath $pdb -Force
}

$extraEntries = @(Get-ChildItem -LiteralPath $Output -Force | Where-Object { $_.Name -ne 'hfs.exe' })
if ($extraEntries.Count -gt 0) {
    $names = $extraEntries.Name -join ', '
    throw "Single-file output constraint violated in $Output : $names"
}

$programFile = Join-Path $repoRoot 'src/HfsSharp/Program.cs'
$programText = Get-Content -LiteralPath $programFile -Raw
$versionMatch = [regex]::Match($programText, 'public\s+const\s+string\s+Version\s*=\s*"([^"]+)"')
if (-not $versionMatch.Success) {
    throw "Could not read HfsInfo.Version from $programFile"
}
$expectedVersion = $versionMatch.Groups[1].Value
$actualVersion = (& $exe --version | Out-String).Trim()
if ($actualVersion -ne $expectedVersion) {
    throw "hfs.exe --version returned '$actualVersion', expected '$expectedVersion'"
}

$exeInfo = Get-Item -LiteralPath $exe
$manifestPath = Join-Path (Split-Path -Parent $Output) ((Split-Path -Leaf $Output) + '.manifest.json')
$manifest = [ordered]@{
    generatedAt = [DateTimeOffset]::UtcNow.ToString('O')
    runtime     = $Runtime
    configuration = $Configuration
    version     = $actualVersion
    executable  = 'hfs.exe'
    sizeBytes   = $exeInfo.Length
    sizeMiB     = [math]::Round($exeInfo.Length / 1MB, 2)
    sha256      = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    files       = @('hfs.exe')
    aotWarnings = 0
    host        = [ordered]@{
        os           = [System.Environment]::OSVersion.VersionString
        architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        dotnetSdk    = (& dotnet --version).Trim()
    }
}
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

Write-Host ''
Write-Host "Done: $exe ($($manifest.sizeMiB) MB, v$actualVersion, SHA256 $($manifest.sha256.Substring(0, 16))...)" -ForegroundColor Green
Write-Host "Manifest: $manifestPath" -ForegroundColor Green
