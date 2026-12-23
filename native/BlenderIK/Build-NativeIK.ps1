$ErrorActionPreference = 'Stop'

$eigenRevision = '8a1083e9bf41b91fdea6546681f806154efdc25a'
$eigenHash = 'CC28A84FDEC496C6777596350EA805519BF10F717D21044AE6BA3DD562183A26'
$buildDir = Join-Path ([System.IO.Path]::GetTempPath()) 'NuclearExplorer-NativeIK-Build'
$eigenDir = Join-Path $buildDir ('eigen-' + $eigenRevision)
$archive = Join-Path $buildDir 'eigen.tar.gz'
New-Item -ItemType Directory -Path $buildDir -Force | Out-Null

if (-not (Test-Path -LiteralPath (Join-Path $eigenDir 'Eigen\Core') -PathType Leaf)) {
    $url = 'https://codeload.github.com/eigen-mirror/eigen/tar.gz/' + $eigenRevision
    Invoke-WebRequest -Uri $url -OutFile $archive
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash([System.IO.File]::ReadAllBytes($archive))).Replace('-', '') }
    finally { $sha.Dispose() }
    if ($actual -ne $eigenHash) { throw 'Eigen source checksum does not match the pinned Blender dependency.' }
    New-Item -ItemType Directory -Path $eigenDir -Force | Out-Null
    & tar -xzf $archive --strip-components=1 -C $eigenDir
    if ($LASTEXITCODE -ne 0) { throw 'Could not extract Eigen.' }
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'Visual Studio Build Tools with the C++ compiler are required.' }
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio Build Tools with the C++ compiler are required.' }
$devCmd = Join-Path $vs 'Common7\Tools\VsDevCmd.bat'
$sourceDir = Join-Path $PSScriptRoot 'intern'
$output = Join-Path $buildDir 'NuclearExplorerIK.dll'
$batch = Join-Path $buildDir 'build.cmd'
$sources = @('IK_QJacobian.cpp', 'IK_QJacobianSolver.cpp', 'IK_QSegment.cpp', 'IK_QTask.cpp', 'IK_Solver.cpp') |
    ForEach-Object { '"' + (Join-Path $sourceDir $_) + '"' }
$cmd = '@call "' + $devCmd + '" -arch=x64 -host_arch=x64 >nul' + "`r`n" +
    '@cd /d "' + $buildDir + '"' + "`r`n" +
    '@cl /nologo /LD /EHsc /std:c++17 /O2 /MT /D_USE_MATH_DEFINES /DNDEBUG /DEIGEN_MPL2_ONLY /I"' + $eigenDir + '" ' +
    ($sources -join ' ') + ' /link /DEF:"' + (Join-Path $PSScriptRoot 'exports.def') + '" /OUT:"' + $output + '"' + "`r`n"
[System.IO.File]::WriteAllText($batch, $cmd, [System.Text.Encoding]::Default)
& $env:ComSpec /c $batch
if ($LASTEXITCODE -ne 0) { throw 'Native Blender IK build failed.' }
Copy-Item -LiteralPath $output -Destination (Join-Path $PSScriptRoot 'NuclearExplorerIK.dll') -Force
Write-Host 'Built native Blender IK. Rebuild UnityExplorer to embed it.'
