[CmdletBinding()]
param(
    [ValidateSet('win-x64','win-arm64')]
    [string]$Runtime = 'win-x64',
    [string]$InnoCompilerPath,
    [switch]$NoRestore,
    [switch]$Qualification,
    # cadence-install-receipt.json of the release this one follows. Required after v1.8.1, the first
    # release with a receipt, so that no payload file can be dropped without a retirement declaration.
    [string]$PriorReceiptPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
$publishScript = Join-Path $root 'packaging\Publish-CadenceStudio.ps1'
$publishDir = & $publishScript -Runtime $Runtime -Deployment SelfContained -Configuration Release -NoRestore:$NoRestore -Clean -Qualification:$Qualification
if ($publishDir -is [array]) { $publishDir = $publishDir[-1] }
$publishDir = [string]$publishDir
if (-not (Test-Path -LiteralPath $publishDir -PathType Container)) {
    throw "Publish directory was not returned correctly: $publishDir"
}

if ($InnoCompilerPath) {
    if (-not (Test-Path -LiteralPath $InnoCompilerPath -PathType Leaf)) {
        throw "The supplied Inno Setup compiler path does not exist: $InnoCompilerPath"
    }
    $iscc = (Resolve-Path -LiteralPath $InnoCompilerPath).Path
}
else {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    $isccCandidates = @(
        if ($command) { $command.Source }
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) }
    $iscc = $isccCandidates | Select-Object -First 1
}

if (-not $iscc) {
    throw "Inno Setup 6 was not found. Install it with 'winget install --id JRSoftware.InnoSetup -e', or pass -InnoCompilerPath."
}
Write-Host "Inno Setup compiler: $iscc" -ForegroundColor DarkGray

# Protocol 4: the install receipt is compiled into Setup (covered by its detached signature).
& (Join-Path $root 'packaging\New-InstallReceipt.ps1') -PublishDir $publishDir -Version $version -Runtime $Runtime
if ($PriorReceiptPath) {
    & (Join-Path $root 'packaging\Test-PayloadRetirement.ps1') -PriorReceipt $PriorReceiptPath -NewReceipt (Join-Path $publishDir 'cadence-install-receipt.json')
}
elseif ([version]($version -replace '-.*$') -gt [version]'1.8.1') {
    throw 'Pass -PriorReceiptPath (the previous release''s cadence-install-receipt.json) so dropped payload files are detected.'
}

$releaseDir = if ($Qualification) { Join-Path $root "artifacts\qualification\release\$version" } else { Join-Path $root "artifacts\release\$version" }
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
# Windows PE VersionInfoVersion requires four numeric components (Major.Minor.Patch.Build).
# Stable releases map to Major.Minor.Patch.0 (preserving existing production metadata);
# development releases (-dev.N) map to Major.Minor.Patch.N while AppVersion, OutputBaseFilename,
# VersionInfoTextVersion, VersionInfoProductTextVersion, and the install receipt keep the full semantic version.
if ($version -match '^([0-9]+\.[0-9]+\.[0-9]+)(?:-dev\.([0-9]+)(?:\.[0-9]+)*)?$') {
    $coreNumeric = $Matches[1]
    $devBuild = 0
    if ($Matches[2]) {
        $parsedDev = [int]$Matches[2]
        if ($parsedDev -lt 0 -or $parsedDev -gt 65535) {
            throw "Development build number '$($Matches[2])' exceeds Windows numeric VersionInfoVersion range (0..65535)."
        }
        $devBuild = $parsedDev
    }
    $numericVersion = "$coreNumeric.$devBuild"
} else {
    throw "Version '$version' does not match supported semantic release format (Major.Minor.Patch or Major.Minor.Patch-dev.N)."
}
$iss = Join-Path $root 'installer\CadenceStudio.iss'
& $iscc "/DMyAppVersion=$version" "/DMyAppNumericVersion=$numericVersion" "/DPublishDir=$publishDir" "/DOutputDir=$releaseDir" "/DArchitecture=$Runtime" $iss
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

$installer = Get-ChildItem -LiteralPath $releaseDir -Filter "CadenceStudio-$version-*-Setup.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $installer) { throw 'Installer completed, but the setup executable was not found.' }
$hash = (Get-FileHash -LiteralPath $installer.FullName -Algorithm SHA256).Hash
"$hash  $($installer.Name)" | Set-Content -LiteralPath "$($installer.FullName).sha256" -Encoding ascii
Write-Host "Installer: $($installer.FullName)" -ForegroundColor Green
Write-Host "SHA256: $hash" -ForegroundColor DarkGray
