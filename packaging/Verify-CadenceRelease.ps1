<#
.SYNOPSIS
  Verifies a downloaded Cadence Studio release file (Setup or ZIP) against its detached signature before
  it is run. Works in Windows PowerShell 5.1 and PowerShell 7 with no additional modules.

.DESCRIPTION
  Manual bridge migration for v1.7.0 and v1.8.0 installations: those versions cannot authenticate an
  installer themselves, so the user verifies the bridge Setup with this script and only then runs it.
  The production release identity (cadence-release-2026-01, ECDSA P-256 / SHA-256) is pinned below; a
  key supplied by a download page or a manifest is never trusted.

.EXAMPLE
  .\Verify-CadenceRelease.ps1 -Path .\CadenceStudio-1.8.1-win-x64-Setup.exe
  (expects CadenceStudio-1.8.1-win-x64-Setup.exe.sig beside it)
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [string]$SignaturePath,
    [string]$ExpectedSha256,
    # Qualification only: verify against a non-production key (e.g. the repository test-only key).
    [string]$QualificationPublicKeyPem
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ProductionKeyId = 'cadence-release-2026-01'
$ProductionPublicKeyPem = @'
-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEKzja2RJnemUzPZYXAik8uvvTIujy
V8wIDdEflhsiuNe9Xsjn6g6olcfqC/DJx7IaAw0zeCNUZDOLt5RWTh3qDg==
-----END PUBLIC KEY-----
'@
$ProductionSpkiSha256 = 'a74a231a353a9ab28d9368b931620e98d1e5cb52f7416f56b1d8dc4c81c405df'

function Get-Sha256Hex([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return (($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $sha.Dispose() }
}

function ConvertFrom-Pem([string]$pem) {
    $body = ($pem -split "`r?`n" | Where-Object { $_ -and $_ -notmatch '^-----' }) -join ''
    return [Convert]::FromBase64String($body)
}

function ConvertTo-P1363([byte[]]$der, [int]$size) {
    # DER: 30 len 02 lenR R 02 lenS S  ->  R||S, each left-padded/trimmed to $size bytes.
    if ($der.Length -lt 8 -or $der[0] -ne 0x30) { throw 'Signature is not a DER sequence.' }
    $i = 2
    if ($der[1] -band 0x80) { $i = 2 + ($der[1] -band 0x7f) }
    $parts = @()
    for ($n = 0; $n -lt 2; $n++) {
        if ($der[$i] -ne 0x02) { throw 'Signature integer expected.' }
        $len = $der[$i + 1]; $start = $i + 2
        $value = [byte[]]$der[$start..($start + $len - 1)]
        while ($value.Length -gt $size -and $value[0] -eq 0) { $value = [byte[]]$value[1..($value.Length - 1)] }
        if ($value.Length -gt $size) { throw 'Signature integer too long.' }
        $padded = New-Object byte[] $size
        [Array]::Copy($value, 0, $padded, $size - $value.Length, $value.Length)
        $parts += , $padded
        $i = $start + $len
    }
    if ($i -ne $der.Length) { throw 'Trailing data after signature.' }
    return [byte[]]($parts[0] + $parts[1])
}

$file = (Resolve-Path -LiteralPath $Path).Path
if (-not $SignaturePath) { $SignaturePath = "$file.sig" }
$sigFile = (Resolve-Path -LiteralPath $SignaturePath).Path
$bytes = [IO.File]::ReadAllBytes($file)
$signature = [IO.File]::ReadAllBytes($sigFile)
if ($signature.Length -lt 8 -or $signature.Length -gt 16384) { throw 'Signature size is invalid.' }

$pem = $ProductionPublicKeyPem
$expectedSpki = $ProductionSpkiSha256
$identity = $ProductionKeyId
if ($QualificationPublicKeyPem) {
    Write-Warning 'QUALIFICATION MODE: verifying against a NON-PRODUCTION key. Never use this for real releases.'
    $pem = $QualificationPublicKeyPem; $expectedSpki = $null; $identity = 'qualification-key'
}
$spki = ConvertFrom-Pem $pem
$spkiHash = Get-Sha256Hex $spki
if ($expectedSpki -and $spkiHash -ne $expectedSpki) { throw 'Pinned key fingerprint mismatch: this script has been altered.' }
$prefix = '3059301306072a8648ce3d020106082a8648ce3d030107034200'
$header = ($spki[0..25] | ForEach-Object { $_.ToString('x2') }) -join ''
if ($spki.Length -ne 91 -or $header -ne $prefix -or $spki[26] -ne 0x04) { throw 'Only ECDSA P-256 uncompressed public keys are supported.' }

$blob = New-Object byte[] 72
[Array]::Copy([BitConverter]::GetBytes([int]0x31534345), 0, $blob, 0, 4)   # BCRYPT_ECDSA_PUBLIC_P256_MAGIC
[Array]::Copy([BitConverter]::GetBytes([int]32), 0, $blob, 4, 4)
[Array]::Copy($spki, 27, $blob, 8, 64)
$cng = [System.Security.Cryptography.CngKey]::Import($blob, [System.Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
$ecdsa = New-Object System.Security.Cryptography.ECDsaCng($cng)
try {
    $ecdsa.HashAlgorithm = [System.Security.Cryptography.CngAlgorithm]::Sha256
    $valid = $ecdsa.VerifyData($bytes, (ConvertTo-P1363 $signature 32))
} finally { $ecdsa.Dispose(); $cng.Dispose() }

$hash = Get-Sha256Hex $bytes
if ($ExpectedSha256 -and $hash -ne $ExpectedSha256.ToLowerInvariant()) { throw "SHA-256 mismatch: $hash" }
if (-not $valid) {
    Write-Host "NOT VERIFIED: $([IO.Path]::GetFileName($file)) is not signed by $identity. Do not run it." -ForegroundColor Red
    exit 1
}
Write-Host "VERIFIED: $([IO.Path]::GetFileName($file)) is signed by $identity (SHA-256 $hash)." -ForegroundColor Green
exit 0
