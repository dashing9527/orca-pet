param(
    [switch]$NoLaunch,
    [switch]$MemLog,
    [switch]$BumpPluginVersion,
    [string]$DotnetPath = 'dotnet',
    [string]$NuGetCacheDir = '',
    [string]$DotnetHomeDir = ''
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$binDir = Join-Path $root 'bin'
$exePath = Join-Path $binDir 'OrcaPet.exe'
$projPath = Join-Path $root 'src\OrcaPet.Avalonia\OrcaPet.Avalonia.csproj'

if (-not (Get-Command $DotnetPath -ErrorAction SilentlyContinue) -and -not (Test-Path $DotnetPath)) {
    throw "dotnet SDK not found ('$DotnetPath'). Install .NET 8 SDK on PATH or pass -DotnetPath <path>."
}

if (-not [string]::IsNullOrWhiteSpace($NuGetCacheDir)) {
    $env:NUGET_PACKAGES = $NuGetCacheDir
} elseif ([string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES) -and -not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    $env:NUGET_PACKAGES = Join-Path $env:LOCALAPPDATA 'NuGet\packages'
}

if (-not [string]::IsNullOrWhiteSpace($DotnetHomeDir)) {
    $env:DOTNET_CLI_HOME = $DotnetHomeDir
}

$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

# Stop only THIS repo's OrcaPet.exe (verified strictly by ExecutablePath; never touches other editions)
try {
    $expected = [System.IO.Path]::GetFullPath($exePath).ToLowerInvariant()
    Get-CimInstance Win32_Process -Filter "Name='OrcaPet.exe'" -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant() -eq $expected) {
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Milliseconds 300
} catch {}

New-Item -ItemType Directory -Force -Path $binDir | Out-Null

Write-Host 'Building OrcaPet (Avalonia + .NET 8)...'
& $DotnetPath publish $projPath -c Release -r win-x64 --no-self-contained -o $binDir /p:DebugType=none /p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Sync bundled skins from repo root skins/ into bin/skins/ if present
$repoSkins = Join-Path $root 'skins'
$binSkins = Join-Path $binDir 'skins'
if (Test-Path $repoSkins) {
    New-Item -ItemType Directory -Force -Path $binSkins | Out-Null
    Copy-Item -Path (Join-Path $repoSkins '*') -Destination $binSkins -Recurse -Force
}

if (-not (Test-Path $exePath)) {
    throw "Expected output not found: $exePath"
}

$sizeKb = [Math]::Round((Get-Item $exePath).Length / 1KB, 1)
Write-Host ("Built successfully: {0} ({1} KB)" -f $exePath, $sizeKb)

# Plugin version check / optional auto-bump (Orca skips replacing cached plugin files on same version)
$manifestPath = Join-Path $root 'plugin\orca-plugin.json'
if (Test-Path $manifestPath) {
    $rawManifest = Get-Content -Path $manifestPath -Raw -Encoding UTF8
    if ($rawManifest -match '"version"\s*:\s*"(\d+)\.(\d+)\.(\d+)"') {
        $curVer = "{0}.{1}.{2}" -f $Matches[1], $Matches[2], $Matches[3]
        if ($BumpPluginVersion) {
            $nextVer = "{0}.{1}.{2}" -f $Matches[1], $Matches[2], ([int]$Matches[3] + 1)
            $updatedManifest = [regex]::Replace($rawManifest, '"version"\s*:\s*"\d+\.\d+\.\d+"', ('"version": "{0}"' -f $nextVer), 1)
            [System.IO.File]::WriteAllText($manifestPath, $updatedManifest, [System.Text.UTF8Encoding]::new($false))
            Write-Host ("Plugin version bumped: {0} -> {1}" -f $curVer, $nextVer)
        } else {
            Write-Host ("Plugin version: {0} (Reminder: pass -BumpPluginVersion if plugin/ changed, otherwise Orca will not replace cached files)" -f $curVer)
        }
    }
}

if (-not $NoLaunch) {
    $argList = if ($MemLog) { @('--memlog') } else { @() }
    Start-Process -FilePath $exePath -ArgumentList $argList -WorkingDirectory $binDir
    Write-Host "Launched: $exePath"
}
