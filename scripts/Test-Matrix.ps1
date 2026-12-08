<#
.SYNOPSIS
    Runs the Cadence Studio regression matrix through the repository qualification runner.

.DESCRIPTION
    1. Freezes the requested revision with 'git archive' into a new work root and writes its SHA-256 manifest.
    2. Runs the frozen copy of tools/qualification against that frozen source:
       isolation gate first, production check, remaining registered suites in order, fail-fast on the first
       blocking problem, read-only production watcher kept running until every owned process has exited.

    Production (the Known Folder %LOCALAPPDATA%\CadenceStudio profile and the installed application) is only read.
    Evidence is written to <WorkRoot>\out; disposable test state to <WorkRoot>\fixture. Nothing is deleted.
    See tools/qualification/README.md.

.PARAMETER Revision
    Git revision to qualify (default HEAD). Uncommitted changes are never qualified.

.PARAMETER WorkRoot
    New absolute directory for the frozen source, evidence and fixture. Must not exist.
    Default: %TEMP%\CadenceStudio-qualification-<timestamp>.

.PARAMETER ExpectInventory
    Optional earlier full production inventory (python -m tools.qualification inventory). The run is refused
    unless production is identical to it.

.PARAMETER Python
    Python 3.10+ interpreter (default 'python').

.OUTPUTS
    Exit code: 0 QUALIFIED, 1 NOT QUALIFIED, 2 REFUSED, 3 OWNERSHIP UNRESOLVED (watcher left running),
    4 INTERNAL ERROR (watcher left running if finishing failed; see out\summary.json).

.EXAMPLE
    pwsh -NoProfile -File scripts/Test-Matrix.ps1
.EXAMPLE
    pwsh -NoProfile -File scripts/Test-Matrix.ps1 -Revision feat/my-branch -WorkRoot G:\qual\run-01
#>
[CmdletBinding()]
param(
    [string]$Revision = 'HEAD',
    [string]$WorkRoot,
    [string]$ExpectInventory,
    [string]$Python = 'python'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Refused = 2

function Stop-Refused([string]$Message) {
    [Console]::Error.WriteLine("REFUSED $Message")
    exit $Refused
}

$repo = Split-Path -Parent $PSScriptRoot
if (-not $WorkRoot) {
    $WorkRoot = Join-Path ([IO.Path]::GetTempPath()) ('CadenceStudio-qualification-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
if (-not [IO.Path]::IsPathFullyQualified($WorkRoot)) { Stop-Refused "WorkRoot must be an absolute path: $WorkRoot" }
if (Test-Path -LiteralPath $WorkRoot) { Stop-Refused "WorkRoot already exists (work roots are never reused): $WorkRoot" }
& git -C $repo cat-file -e "${Revision}:tools/qualification/__main__.py" 2>$null
if ($LASTEXITCODE -ne 0) {
    Stop-Refused "revision '$Revision' does not contain tools/qualification (commit the runner before using this script)"
}
if ($ExpectInventory -and -not (Test-Path -LiteralPath $ExpectInventory -PathType Leaf)) {
    Stop-Refused "ExpectInventory not found: $ExpectInventory"
}

$savedBytecode = $env:PYTHONDONTWRITEBYTECODE
$savedPath = $env:PYTHONPATH
$env:PYTHONDONTWRITEBYTECODE = '1'
try {
    New-Item -ItemType Directory -Path $WorkRoot | Out-Null
    $source = Join-Path $WorkRoot 'source'
    $manifest = Join-Path $WorkRoot 'source-manifest.sha256'

    $env:PYTHONPATH = $repo
    & $Python -m tools.qualification freeze --repo $repo --rev $Revision --dest $source --manifest $manifest
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    # Execute the frozen copy of the runner, not the working tree.
    $env:PYTHONPATH = $source
    $runArgs = @('-m', 'tools.qualification', 'run', '--source', $source, '--manifest', $manifest,
                 '--output', (Join-Path $WorkRoot 'out'), '--fixture', (Join-Path $WorkRoot 'fixture'))
    if ($ExpectInventory) { $runArgs += @('--expect-inventory', $ExpectInventory) }
    Push-Location -LiteralPath $WorkRoot
    try { & $Python @runArgs } finally { Pop-Location }
    exit $LASTEXITCODE
}
finally {
    $env:PYTHONDONTWRITEBYTECODE = $savedBytecode
    $env:PYTHONPATH = $savedPath
}
