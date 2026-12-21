[CmdletBinding()]
param([string]$EvidencePath)
# Protocol-4 installer-managed updater: offline controls and coordinator lifecycle on the host using
# disposable roots, a fake Inno Setup and a fake application. Never touches HKCU, the production
# profile or any installed Cadence Studio.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$out = Join-Path $root 'artifacts\test\installer-update'
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
& dotnet publish (Join-Path $root 'tests\InstallerUpdate.FakeSetup\InstallerUpdate.FakeSetup.csproj') -c Release -o (Join-Path $out 'fake-setup') -nologo -v q
if ($LASTEXITCODE) { throw 'Fake Setup publish failed.' }
& dotnet build (Join-Path $root 'tests\InstallerUpdate.FakeCadence\InstallerUpdate.FakeCadence.csproj') -c Release -o (Join-Path $out 'fake-cadence') -nologo -v q
if ($LASTEXITCODE) { throw 'Fake application build failed.' }
& dotnet build (Join-Path $root 'tests\CadenceStudio.InstallerUpdate.Tests\CadenceStudio.InstallerUpdate.Tests.csproj') -c Debug -o (Join-Path $out 'runner') -nologo -v q
if ($LASTEXITCODE) { throw 'Test runner build failed.' }
$arguments = @((Join-Path $out 'fake-setup\FakeSetup.exe'), (Join-Path $out 'fake-cadence'))
if ($EvidencePath) { $arguments += $EvidencePath }
& (Join-Path $out 'runner\CadenceStudio.InstallerUpdate.Tests.exe') @arguments
exit $LASTEXITCODE
