[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputRoot,
    [string]$Commit = 'HEAD',
    [string]$InnoCompilerPath,
    # Re-sign feeds from an existing artifacts.json without rebuilding Setups.
    [switch]$FeedsOnly,
    # Internal: build one variant in this process. The variants are independent and are built in parallel.
    [string]$OnlyVariant
)
# Builds the disposable-environment qualification set from one exact commit:
#   prod-1.8.1    production candidate Setup (production trust anchor + HTTPS feed). Unsigned here:
#                 detached release signing is an owner action with the production key.
#   qual-1.8.1    bridge built with CadenceQualificationBuild (test-only key + local folder feed)
#   qual-1.8.2    the next release, to demonstrate automatic updates through the bridge. It no longer ships
#                 one harmless file (WebView2 XML documentation) and declares it retired.
#   qual-1.8.3    an authenticated but unhealthy release (CadenceStudio.Core.dll omitted from the
#                 payload, receipt regenerated) to exercise real-Inno rollback
# and test-key-signed installer feeds for each qualification target.
# Requires PowerShell 7 (.NET ECDsa PEM import). Never uses or reads a production private key.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$sha = (& git -C $repo rev-parse $Commit).Trim()
if ($LASTEXITCODE) { throw 'Cannot resolve commit.' }
New-Item -ItemType Directory -Force $OutputRoot | Out-Null
$OutputRoot = (Resolve-Path $OutputRoot).Path
$artifacts = Join-Path $OutputRoot 'artifacts'
New-Item -ItemType Directory -Force $artifacts | Out-Null

function Set-Version([string]$src, [string]$version) {
    Set-Content -LiteralPath (Join-Path $src 'VERSION') -Value $version -NoNewline -Encoding ascii
    $info = Join-Path $src 'src\CadenceStudio.Core\ProductInfo.cs'
    (Get-Content -Raw $info) -replace 'DisplayVersion = "v[0-9.]+"', "DisplayVersion = `"v$version`"" `
        -replace 'InformationalVersion = "[0-9.]+"', "InformationalVersion = `"$version`"" | Set-Content -NoNewline $info
    foreach ($proj in 'src\CadenceStudio.App\CadenceStudio.App.csproj', 'updater\CadenceStudio.Updater\CadenceStudio.Updater.csproj') {
        $p = Join-Path $src $proj
        (Get-Content -Raw $p) -replace '<AssemblyVersion>[0-9.]+</AssemblyVersion>', "<AssemblyVersion>$version.0</AssemblyVersion>" `
            -replace '<FileVersion>[0-9.]+</FileVersion>', "<FileVersion>$version.0</FileVersion>" `
            -replace '<InformationalVersion>[0-9.]+</InformationalVersion>', "<InformationalVersion>$version</InformationalVersion>" | Set-Content -NoNewline $p
    }
}

$RetiredFile = 'Microsoft.Web.WebView2.Wpf.xml'

# -Drop: files removed from the published payload. -Retire: files declared in packaging/retired-payload.json.
function Build-Variant([string]$name, [string]$version, [bool]$qualification, [string[]]$Drop = @(), [string[]]$Retire = @()) {
    $src = Join-Path $OutputRoot "build\$name"
    if (Test-Path $src) { Remove-Item -Recurse -Force $src }
    New-Item -ItemType Directory -Force $src | Out-Null
    $archive = Join-Path $OutputRoot "build\$name.tar"
    & git -C $repo archive --format=tar -o $archive $sha
    if ($LASTEXITCODE) { throw 'git archive failed.' }
    & (Join-Path $env:SystemRoot 'System32\tar.exe') -xf $archive -C $src
    if ($LASTEXITCODE) { throw 'tar extract failed.' }
    Remove-Item $archive
    if ($version -ne (Get-Content -Raw (Join-Path $src 'VERSION')).Trim()) { Set-Version $src $version }
    $log = Join-Path $OutputRoot "build\$name.log"
    if ($Retire.Count) {
        $declaration = Join-Path $src 'packaging\retired-payload.json'
        $json = Get-Content -Raw $declaration | ConvertFrom-Json
        $json.retired = @($Retire)
        $json | ConvertTo-Json | Set-Content -LiteralPath $declaration -Encoding utf8
    }
    if (-not $Drop.Count) {
        & (Join-Path $src 'packaging\New-Installer.ps1') -Runtime win-x64 -Qualification:$qualification -InnoCompilerPath $InnoCompilerPath *>&1 | Out-File $log
    } else {
        $publish = & (Join-Path $src 'packaging\Publish-CadenceStudio.ps1') -Runtime win-x64 -Deployment SelfContained -Configuration Release -Clean -Qualification:$qualification 6>&1 2>&1 | Tee-Object -FilePath $log | Select-Object -Last 1
        $publish = [string]$publish
        foreach ($file in $Drop) { Remove-Item -LiteralPath (Join-Path $publish $file) }
        & (Join-Path $src 'packaging\New-InstallReceipt.ps1') -PublishDir $publish -Version $version -Runtime win-x64 *>> $log
        $iscc = if ($InnoCompilerPath) { $InnoCompilerPath } else { "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" }
        $rel = Join-Path $src "artifacts\qualification\release\$version"
        New-Item -ItemType Directory -Force $rel | Out-Null
        & $iscc "/DMyAppVersion=$version" "/DPublishDir=$publish" "/DOutputDir=$rel" "/DArchitecture=win-x64" (Join-Path $src 'installer\CadenceStudio.iss') *>> $log
        if ($LASTEXITCODE) { throw "ISCC failed for $name" }
    }
    $kind = if ($qualification) { 'qualification' } else { '' }
    $setup = Get-ChildItem -Recurse (Join-Path $src 'artifacts') -Filter "CadenceStudio-$version-win-x64-Setup.exe" | Select-Object -First 1
    if (-not $setup) { throw "No Setup produced for $name (see $log)" }
    $dest = Join-Path $artifacts $name
    New-Item -ItemType Directory -Force $dest | Out-Null
    Copy-Item $setup.FullName $dest
    $pub = Get-ChildItem -Directory (Join-Path $src "artifacts\$(if ($qualification) { 'qualification\' })publish\$version") | Select-Object -First 1
    Copy-Item (Join-Path $pub.FullName 'cadence-install-receipt.json') $dest
    [pscustomobject]@{ Variant = $name; Version = $version; Qualification = $qualification; Setup = (Join-Path $dest $setup.Name)
        Sha256 = (Get-FileHash (Join-Path $dest $setup.Name)).Hash.ToLowerInvariant(); Size = $setup.Length; Commit = $sha }
}

if ($FeedsOnly) {
    $results = @(Get-Content -Raw (Join-Path $OutputRoot 'artifacts.json') | ConvertFrom-Json)
    $sha = $results[0].Commit
} else {
    $variants = [ordered]@{
        'prod-1.8.1' = { Build-Variant 'prod-1.8.1' '1.8.1' $false }
        'qual-1.8.1' = { Build-Variant 'qual-1.8.1' '1.8.1' $true }
        'qual-1.8.2' = { Build-Variant 'qual-1.8.2' '1.8.2' $true -Drop $RetiredFile -Retire $RetiredFile }
        # Unhealthy: without CadenceStudio.Core.dll of its own version the application cannot start.
        'qual-1.8.3-unhealthy' = { Build-Variant 'qual-1.8.3-unhealthy' '1.8.3' $true -Drop $RetiredFile, 'CadenceStudio.Core.dll' -Retire $RetiredFile }
    }
    if ($OnlyVariant) {
        & $variants[$OnlyVariant] | ConvertTo-Json | Set-Content (Join-Path $OutputRoot "build\$OnlyVariant.json")
        return
    }
    $builds = foreach ($name in $variants.Keys) {
        $buildArgs = @('-NoProfile', '-File', $PSCommandPath, '-OutputRoot', $OutputRoot, '-Commit', $sha, '-OnlyVariant', $name)
        if ($InnoCompilerPath) { $buildArgs += '-InnoCompilerPath', $InnoCompilerPath }
        New-Item -ItemType Directory -Force (Join-Path $OutputRoot 'build') | Out-Null
        @{ Name = $name; Process = Start-Process pwsh -ArgumentList ($buildArgs | ForEach-Object { "`"$_`"" }) -PassThru -WindowStyle Hidden -RedirectStandardError (Join-Path $OutputRoot "build\$name.err.log") }
    }
    $results = foreach ($build in $builds) {
        $null = $build.Process.Handle
        $build.Process.WaitForExit()
        if ($build.Process.ExitCode -ne 0) { throw "$($build.Name) failed: $(Get-Content -Raw (Join-Path $OutputRoot "build\$($build.Name).err.log"))" }
        Get-Content -Raw (Join-Path $OutputRoot "build\$($build.Name).json") | ConvertFrom-Json
    }
    $results = @($results)
    # The release gate: 1.8.2 declares what it dropped; the deliberately broken 1.8.3 does not and must be refused.
    $gate = Join-Path $repo 'packaging\Test-PayloadRetirement.ps1'
    & $gate -PriorReceipt (Join-Path $artifacts 'qual-1.8.1\cadence-install-receipt.json') -NewReceipt (Join-Path $artifacts 'qual-1.8.2\cadence-install-receipt.json')
    $refused = $false
    try { & $gate -PriorReceipt (Join-Path $artifacts 'qual-1.8.2\cadence-install-receipt.json') -NewReceipt (Join-Path $artifacts 'qual-1.8.3-unhealthy\cadence-install-receipt.json') }
    catch { $refused = $_.Exception.Message -like '*CadenceStudio.Core.dll*'; Write-Host "Payload gate refused 1.8.3 as expected: $($_.Exception.Message)" }
    if (-not $refused) { throw 'The payload retirement gate accepted an undeclared removal.' }
}

# ---- feeds signed with the repository's test-only key
$pem = Get-Content -Raw (Join-Path $repo 'tests\SigningFixture.Core\test-only-private.pem')
$key = [System.Security.Cryptography.ECDsa]::Create(); $key.ImportFromPem($pem)
$fingerprint = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($key.ExportSubjectPublicKeyInfo())).ToLowerInvariant()
function Sign([byte[]]$bytes) { $key.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence) }
function Hex([byte[]]$bytes) { [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() }

function New-Feed([string]$feedName, [string]$variant, [long]$sequence, [switch]$TamperInstaller) {
    $r = $results | Where-Object Variant -eq $variant
    $feed = Join-Path $OutputRoot "feeds\$feedName"
    if (Test-Path $feed) { Remove-Item -Recurse -Force $feed }
    $relDir = Join-Path $feed "releases\v$($r.Version)"
    New-Item -ItemType Directory -Force $relDir | Out-Null
    $name = Split-Path -Leaf $r.Setup
    $bytes = [IO.File]::ReadAllBytes($r.Setup)
    $sig = Sign $bytes
    if ($TamperInstaller) { $bytes[$bytes.Length - 4096] = $bytes[$bytes.Length - 4096] -bxor 0x20 }
    [IO.File]::WriteAllBytes((Join-Path $relDir $name), $bytes)
    [IO.File]::WriteAllBytes((Join-Path $relDir "$name.sig"), $sig)
    $url = "https://github.com/MikereDD/Cadence-Studio/releases/download/v$($r.Version)/$name"
    $origBytes = [IO.File]::ReadAllBytes($r.Setup)
    $manifest = [ordered]@{
        schemaVersion = 4; manifestSequence = $sequence; appId = 'cadence-studio'; displayName = 'Cadence Studio'
        platform = 'windows'; architecture = 'win-x64'; channel = 'stable'; version = $r.Version
        publishedAt = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'); minimumVersion = '1.8.1'
        updaterProtocolVersion = 4; minimumUpdaterProtocolVersion = 4; mandatory = $false; mandatoryReason = $null
        releaseNotesUrl = "docs/releases/v$($r.Version).md"; changelogUrl = 'CHANGELOG.md'
        installer = [ordered]@{
            packageKind = 'inno-setup'; installScope = 'per-user'; innoAppId = 'B63B1A23-41A9-4C5E-A4C7-AD4C82CB34E8'
            fileName = $name; downloadUrl = $url; size = $origBytes.Length; sha256 = (Hex $origBytes)
            signature = [ordered]@{ algorithm = 'ecdsa-sha256'; fileName = "$name.sig"; downloadUrl = "$url.sig"; size = $sig.Length
                sha256 = (Hex $sig); keyId = 'cadence-test-only'; publicKeySha256 = $fingerprint }
            authenticodeSignerThumbprint = $null
        }
        source = [ordered]@{ repositoryUrl = 'https://github.com/MikereDD/Cadence-Studio'; tag = "v$($r.Version)"; commit = $sha }
        rollback = [ordered]@{ supported = $true; retainVersions = 1; minimumRollbackVersion = '1.8.1' }
    }
    $mbytes = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Depth 6))
    [IO.File]::WriteAllBytes((Join-Path $feed 'installer-manifest.json'), $mbytes)
    [IO.File]::WriteAllBytes((Join-Path $feed 'installer-manifest.json.sig'), (Sign $mbytes))
}
# Sequences follow the order the sandbox scenarios observe them (one counter per channel).
if (Test-Path (Join-Path $OutputRoot 'feeds')) { Remove-Item -Recurse -Force (Join-Path $OutputRoot 'feeds') }
New-Feed 'seq201-1.8.2-tampered' 'qual-1.8.2' 201 -TamperInstaller
New-Feed 'seq202-1.8.2' 'qual-1.8.2' 202
New-Feed 'seq203-1.8.3-unhealthy' 'qual-1.8.3-unhealthy' 203
New-Feed 'seq204-1.8.2' 'qual-1.8.2' 204
New-Feed 'seq205-1.8.2' 'qual-1.8.2' 205
New-Feed 'seq206-1.8.2' 'qual-1.8.2' 206

# Manual-bridge inputs: the qualification bridge Setup with a detached test-key signature, and the
# test public key, so the guest can exercise Verify-CadenceRelease.ps1 exactly as a user would.
$bridge = ($results | Where-Object Variant -eq 'qual-1.8.1').Setup
[IO.File]::WriteAllBytes("$bridge.sig", (Sign ([IO.File]::ReadAllBytes($bridge))))
Set-Content -LiteralPath (Join-Path $artifacts 'test-only-public.pem') -Value $key.ExportSubjectPublicKeyInfoPem() -Encoding ascii

$results | ConvertTo-Json | Set-Content (Join-Path $OutputRoot 'artifacts.json')
$results | Format-Table Variant, Version, Size, Sha256 -AutoSize | Out-String -Width 200
