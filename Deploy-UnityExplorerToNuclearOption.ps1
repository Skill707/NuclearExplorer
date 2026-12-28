param(
    [string]$GameRoot = 'C:\Program Files (x86)\Steam\steamapps\common\Nuclear Option'
)

$ErrorActionPreference = 'Stop'

$processName = 'NuclearOption'
$sourceDir = Join-Path $PSScriptRoot 'Release\NuclearExplorer.BepInEx5.Mono\plugins\NuclearExplorer'
$pluginDir = Join-Path $GameRoot 'BepInEx\plugins\NuclearExplorer'
$dllNames = @('UnityExplorer.BIE5.Mono.dll', 'UniverseLib.Mono.dll')
$disabledDllNames = @('NuclearExplorer.Aero.dll', 'NuclearExplorer.Rotor.dll', 'SP2JWing.Physics.dll', 'MathNet.Numerics.dll')

foreach ($dllName in $dllNames) {
    $sourceFile = Join-Path $sourceDir $dllName
    if (-not (Test-Path -LiteralPath $sourceFile -PathType Leaf)) {
        throw "Built DLL not found: $sourceFile"
    }
}

Write-Host "Waiting for $processName.exe to close..."
while (Get-Process -Name $processName -ErrorAction SilentlyContinue) {
    Start-Sleep -Seconds 2
}

if (-not (Test-Path -LiteralPath $pluginDir -PathType Container)) {
    New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
}

$backupRoot = Join-Path $PSScriptRoot 'deploy-backups'
$backupDir = Join-Path $backupRoot ('deploy-backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$managedDllNames = @($dllNames + $disabledDllNames)
$existingFiles = @($managedDllNames | ForEach-Object { Join-Path $pluginDir $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
if ($existingFiles.Count -gt 0) {
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    foreach ($existingFile in $existingFiles) {
        Copy-Item -LiteralPath $existingFile -Destination (Join-Path $backupDir ([System.IO.Path]::GetFileName($existingFile))) -Force
    }
}

$attempt = 0
while ($true) {
    try {
        foreach ($dllName in $dllNames) {
            Copy-Item -LiteralPath (Join-Path $sourceDir $dllName) -Destination (Join-Path $pluginDir $dllName) -Force
        }
        break
    }
    catch {
        $attempt++
        if ($attempt -ge 30) {
            throw "Could not replace the plugin DLLs after 60 seconds. Close Nuclear Option and any tool holding the DLLs open. $($_.Exception.Message)"
        }
        Start-Sleep -Seconds 2
    }
}

foreach ($dllName in $dllNames) {
    $sourceHash = (Get-FileHash -LiteralPath (Join-Path $sourceDir $dllName) -Algorithm SHA256).Hash
    $installedHash = (Get-FileHash -LiteralPath (Join-Path $pluginDir $dllName) -Algorithm SHA256).Hash
    if ($sourceHash -ne $installedHash) {
        throw "Hash mismatch after copying $dllName"
    }
    Write-Host "Installed $dllName"
}

foreach ($dllName in $disabledDllNames) {
    $installedFile = Join-Path $pluginDir $dllName
    if (Test-Path -LiteralPath $installedFile -PathType Leaf) {
        Remove-Item -LiteralPath $installedFile -Force
        Write-Host "Removed disabled $dllName"
    }
}

if ($existingFiles.Count -gt 0) {
    Write-Host "Previous DLLs backed up to $backupDir"
}
