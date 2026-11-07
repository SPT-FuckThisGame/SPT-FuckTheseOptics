<#
.SYNOPSIS
Builds the Optic Lock shader bundle (assets/fucktheseoptics_opticlock) with Unity 2022.3.43f1 in batch mode.
.DESCRIPTION
Copies unity/OpticLock/OpticLock.shader and OpticLockBuild.cs into a throwaway Unity project under
artifacts/assetbuild/, runs OpticLockBuild.Run with -force-d3d11 (it compiles every pass for D3D11 and builds the
StandaloneWindows64 bundle), checks that all seven passes compiled, and copies the bundle to
assets/fucktheseoptics_opticlock. Writes assets/fucktheseoptics_opticlock.receipt.json (Unity version, shader source
SHA-256, bundle SHA-256). Fails on a missing pass, a stale result or a Unity version other than 2022.3.43f1.
Batch mode on a separate project, so an interactive Editor on another project may keep running.
scripts/Build.ps1 ships the bundle; run this script after every change to OpticLock.shader.
.PARAMETER UnityEditorPath
Path of Unity.exe for 2022.3.43f1.
#>
[CmdletBinding()]
param(
    [string]$UnityEditorPath = 'C:\Program Files\Unity 2022.3.43f1\Editor\Unity.exe'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$unityVersion = '2022.3.43f1'
$bundleName = 'fucktheseoptics_opticlock'
$passes = @('Composite', 'EdgeMask', 'DepthMask', 'Calibrate', 'Copy', 'Motion', 'CaptureCopy')
$shaderSource = Join-Path $root 'unity\OpticLock\OpticLock.shader'
$builderSource = Join-Path $root 'unity\OpticLock\OpticLockBuild.cs'
$project = Join-Path $root 'artifacts\assetbuild'
$assets = Join-Path $root 'assets'

function Get-Sha256Hex([string]$Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant() }

function Write-Utf8([string]$Path, [string]$Text) {
    [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($false))
}

if (-not (Test-Path -LiteralPath $UnityEditorPath -PathType Leaf)) { throw "Unity $unityVersion not found: $UnityEditorPath (pass -UnityEditorPath)." }
foreach ($source in $shaderSource, $builderSource) {
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing source: $source" }
}

# --- temporary project -------------------------------------------------------------------------------------
foreach ($folder in 'Assets\Editor', 'Packages', 'ProjectSettings') { New-Item -ItemType Directory -Force (Join-Path $project $folder) | Out-Null }
Remove-Item (Join-Path $project 'Output'), (Join-Path $project 'build.txt') -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item $shaderSource (Join-Path $project 'Assets') -Force
Copy-Item $builderSource (Join-Path $project 'Assets\Editor') -Force
Write-Utf8 (Join-Path $project 'Packages\manifest.json') '{"dependencies":{"com.unity.modules.assetbundle":"1.0.0"}}'
Write-Utf8 (Join-Path $project 'ProjectSettings\ProjectVersion.txt') "m_EditorVersion: $unityVersion"

# --- build ----------------------------------------------------------------------------------------------------
$log = Join-Path $project 'build.log'
$started = [DateTime]::UtcNow
$arguments = @('-batchmode', '-quit', '-force-d3d11', '-projectPath', "`"$project`"", '-executeMethod', 'OpticLockBuild.Run', '-logFile', "`"$log`"")
$process = Start-Process $UnityEditorPath -ArgumentList $arguments -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(600000)) { $process.Kill(); throw "Optic Lock bundle build timed out: $log" }
$process.Refresh()
if ($process.ExitCode -ne 0) { throw "Optic Lock bundle build failed (exit $($process.ExitCode)): $log" }

$result = Get-Item -LiteralPath (Join-Path $project 'build.txt') -ErrorAction SilentlyContinue
if ($null -eq $result -or $result.LastWriteTimeUtc -lt $started) { throw "Stale or missing Optic Lock build result: $log" }
$bundle = Get-Item -LiteralPath (Join-Path $project "Output\$bundleName") -ErrorAction SilentlyContinue
if ($null -eq $bundle -or $bundle.LastWriteTimeUtc -lt $started) { throw "Stale or missing Optic Lock bundle: $log" }

# --- verify -----------------------------------------------------------------------------------------------------
$logText = Get-Content -LiteralPath $log -Raw
if ($logText -notmatch 'Initialize engine version:\s+(\S+)') { throw "The Unity log does not report the editor version: $log" }
$builtWith = $Matches[1]
if ($builtWith -ne $unityVersion) { throw "Built with Unity $builtWith, expected $unityVersion." }

$buildText = Get-Content -LiteralPath $result.FullName -Raw
if ($buildText -match 'FAILED:') { throw "Optic Lock bundle build reported a failure:`n$buildText" }
foreach ($pass in $passes) {
    if ($buildText -notmatch "(?m)^compiled $pass \(Direct3D11\)\s*$") { throw "Shader pass '$pass' was not compiled for Direct3D11:`n$buildText" }
}

# --- publish -----------------------------------------------------------------------------------------------------
New-Item -ItemType Directory -Force $assets | Out-Null
$target = Join-Path $assets $bundleName
Copy-Item $bundle.FullName $target -Force
$bundleSha = Get-Sha256Hex $target
if ($bundleSha -ne (Get-Sha256Hex $bundle.FullName)) { throw "Copy of the bundle to $target does not match the build output." }
$receipt = [ordered]@{
    bundle        = $bundleName
    unityVersion  = $builtWith
    buildTarget   = 'StandaloneWindows64'
    graphicsApi   = 'Direct3D11'
    shaderSource  = 'unity/OpticLock/OpticLock.shader'
    shaderSha256  = Get-Sha256Hex $shaderSource
    bundleSha256  = $bundleSha
    bundleBytes   = (Get-Item -LiteralPath $target).Length
    passes        = $passes
}
Write-Utf8 (Join-Path $assets "$bundleName.receipt.json") ($receipt | ConvertTo-Json -Depth 3)

Write-Output $buildText
Write-Output "Bundle: $target"
Write-Output "Receipt: $target.receipt.json"
