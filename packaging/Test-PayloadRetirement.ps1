[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PriorReceipt,
    [Parameter(Mandatory)][string]$NewReceipt
)
# Release gate for the obsolete-file retirement contract. Inno never removes files a newer Setup stops
# shipping, and the updater only retires what the new receipt declares, so a file that silently drops out
# of the payload would stay installed forever. Every dropped file must therefore be declared in
# packaging/retired-payload.json, or the release does not build.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$prior = Get-Content -LiteralPath $PriorReceipt -Raw | ConvertFrom-Json
$new = Get-Content -LiteralPath $NewReceipt -Raw | ConvertFrom-Json
foreach ($r in $prior, $new) {
    if ($r.formatVersion -ne 1 -or $r.appId -ne 'cadence-studio') { throw 'Not a Cadence Studio install receipt.' }
}
if ($prior.architecture -ne $new.architecture) { throw "Receipts are for different architectures: $($prior.architecture), $($new.architecture)." }
$shipped = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($p in $new.files.PSObject.Properties) { [void]$shipped.Add($p.Name) }
$declared = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
if ($new.PSObject.Properties['retired']) { foreach ($p in $new.retired) { [void]$declared.Add($p) } }
if ($prior.PSObject.Properties['retired']) {
    # Declarations are cumulative: dropping one strands the file for anyone who skipped a release.
    $lost = @($prior.retired | Where-Object { -not $declared.Contains($_) -and -not $shipped.Contains($_) })
    if ($lost.Count) { throw "Retirement declarations were removed: $($lost -join ', ')" }
}
$dropped = @($prior.files.PSObject.Properties.Name | Where-Object { -not $shipped.Contains($_) })
$undeclared = @($dropped | Where-Object { -not $declared.Contains($_) })
if ($undeclared.Count) {
    throw "$($undeclared.Count) file(s) shipped in $($prior.version) are missing from $($new.version) and not declared in packaging/retired-payload.json: $($undeclared -join ', ')"
}
Write-Host "Payload retirement: $($prior.version) -> $($new.version): $($dropped.Count) dropped, all declared." -ForegroundColor DarkGreen
