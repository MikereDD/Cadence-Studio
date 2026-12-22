[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('S1', 'S2', 'S3', 'S4', 'S5')][string]$Scenario,
    [Parameter(Mandatory)][string]$QualRoot,          # output of Build-QualificationSet.ps1
    [Parameter(Mandatory)][string]$EvidenceRoot,
    [Parameter(Mandatory)][string]$Released170Setup,
    [Parameter(Mandatory)][string]$Released180Setup,
    [int]$TimeoutMinutes = 60
)
# Host orchestrator: runs one guest scenario in a fresh, networkless Windows Sandbox and collects its
# evidence. Only the sandbox this script starts is stopped. Nothing on the host installation or the
# host user's Cadence profile is read or written.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $here '..\..\..')).Path

$listed = (& wsb list --raw | Out-String) | ConvertFrom-Json
$running = @($listed.WindowsSandboxEnvironments)
if ($running.Count -gt 0) { throw "A Windows Sandbox is already running; refusing to start another: $($listed | ConvertTo-Json -Compress)" }

$inputs = Join-Path $EvidenceRoot 'sandbox-inputs'
$scripts = Join-Path $EvidenceRoot 'sandbox-scripts'
$out = Join-Path $EvidenceRoot ("sandbox-{0}-{1:yyyyMMdd-HHmmss}" -f $Scenario, (Get-Date))
foreach ($d in $inputs, $scripts, $out, (Join-Path $inputs 'bridge')) { New-Item -ItemType Directory -Force $d | Out-Null }

# Released Setups are authenticated with the pinned production identity before use.
foreach ($s in $Released170Setup, $Released180Setup) {
    Copy-Item -LiteralPath $s (Join-Path $inputs (Split-Path -Leaf $s)) -Force
    if (Test-Path "$s.sig") { Copy-Item -LiteralPath "$s.sig" (Join-Path $inputs ((Split-Path -Leaf $s) + '.sig')) -Force }
}
$bridge = Join-Path $QualRoot 'artifacts\qual-1.8.1\CadenceStudio-1.8.1-win-x64-Setup.exe'
Copy-Item $bridge, "$bridge.sig" (Join-Path $inputs 'bridge') -Force
Copy-Item (Join-Path $QualRoot 'artifacts\test-only-public.pem') $inputs -Force
Copy-Item (Join-Path $repo 'packaging\Verify-CadenceRelease.ps1') $inputs -Force
Copy-Item (Join-Path $here 'Guest-Common.ps1'), (Join-Path $here 'Run-Scenario.ps1') $scripts -Force

$config = @"
<Configuration>
  <vGPU>Disable</vGPU>
  <Networking>Disable</Networking>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <PrinterRedirection>Disable</PrinterRedirection>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <ProtectedClient>Enable</ProtectedClient>
  <MemoryInMB>6144</MemoryInMB>
  <MappedFolders>
    <MappedFolder><HostFolder>$QualRoot</HostFolder><SandboxFolder>C:\Qual</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$inputs</HostFolder><SandboxFolder>C:\Inputs</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$scripts</HostFolder><SandboxFolder>C:\Scripts</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$out</HostFolder><SandboxFolder>C:\Out</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Minimized -File C:\Scripts\Run-Scenario.ps1 -Scenario $Scenario</Command></LogonCommand>
</Configuration>
"@
Set-Content -LiteralPath (Join-Path $out "$Scenario.wsb") -Value $config -Encoding UTF8

$start = & wsb start --config $config --raw | Out-String
$id = ($start | ConvertFrom-Json).Id
if (-not $id) { throw "wsb start returned no id: $start" }
"started $id" | Set-Content (Join-Path $out 'host.txt')
try {
    $connect = $null
    Start-Sleep 5
    # Interactive session (triggers the logon command, allows UI automation). `wsb connect` blocks while
    # the session window is open, so it runs detached; stopping the sandbox ends it.
    $connect = Start-Process -FilePath 'wsb.exe' -ArgumentList 'connect', '--id', $id -PassThru -WindowStyle Hidden
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ((Get-Date) -lt $deadline -and -not (Test-Path (Join-Path $out 'done.txt'))) { Start-Sleep 5 }
    if (-not (Test-Path (Join-Path $out 'done.txt'))) { "TIMEOUT after $TimeoutMinutes minutes" | Add-Content (Join-Path $out 'host.txt') }
} finally {
    & wsb stop --id $id | Out-Null
    if ((Get-Variable connect -ErrorAction SilentlyContinue) -and $connect -and -not $connect.HasExited) { $connect.WaitForExit(15000) | Out-Null; if (-not $connect.HasExited) { $connect.Kill() } }
    "stopped $id" | Add-Content (Join-Path $out 'host.txt')
}
$resultFile = Join-Path $out 'results.json'
if (Test-Path $resultFile) {
    $r = Get-Content -Raw $resultFile | ConvertFrom-Json
    "$Scenario passed=$($r.Passed) failed=$($r.Failed) evidence=$out"
    $r.Checks | Where-Object { -not $_.Pass } | ForEach-Object { "FAIL: $($_.Check) ($($_.Detail))" }
} else { "$Scenario produced no results; evidence=$out" }
