param(
    [switch]$NoLaunch,
    [switch]$MemLog,
    [switch]$BumpPluginVersion,
    [switch]$PackPlugin,
    [switch]$PackOnly,
    [string]$DistDir = '',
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

if (-not $PackOnly) {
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
}

# Plugin version check / optional auto-bump (Orca skips replacing cached plugin files on same version)
$manifestPath = Join-Path $root 'plugin\orca-plugin.json'
$pluginVersion = ''
if (Test-Path $manifestPath) {
    $rawManifest = Get-Content -Path $manifestPath -Raw -Encoding UTF8
    if ($rawManifest -match '"version"\s*:\s*"(\d+)\.(\d+)\.(\d+)"') {
        $curVer = "{0}.{1}.{2}" -f $Matches[1], $Matches[2], $Matches[3]
        if ($BumpPluginVersion) {
            $nextVer = "{0}.{1}.{2}" -f $Matches[1], $Matches[2], ([int]$Matches[3] + 1)
            $updatedManifest = [regex]::Replace($rawManifest, '"version"\s*:\s*"\d+\.\d+\.\d+"', ('"version": "{0}"' -f $nextVer), 1)
            [System.IO.File]::WriteAllText($manifestPath, $updatedManifest, [System.Text.UTF8Encoding]::new($false))
            $pluginVersion = $nextVer
            Write-Host ("Plugin version bumped: {0} -> {1}" -f $curVer, $nextVer)
        } else {
            $pluginVersion = $curVer
            Write-Host ("Plugin version: {0} (Reminder: pass -BumpPluginVersion if plugin/ changed, otherwise Orca will not replace cached files)" -f $curVer)
        }
    }
}

if ($PackPlugin -or $PackOnly) {
    if ([string]::IsNullOrWhiteSpace($pluginVersion)) {
        throw "Could not read plugin version from $manifestPath"
    }
    $pluginDir = Join-Path $root 'plugin'
    $repoSkins = Join-Path $root 'skins'
    $outDistDir = if ([string]::IsNullOrWhiteSpace($DistDir)) { Join-Path $root 'dist' } else { $DistDir }
    New-Item -ItemType Directory -Force -Path $outDistDir | Out-Null

    $pluginZipPath = Join-Path $outDistDir ("orca-pet-plugin-{0}.zip" -f $pluginVersion)
    $runtimeZipPath = Join-Path $outDistDir ("orca-pet-runtime-{0}.zip" -f $pluginVersion)
    $stamp = [Guid]::NewGuid().ToString("N")
    $pluginStageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("orca-pet-plugin-stage-" + $stamp)
    $runtimeStageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("orca-pet-runtime-stage-" + $stamp)

    try {
        # 1. Verify plugin/ stays pure text+images (no binaries allowed by Orca community marketplace)
        $forbiddenBins = Get-ChildItem -Path $pluginDir -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in @('.exe', '.dll', '.zip') }
        if ($forbiddenBins) {
            $names = ($forbiddenBins | Select-Object -First 5 -ExpandProperty FullName) -join ', '
            throw "plugin/ must not contain binaries (exe/dll/zip): $names"
        }

        # 2. Stage clean plugin zip (orca-plugin.json + src + panel + images, no tests/bin)
        New-Item -ItemType Directory -Force -Path $pluginStageDir | Out-Null
        Copy-Item -Path (Join-Path $pluginDir 'orca-plugin.json') -Destination $pluginStageDir -Force
        foreach ($sub in @('src', 'panel', 'images')) {
            $srcSub = Join-Path $pluginDir $sub
            if (Test-Path $srcSub) {
                Copy-Item -Path $srcSub -Destination (Join-Path $pluginStageDir $sub) -Recurse -Force
            }
        }

        if (Get-Command 'orca' -ErrorAction SilentlyContinue) {
            & orca plugin validate $pluginDir | Out-Null
            if ($LASTEXITCODE -ne 0) {
                throw "orca plugin validate failed on plugin/ (exit=$LASTEXITCODE)"
            }
            & orca plugin validate $pluginStageDir | Out-Null
            if ($LASTEXITCODE -ne 0) {
                throw "orca plugin validate failed on staged plugin/ (exit=$LASTEXITCODE)"
            }
        }

        if (Test-Path $pluginZipPath) { Remove-Item -Path $pluginZipPath -Force }
        Compress-Archive -Path (Join-Path $pluginStageDir '*') -DestinationPath $pluginZipPath -Force
        $pluginZipKb = [Math]::Round((Get-Item $pluginZipPath).Length / 1KB, 1)
        Write-Host ("Packed plugin zip (text+images only): {0} ({1} KB)" -f $pluginZipPath, $pluginZipKb)

        # 3. Stage clean runtime zip (bin/OrcaPet.exe + deps + bin/skins, no user state)
        $runtimeStageBin = Join-Path $runtimeStageDir 'bin'
        New-Item -ItemType Directory -Force -Path $runtimeStageBin | Out-Null
        if ($PackOnly) {
            Write-Host 'Publishing clean OrcaPet runtime for release zip...'
            & $DotnetPath publish $projPath -c Release -r win-x64 --no-self-contained -o $runtimeStageBin /p:DebugType=none /p:DebugSymbols=false
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet publish failed with exit code $LASTEXITCODE"
            }
        } else {
            Get-ChildItem -Path $binDir -Exclude 'orca-pet.cfg','user-exit.flag','logs','*.tmp.*' |
                Copy-Item -Destination $runtimeStageBin -Recurse -Force
        }

        if (Test-Path $repoSkins) {
            $stageSkins = Join-Path $runtimeStageBin 'skins'
            New-Item -ItemType Directory -Force -Path $stageSkins | Out-Null
            Copy-Item -Path (Join-Path $repoSkins '*') -Destination $stageSkins -Recurse -Force
        }

        foreach ($unwanted in @('orca-pet.cfg', 'user-exit.flag', 'logs', 'skins\local.overrides.json')) {
            $p = Join-Path $runtimeStageBin $unwanted
            if (Test-Path $p) {
                Remove-Item -Path $p -Recurse -Force
            }
        }
        Get-ChildItem -Path $runtimeStageBin -Filter '*.tmp.*' -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

        if (-not (Test-Path (Join-Path $runtimeStageBin 'OrcaPet.exe')) -or -not (Test-Path (Join-Path $runtimeStageBin 'OrcaPet.Core.dll'))) {
            throw "Staged runtime zip is missing bin\OrcaPet.exe or bin\OrcaPet.Core.dll"
        }

        if (Test-Path $runtimeZipPath) { Remove-Item -Path $runtimeZipPath -Force }
        Compress-Archive -Path (Join-Path $runtimeStageDir '*') -DestinationPath $runtimeZipPath -Force
        $runtimeZipMb = [Math]::Round((Get-Item $runtimeZipPath).Length / 1MB, 2)
        Write-Host ("Packed runtime zip: {0} ({1} MB)" -f $runtimeZipPath, $runtimeZipMb)
    } finally {
        if (Test-Path $pluginStageDir) { Remove-Item -Path $pluginStageDir -Recurse -Force -ErrorAction SilentlyContinue }
        if (Test-Path $runtimeStageDir) { Remove-Item -Path $runtimeStageDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

if (-not $NoLaunch -and -not $PackOnly) {
    $argList = if ($MemLog) { @('--memlog') } else { @() }
    Start-Process -FilePath $exePath -ArgumentList $argList -WorkingDirectory $binDir
    Write-Host "Launched: $exePath"
}
