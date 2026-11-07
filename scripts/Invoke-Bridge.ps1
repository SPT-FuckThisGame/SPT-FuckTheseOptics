<#
.SYNOPSIS
Substitutes placeholders in a snippet and evaluates it once through the Unity editor bridge.
.DESCRIPTION
Requires a running Unity editor with the bridge (Library\TarkovRebuildBridge.json holds port and token).
Never builds, installs, or changes Play state by itself; the snippet decides what happens.

Placeholders (@@NAME@@) in the snippet are replaced before sending:
  @@SPT@@            -SptInstallPath, default $env:TARKOV_SPT_INSTALL
  @@UNITY_PROJECT@@  -UnityProject, default $env:TARKOV_UNITY_RECOMP
  @@REPO@@           root of the git repository containing the current directory (when there is one)
  Any key in -Replace (written as @@KEY@@ or just KEY); entries override the built-ins.
All substituted paths use forward slashes. Any placeholder left unresolved aborts before sending.

A 504 means the bridge waited for the editor main thread and gave up: the snippet stays queued and
WILL still run when the editor frees up. It is never retried here; resubmitting would run it twice.
.PARAMETER Snippet
Path of the snippet file (a C# method body).
.PARAMETER Code
Inline snippet text, alternative to -Snippet.
.PARAMETER UnityProject
Unity project containing Library\TarkovRebuildBridge.json. Default: $env:TARKOV_UNITY_RECOMP.
.PARAMETER SptInstallPath
SPT install root for @@SPT@@. Default: $env:TARKOV_SPT_INSTALL.
.PARAMETER Replace
Extra placeholder map, for example -Replace @{ BIN = 'C:/x/bin'; '@@OUT@@' = 'C:/x/out' }.
.PARAMETER TimeoutSec
Client-side request timeout. Default 140.
#>
[CmdletBinding(DefaultParameterSetName = 'File')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'File', Position = 0)][string]$Snippet,
    [Parameter(Mandatory = $true, ParameterSetName = 'Code')][string]$Code,
    [string]$UnityProject = $env:TARKOV_UNITY_RECOMP,
    [string]$SptInstallPath = $env:TARKOV_SPT_INSTALL,
    [hashtable]$Replace,
    [int]$TimeoutSec = 140
)
$ErrorActionPreference = 'Stop'

function ConvertTo-Slash([string]$Path) {
    return [IO.Path]::GetFullPath($Path).Replace('\', '/').TrimEnd('/')
}

if ($PSCmdlet.ParameterSetName -eq 'File') {
    if (-not (Test-Path -LiteralPath $Snippet -PathType Leaf)) { throw "Snippet file not found: $Snippet" }
    $body = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $Snippet).Path)
} else {
    $body = $Code
}

if ([string]::IsNullOrWhiteSpace($UnityProject)) { throw 'Specify -UnityProject or set TARKOV_UNITY_RECOMP.' }
if (-not (Test-Path -LiteralPath $UnityProject -PathType Container)) { throw "Unity project not found: $UnityProject" }
$UnityProject = ConvertTo-Slash $UnityProject

$substitutions = [ordered]@{ '@@UNITY_PROJECT@@' = $UnityProject }
if (-not [string]::IsNullOrWhiteSpace($SptInstallPath)) { $substitutions['@@SPT@@'] = ConvertTo-Slash $SptInstallPath }
$repo = $null
try { $repo = (& git rev-parse --show-toplevel 2>$null) } catch { $repo = $null }
if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($repo)) { $substitutions['@@REPO@@'] = ConvertTo-Slash ([string]$repo).Trim() }
if ($Replace) {
    foreach ($key in $Replace.Keys) {
        $token = [string]$key
        if (-not $token.StartsWith('@@')) { $token = "@@$token@@" }
        $substitutions[$token] = [string]$Replace[$key]
    }
}
foreach ($entry in $substitutions.GetEnumerator()) { $body = $body.Replace($entry.Key, $entry.Value) }
$unresolved = @([regex]::Matches($body, '@@[^@\r\n]+@@') | ForEach-Object { $_.Value } | Select-Object -Unique)
if ($unresolved.Count -gt 0) { throw "Unresolved snippet placeholders: $($unresolved -join ', ')" }

$bridgeFile = Join-Path $UnityProject 'Library/TarkovRebuildBridge.json'
if (-not (Test-Path -LiteralPath $bridgeFile -PathType Leaf)) { throw "Bridge file not found: $bridgeFile. Start the Unity editor for this project first." }
$info = Get-Content -LiteralPath $bridgeFile -Raw | ConvertFrom-Json
if (-not $info.port -or -not $info.token) { throw "Bridge file $bridgeFile lacks port or token." }

$uri = "http://127.0.0.1:$($info.port)/eval"
try {
    Invoke-RestMethod -Uri $uri -Method Post -Headers @{ 'X-Bridge-Token' = $info.token } `
        -Body ([Text.Encoding]::UTF8.GetBytes($body)) -ContentType 'text/plain; charset=utf-8' -TimeoutSec $TimeoutSec
} catch {
    $status = $null
    $response = $_.Exception.Response
    if ($response -and $response.StatusCode) { $status = [int]$response.StatusCode }
    $detail = $_.ErrorDetails.Message
    if (-not $detail -and $response -and $response.GetType().GetMethod('GetResponseStream')) {
        try { $detail = (New-Object IO.StreamReader($response.GetResponseStream())).ReadToEnd() } catch { $detail = $null }
    }
    if ($status -eq 504) {
        Write-Host 'Bridge returned 504 (gateway timeout): the editor did not finish in time.'
        Write-Host 'A 504 does NOT cancel the snippet: it stays queued in the editor and will still run.'
        Write-Host 'Not retrying (a retry would run it twice). Wait for the editor to become idle and check its state.'
    } elseif ($status) {
        Write-Host "Bridge returned HTTP $status."
    } else {
        Write-Host "No bridge response: $($_.Exception.Message)"
        Write-Host "If the client timed out after ${TimeoutSec}s the snippet may still be queued and run later. Not retrying."
    }
    if ($detail) { Write-Host $detail }
    exit 1
}
