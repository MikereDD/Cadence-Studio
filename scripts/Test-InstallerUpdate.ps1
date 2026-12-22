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
# Most of the time is spent waiting for real processes, so the checks run in parallel shards, each with its
# own disposable root and target version. Checks that hold the machine-wide Setup mutex would make every
# other shard see a running Setup, so they run alone afterwards. Every defined check must run exactly once.
$runner = Join-Path $out 'runner\CadenceStudio.InstallerUpdate.Tests.exe'
$fakes = @((Join-Path $out 'fake-setup\FakeSetup.exe'), (Join-Path $out 'fake-cadence'))
$count = [Math]::Max(1, [Math]::Min(6, [int]([Environment]::ProcessorCount / 3)))
$failed = $false
$merged = @()
$defined = @()
foreach ($phase in @(0..($count - 1) | ForEach-Object { "$_/$count" }), @('exclusive')) {
    $runs = foreach ($shard in $phase) {
        $name = $shard.Replace('/', '-of-')
        $evidence = Join-Path $out "shard-$name.json"
        $start = [Diagnostics.ProcessStartInfo]::new($runner)
        foreach ($a in $fakes + $evidence) { $start.ArgumentList.Add($a) }
        $start.Environment['CADENCE_TEST_SHARD'] = $shard
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $process = [Diagnostics.Process]::Start($start)
        @{ Shard = $shard; Evidence = $evidence; Process = $process; Out = $process.StandardOutput.ReadToEndAsync(); Err = $process.StandardError.ReadToEndAsync() }
    }
    foreach ($run in $runs) {
        $run.Process.WaitForExit()
        Write-Host "--- shard $($run.Shard): exit $($run.Process.ExitCode)"
        Write-Host $run.Out.Result
        if ($run.Err.Result) { Write-Host $run.Err.Result }
        if ($run.Process.ExitCode -ne 0) { $failed = $true }
        if (-not (Test-Path -LiteralPath $run.Evidence)) { $failed = $true; Write-Host "shard $($run.Shard) produced no result"; continue }
        $result = Get-Content -LiteralPath $run.Evidence -Raw | ConvertFrom-Json
        $merged += $result.results
        $defined += $result.defined
    }
}
$total = @($defined | Sort-Object -Unique)
$names = @($merged.name | Sort-Object -Unique)
if ($total.Count -ne 1 -or $merged.Count -ne $total[0] -or $names.Count -ne $merged.Count) {
    Write-Host "Shards ran $($merged.Count) checks ($($names.Count) distinct); defined: $($total -join ', ')"
    $failed = $true
}
$passed = @($merged | Where-Object pass).Count
if ($passed -ne $merged.Count) { $failed = $true }
if ($EvidencePath) {
    [ordered]@{
        suite = 'CadenceStudio.InstallerUpdate.Tests'; utc = [DateTime]::UtcNow.ToString('o'); shards = $count
        defined = $total; passed = $passed; failed = $merged.Count - $passed; results = @($merged | Sort-Object name)
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $EvidencePath -Encoding utf8
}
Write-Host "$passed/$($merged.Count) passed ($($total -join ',') defined, $count shards + exclusive)"
exit [int]$failed
