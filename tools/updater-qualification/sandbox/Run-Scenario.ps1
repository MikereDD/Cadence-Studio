param([Parameter(Mandatory)][ValidateSet('S1', 'S2', 'S3')][string]$Scenario)
# Guest entry point (Windows Sandbox LogonCommand). Inputs (read-only):
#   C:\Qual    qualification set from Build-QualificationSet.ps1 (artifacts\*, feeds\*)
#   C:\Inputs  released v1.7.0 / v1.8.0 Setups, the bridge Setup + test signature, Verify-CadenceRelease.ps1,
#              the test-only public key
# Output (read-write): C:\Out  guest.log, setup logs, transaction evidence, results.json, done.txt
. (Join-Path $PSScriptRoot 'Guest-Common.ps1')
Start-Transcript -LiteralPath (Join-Path $Out 'transcript.txt') | Out-Null
$released170 = Join-Path $Inputs 'CadenceStudio-1.7.0-win-x64-Setup.exe'
$released180 = Join-Path $Inputs 'CadenceStudio-1.8.0-win-x64-Setup.exe'
$bridgeQual = Join-Path $Inputs 'bridge\CadenceStudio-1.8.1-win-x64-Setup.exe'
$bridgeProd = Join-Path $Qual 'artifacts\prod-1.8.1\CadenceStudio-1.8.1-win-x64-Setup.exe'
$testKey = Get-Content -Raw (Join-Path $Inputs 'test-only-public.pem')

function Invoke-Verify([string]$path, [string]$label, [bool]$expectOk) {
    $out = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Inputs 'Verify-CadenceRelease.ps1') -Path $path -QualificationPublicKeyPem $testKey 2>&1
    $code = $LASTEXITCODE
    Log (($out | Out-String).Trim())
    Check (($code -eq 0) -eq $expectOk) "$label manual Verify-CadenceRelease $(if ($expectOk) { 'VERIFIED' } else { 'NOT VERIFIED' })" "exit $code"
}

try {
    Log "Scenario $Scenario on $([Environment]::OSVersion.VersionString) as $env:USERNAME"
    switch ($Scenario) {
        'S1' {
            # ---- v1.7.0 (with desktop icon) -> manual verified bridge -> automatic updates through the bridge
            Invoke-Setup $released170 @('/TASKS=desktopicon') 'install released v1.7.0'
            Test-Installation '1.7.0' -label 'v1.7.0' -Desktop
            Start-Process (Join-Path $DefaultRoot 'CadenceStudio.exe'); Wait-AppWindow | Out-Null; Stop-Cadence
            Write-Sentinels

            # Manual migration: the user verifies the bridge Setup, then runs it.
            $tampered = Join-Path $env:TEMP 'tampered\CadenceStudio-1.8.1-win-x64-Setup.exe'
            New-Item -ItemType Directory -Force (Split-Path $tampered) | Out-Null
            $bytes = [IO.File]::ReadAllBytes($bridgeQual); $bytes[$bytes.Length - 2048] = $bytes[$bytes.Length - 2048] -bxor 1
            [IO.File]::WriteAllBytes($tampered, $bytes); Copy-Item "$bridgeQual.sig" "$tampered.sig"
            Invoke-Verify $tampered 'tampered bridge' $false
            Invoke-Verify $bridgeQual 'bridge' $true
            Invoke-Setup $bridgeQual @() 'manual bridge v1.7.0 -> v1.8.1'
            Test-Installation '1.8.1' -label 'bridge from v1.7.0' -Desktop
            Test-Sentinels 'bridge from v1.7.0'

            # Signed manifest, tampered installer bytes: offered, then refused before Setup runs; nothing changes.
            Stop-Cadence
            $snap = Get-TreeSnapshot $DefaultRoot
            Set-Feed 'seq201-1.8.2-tampered'
            $exe = Join-Path $DefaultRoot 'CadenceStudio.exe'
            Start-Process $exe | Out-Null
            $w = Open-Updates
            $status = Invoke-UpdateCheck $w 'tampered installer'
            Check ($status -like '*is available*') 'tampered installer: signed manifest is offered' $status
            Invoke-UpdateInstall $w
            $deadline = (Get-Date).AddSeconds(60)
            do { Start-Sleep 1; $status = Get-StatusText $w } while ((Get-Date) -lt $deadline -and $status -notlike 'Update rejected*')
            Check ($status -like 'Update rejected*') 'tampered installer refused before Setup' $status
            $tt = Get-LatestTransaction
            Check ($null -eq $tt -or $tt.State -notin 'InstallerStarting', 'InstallerRunning', 'InstallerExited', 'BackupReady', 'Preflighted') 'tampered installer never reached the coordinator' $(if ($tt) { $tt.State })
            Stop-Cadence
            Check ((Get-TreeSnapshot $DefaultRoot).Hash -eq $snap.Hash) 'tampered installer changed nothing'

            # Automatic update 1.8.1 -> 1.8.2 through the bridge
            $t = Invoke-AutomaticUpdate 'seq202-1.8.2' 'auto 1.8.1->1.8.2' $TerminalStates
            Check ($t -and $t.State -eq 'Committed') 'auto 1.8.1->1.8.2 committed' $(if ($t) { $t.State })
            Test-Installation '1.8.2' -label 'after auto 1.8.2' -Desktop
            Test-Sentinels 'after auto 1.8.2'
            Test-RunningVersion '1.8.2' 'auto 1.8.2'

            # Authenticated but unhealthy 1.8.3: real Inno install, failed health, rollback to exact 1.8.2 state.
            Stop-Cadence
            $snap = Get-TreeSnapshot $DefaultRoot
            $t = Invoke-AutomaticUpdate 'seq203-1.8.3-unhealthy' 'unhealthy 1.8.3' $TerminalStates
            Check ($t -and $t.State -eq 'RolledBack') 'unhealthy 1.8.3 rolled back' $(if ($t) { $t.State })
            Test-RunningVersion '1.8.2' 'after rollback'
            Stop-Cadence
            $after = Get-TreeSnapshot $DefaultRoot
            Check ($after.Hash -eq $snap.Hash) 'rollback restored the exact prior files and registration' "$($snap.Files) files"
            Test-Installation '1.8.2' -label 'after rollback' -Desktop
            Test-Sentinels 'after rollback'

            # Replay of an older signed manifest after a newer one was observed.
            Set-Feed 'seq202-1.8.2'
            Start-Process $exe | Out-Null
            $w = Open-Updates
            $status = Invoke-UpdateCheck $w 'replayed seq202'
            Check ($status -like '*rejected*' -or $status -like '*replay*' -or $status -like '*older*') 'replayed older manifest sequence rejected' $status
            Stop-Cadence

            # Uninstall keeps user data; reinstall works; updates continue after reinstall.
            Invoke-Uninstall $DefaultRoot 'S1'
            Test-Sentinels 'after uninstall' -ProfileOnly
            Check (Test-Path (Join-Path $DefaultRoot 'qualification-foreign-file.txt')) 'uninstall left the foreign file it does not own'
            Invoke-Setup $bridgeQual @() 'reinstall v1.8.1'
            Test-Installation '1.8.1' -label 'reinstall'
            $t = Invoke-AutomaticUpdate 'seq204-1.8.2' 'reinstall auto 1.8.2' $TerminalStates
            Check ($t -and $t.State -eq 'Committed') 'reinstall auto update committed' $(if ($t) { $t.State })
            Test-Installation '1.8.2' -label 'reinstall auto 1.8.2'
            Stop-Cadence
            Invoke-Uninstall $DefaultRoot 'S1 final'
        }
        'S2' {
            # ---- production candidate bridge from both released versions (no feed is reachable here)
            Invoke-Setup $released180 @('/TASKS=desktopicon') 'install released v1.8.0'
            Test-Installation '1.8.0' -label 'v1.8.0' -Desktop
            Start-Process (Join-Path $DefaultRoot 'CadenceStudio.exe'); Wait-AppWindow | Out-Null; Stop-Cadence
            Write-Sentinels
            Invoke-Setup $bridgeProd @() 'production bridge v1.8.0 -> v1.8.1'
            Test-Installation '1.8.1' -label 'prod bridge from v1.8.0' -Desktop
            Test-Sentinels 'prod bridge from v1.8.0'
            Start-Process (Join-Path $DefaultRoot 'CadenceStudio.exe') | Out-Null
            $w = Open-Updates
            $status = Invoke-UpdateCheck $w 'production offline check'
            Check ($status -like 'Update check could not reach*') 'production build uses the HTTPS feed and fails closed offline' $status
            Stop-Cadence
            Invoke-Uninstall $DefaultRoot 'S2 v1.8.0 path'
            Test-Sentinels 'S2 after uninstall' -ProfileOnly

            # Chained 1.7.0 -> 1.8.0 -> production 1.8.1
            Invoke-Setup $released170 @() 'install released v1.7.0'
            Invoke-Setup $released180 @() 'released v1.7.0 -> v1.8.0'
            Test-Installation '1.8.0' -label 'chain v1.8.0'
            Write-Sentinels
            Invoke-Setup $bridgeProd @() 'production bridge chained -> v1.8.1'
            Test-Installation '1.8.1' -label 'prod bridge chained'
            Test-Sentinels 'prod bridge chained'
            Invoke-Uninstall $DefaultRoot 'S2 chained'
        }
        'S3' {
            # ---- custom directory, portable-copy refusal, locked file, interruption, recovery
            $root = 'C:\Apps\Cadence Studio'
            Invoke-Setup $bridgeQual @("/DIR=$root") 'fresh qualification v1.8.1 in custom dir'
            Test-Installation '1.8.1' -root $root -label 'custom dir'
            Write-Sentinels $root

            # A portable copy is not the registered installation: refused, nothing changes.
            $portable = 'C:\Portable\Cadence Studio'
            Copy-Item -Recurse $root $portable
            $snap = Get-TreeSnapshot $root
            Set-Feed 'seq202-1.8.2'
            Start-Process (Join-Path $portable 'CadenceStudio.exe') | Out-Null
            $w = Open-Updates
            $status = Invoke-UpdateCheck $w 'portable'
            if ($status -like '*is available*') {
                Invoke-UpdateInstall $w; Start-Sleep 8
                $status = Get-StatusText $w
            }
            Check ($status -like 'Update rejected*') 'portable copy cannot drive an installer update' $status
            Stop-Cadence
            Check ((Get-TreeSnapshot $root).Hash -eq $snap.Hash) 'portable attempt changed nothing in the registered install'

            # Locked file during Setup: Setup fails or aborts; the coordinator restores the exact prior state.
            $locked = [IO.File]::Open((Join-Path $root 'CadenceStudio.dll'), 'Open', 'Read', 'Read')
            try {
                $t = Invoke-AutomaticUpdate 'seq202-1.8.2' 'locked file' $TerminalStates
            } finally { $locked.Dispose() }
            Check ($t -and $t.State -in 'RolledBack', 'RebootPending') 'locked-file update did not commit a partial install' $(if ($t) { $t.State })
            Stop-Cadence
            if ($t -and $t.State -eq 'RolledBack') {
                Check ((Get-TreeSnapshot $root).Hash -eq $snap.Hash) 'locked-file rollback restored the exact prior state'
                Test-Installation '1.8.1' -root $root -label 'after locked-file rollback'
            }

            # Interrupted installation: kill the coordinator and Setup while Setup is running, then start the app.
            Set-Feed 'seq205-1.8.2'
            $before = Get-LatestTransaction
            Start-Process (Join-Path $root 'CadenceStudio.exe') | Out-Null
            $w = Open-Updates
            $status = Invoke-UpdateCheck $w 'interrupt'
            Check ($status -like '*is available*') 'interrupt update offered' $status
            Invoke-UpdateInstall $w
            $t = Wait-TransactionState @('InstallerRunning') $(if ($before) { $before.Id }) 600
            Start-Sleep -Milliseconds 2500
            $updater = @(Get-Process -Name CadenceStudio.Updater -ErrorAction SilentlyContinue)
            foreach ($u in $updater) { & taskkill.exe /F /T /PID $u.Id | Out-Null }
            Get-Process | Where-Object { $_.Name -like 'CadenceStudio-*-Setup*' -or ($_.Path -and $_.Path -like "$env:TEMP\is-*") } | ForEach-Object { try { $_.Kill() } catch {} }
            Start-Sleep 3
            $mid = Get-LatestTransaction
            Check ($mid.State -eq 'InstallerRunning') 'interruption left a journal in InstallerRunning' $mid.State
            Save-Transaction $mid 'interrupted-raw'
            Start-Process (Join-Path $root 'CadenceStudio.exe') | Out-Null   # next launch reconciles
            $t = Wait-TransactionState $TerminalStates '' 900
            Wait-NoCadenceUpdater
            Save-Transaction $t 'interrupted-recovered'
            Check ($t.State -in 'Committed', 'RolledBack') 'next launch recovered the interrupted update' $t.State
            Stop-Cadence
            $v = if ($t.State -eq 'Committed') { '1.8.2' } else { '1.8.1' }
            Test-Installation $v -root $root -label "after recovery ($($t.State))"
            if ($t.State -eq 'RolledBack') { Check ((Get-TreeSnapshot $root).Hash -eq $snap.Hash) 'interrupted rollback restored the exact prior state' }
            Test-Sentinels 'after recovery' $root

            # Subsequent update completes normally after recovery.
            if ($v -eq '1.8.1') {
                $t = Invoke-AutomaticUpdate 'seq206-1.8.2' 'post-recovery update' $TerminalStates
                Check ($t -and $t.State -eq 'Committed') 'post-recovery update committed' $(if ($t) { $t.State })
            }
            Test-Installation '1.8.2' -root $root -label 'final custom dir'
            Check (-not (Get-ChildItem -Recurse -Force -Filter 'installer-update-blocked.json' $ProfileRoot -ErrorAction SilentlyContinue)) 'no update block remains'
            Invoke-Uninstall $root 'S3'
            Test-Sentinels 'S3 after uninstall' -ProfileOnly
        }
    }
} catch {
    Check $false "scenario $Scenario aborted" ($_ | Out-String).Trim()
    Save-UiDump 'abort'
} finally {
    Stop-Cadence
    Get-ChildItem -Recurse -Force $ProfileRoot -Include *.log -ErrorAction SilentlyContinue | Copy-Item -Destination (New-Item -ItemType Directory -Force (Join-Path $Out 'profile-logs')).FullName -ErrorAction SilentlyContinue
    Save-Results $Scenario
    Stop-Transcript | Out-Null
    Set-Content -LiteralPath (Join-Path $Out 'done.txt') -Value 'done'
}
