[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$Version,
    [ValidateSet('win-x64','win-arm64')][string]$Runtime = 'win-x64'
)
# Writes cadence-install-receipt.json: every file Setup installs (relative path -> lowercase SHA-256).
# Setup includes it, so the receipt is covered by the Setup's detached signature. The updater uses it
# for final target verification and as the ownership record during rollback.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PublishDir).Path.TrimEnd('\')
$receiptName = 'cadence-install-receipt.json'
$files = [ordered]@{}
Get-ChildItem -LiteralPath $root -Recurse -File -Force |
    Where-Object { $_.Name -ne $receiptName -or $_.DirectoryName.TrimEnd('\') -ne $root } |
    ForEach-Object {
        if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point in publish output: $($_.FullName)" }
        [pscustomobject]@{ Rel = $_.FullName.Substring($root.Length + 1).Replace('\', '/'); Path = $_.FullName }
    } | Sort-Object { $_.Rel } -CaseSensitive | ForEach-Object {
        $files[$_.Rel] = (Get-FileHash -LiteralPath $_.Path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
if (-not $files.Contains('CadenceStudio.exe') -or -not $files.Contains('updater/CadenceStudio.Updater.exe')) {
    throw 'Publish output is missing the application or updater executable.'
}
$receipt = [ordered]@{
    formatVersion = 1
    appId = 'cadence-studio'
    innoAppId = 'B63B1A23-41A9-4C5E-A4C7-AD4C82CB34E8'
    version = $Version
    architecture = $Runtime
    files = $files
}
[IO.File]::WriteAllText((Join-Path $root $receiptName), ($receipt | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
Write-Host "Install receipt: $($files.Count) files" -ForegroundColor DarkGray
