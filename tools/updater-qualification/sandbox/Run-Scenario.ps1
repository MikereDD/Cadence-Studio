param([Parameter(Mandatory)][ValidateSet('S1', 'S2', 'S3', 'S4', 'S5')][string]$Scenario)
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

# Starts an automatic update of $exe and returns once Setup is running.
function Start-Interrupted([string]$feed, [string]$label) {
    Stop-Cadence
    Set-Feed $feed
    $before = Get-LatestTransaction
    Start-Process $exe | Out-Null
    $w = Open-Updates
    $status = Invoke-UpdateCheck $w $label
    Check ($status -like '*is available*') "$label update offered" $status
    Invoke-UpdateInstall $w
    Wait-TransactionState @('InstallerRunning') $(if ($before) { $before.Id }) 600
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
            Compare-Snapshot $snap (Get-TreeSnapshot $DefaultRoot) 'tampered installer changed nothing'

            # Automatic update 1.8.1 -> 1.8.2 through the bridge. 1.8.2 retires one file 1.8.1 installed.
            Check (Test-Path (Join-Path $DefaultRoot $RetiredFile)) 'file to be retired is installed by 1.8.1' $RetiredFile
            Set-Content -LiteralPath (Join-Path $DefaultRoot 'user-plugin.dll') -Value 'undeclared foreign library'
            $t = Invoke-AutomaticUpdate 'seq202-1.8.2' 'auto 1.8.1->1.8.2' $TerminalStates
            Check ($t -and $t.State -eq 'Committed') 'auto 1.8.1->1.8.2 committed' $(if ($t) { $t.State })
            Test-Installation '1.8.2' -label 'after auto 1.8.2' -Desktop
            Test-Sentinels 'after auto 1.8.2'
            Check (-not (Test-Path (Join-Path $DefaultRoot $RetiredFile))) 'declared, owned, unmodified obsolete file retired' $RetiredFile
            Check (Test-Path (Join-Path $DefaultRoot 'user-plugin.dll')) 'undeclared library left alone'
            Test-RunningVersion '1.8.2' 'auto 1.8.2'

            # Authenticated but unhealthy 1.8.3: real Inno install, failed health, rollback to exact 1.8.2 state.
            Stop-Cadence
            $snap = Get-TreeSnapshot $DefaultRoot
            $t = Invoke-AutomaticUpdate 'seq203-1.8.3-unhealthy' 'unhealthy 1.8.3' $TerminalStates
            Check ($t -and $t.State -eq 'RolledBack') 'unhealthy 1.8.3 rolled back' $(if ($t) { $t.State })
            if ($t -and $t.State -eq 'RolledBack') { Test-RollbackOrder $t 'unhealthy 1.8.3' }
            Test-RunningVersion '1.8.2' 'after rollback'
            Stop-Cadence
            $after = Get-TreeSnapshot $DefaultRoot
            Compare-Snapshot $snap $after 'rollback restored the exact prior files and registration'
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
            Invoke-Setup $bridgeQual @(('/DIR="{0}"' -f $root)) 'fresh qualification v1.8.1 in custom dir'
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
            Compare-Snapshot $snap (Get-TreeSnapshot $root) 'portable attempt changed nothing in the registered install'

            # A junction inside the installation: refused before Setup, its target untouched.
            $external = 'C:\External'; New-Item -ItemType Directory -Force $external | Out-Null
            Set-Content (Join-Path $external 'is-EXTRN12345.tmp') 'external'
            & cmd.exe /c mklink /J "$root\linked" $external | Out-Null
            $t = Invoke-AutomaticUpdate 'seq202-1.8.2' 'junction' $TerminalStates
            Check ($t -and $t.State -eq 'Failed') 'installation containing a junction refused unchanged' $(if ($t) { "$($t.State): $($t.Json.reason)" })
            Check ((Get-Content (Join-Path $external 'is-EXTRN12345.tmp')) -eq 'external') 'junction target untouched'
            Stop-Cadence
            [IO.Directory]::Delete("$root\linked")
            Compare-Snapshot $snap (Get-TreeSnapshot $root) 'junction attempt changed nothing in the installation'

            # Locked file during Setup: Setup fails or aborts; the coordinator restores the exact prior state.
            $locked = [IO.File]::Open((Join-Path $root 'CadenceStudio.dll'), 'Open', 'Read', 'Read')
            try {
                $t = Invoke-AutomaticUpdate 'seq202-1.8.2' 'locked file' $TerminalStates
            } finally { $locked.Dispose() }
            Check ($t -and $t.State -in 'RolledBack', 'RebootPending') 'locked-file update did not commit a partial install' $(if ($t) { $t.State })
            Stop-Cadence
            if ($t -and $t.State -eq 'RolledBack') {
                Test-RollbackOrder $t 'locked file'
                Compare-Snapshot $snap (Get-TreeSnapshot $root) 'locked-file rollback restored the exact prior state' $t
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
            if ($t.State -eq 'RolledBack') {
                Test-RollbackOrder $t 'interrupted'
                Compare-Snapshot $snap (Get-TreeSnapshot $root) 'interrupted rollback restored the exact prior state' $t
            }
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
        'S4' {
            # ---- orphaned Setup worker; failed rollback, block and manual repair; small volume
            $root = $DefaultRoot
            Invoke-Setup $bridgeQual @() 'fresh qualification v1.8.1'
            Test-Installation '1.8.1' -label 'S4 start'
            Write-Sentinels
            $exe = Join-Path $root 'CadenceStudio.exe'

            function Get-SetupWorker { @(Get-Process | Where-Object { $_.Name -like 'CadenceStudio-*-Setup.tmp' }) }

            # The coordinator and Setup's stub die; the stub's worker keeps installing. Recovery must wait for it.
            $t = Start-Interrupted 'seq202-1.8.2' 'orphan worker'
            $deadline = (Get-Date).AddSeconds(60)
            while (-not ($worker = Get-SetupWorker | Select-Object -First 1) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
            Get-Process -Name CadenceStudio.Updater -ErrorAction SilentlyContinue | ForEach-Object { $_.Kill() }
            Get-Process | Where-Object { $_.Name -like 'CadenceStudio-*-Setup' } | ForEach-Object { $_.Kill() }
            Check ($worker -and -not $worker.HasExited) 'Setup worker outlived its stub and the coordinator' $(if ($worker) { "PID $($worker.Id)" })
            $null = $worker.Handle
            Start-Process $exe | Out-Null
            $worker.WaitForExit(600000) | Out-Null
            $workerExit = $worker.ExitTime.ToUniversalTime()
            Log "Setup worker exited $($workerExit.ToString('o')) with $($worker.ExitCode)"
            # If the bounded wait deferred, the next start continues.
            for ($i = 0; $i -lt 4; $i++) {
                try { $t = Wait-TransactionState $TerminalStates '' 180; break } catch { Log "$_"; Stop-Cadence; Start-Process $exe | Out-Null }
            }
            Wait-NoCadenceUpdater
            Save-Transaction $t 'orphan-worker'
            Check ($t.State -in 'Committed', 'RolledBack') 'orphaned worker: reconciled after the worker ended' $t.State
            $early = @(Get-Journal $t | Where-Object { $_ -match ' (RollingBack|InstalledVerified|HealthPending|RollbackHealthPending|RolledBack|Committed):' } |
                Where-Object { ([DateTimeOffset]::Parse(($_ -split ' ')[0])).UtcDateTime -lt $workerExit })
            Check ($early.Count -eq 0) 'orphaned worker: nothing was restored or judged while the worker was alive' ($early -join ' | ')
            Stop-Cadence
            Test-Installation $(if ($t.State -eq 'Committed') { '1.8.2' } else { '1.8.1' }) -label "orphaned worker ($($t.State))"
            Test-Sentinels 'orphaned worker'
            Check ($null -eq (Get-Block)) 'orphaned worker: updates not blocked'

            # Back to 1.8.1, then an interruption whose backup is damaged: rollback must fail closed and block.
            Invoke-Uninstall $root 'S4 reset'
            Invoke-Setup $bridgeQual @() 'S4 reinstall v1.8.1'
            Write-Sentinels
            $t = Start-Interrupted 'seq204-1.8.2' 'damaged backup'
            Start-Sleep -Milliseconds 2500
            Get-Process -Name CadenceStudio.Updater -ErrorAction SilentlyContinue | ForEach-Object { & taskkill.exe /F /T /PID $_.Id | Out-Null }
            Get-Process | Where-Object { $_.Name -like 'CadenceStudio-*-Setup*' } | ForEach-Object { try { $_.Kill() } catch {} }
            Start-Sleep 2
            $damaged = Join-Path (Split-Path -Parent $t.File) 'backup\files\CadenceStudio.Core.dll'
            Check (Test-Path $damaged) 'damaged backup: snapshot holds the prior files'
            Set-Content -LiteralPath $damaged -Value 'damaged'
            $runner = Join-Path (Split-Path -Parent $t.File) 'runner\CadenceStudio.Updater.exe'
            $p = Start-Process $runner -ArgumentList '--recover', '--transaction', "`"$($t.File)`"" -PassThru -Wait
            $t = Get-LatestTransaction
            Save-Transaction $t 'damaged-backup'
            $block = Get-Block
            if ($t.State -eq 'Committed') { Check $false 'damaged backup: Setup had already finished, scenario did not exercise a rollback' }
            Check ($t.State -eq 'RollbackFailed' -and $block) 'damaged backup: rollback failed and automatic updates are blocked' "$($t.State), exit $($p.ExitCode): $($t.Json.reason)"
            Stop-Cadence
            Test-Sentinels 'damaged backup'

            # Manual repair, then the repaired application: the only evidence that clears this block.
            Start-Process $exe -ErrorAction SilentlyContinue | Out-Null; Start-Sleep 8; Stop-Cadence
            Check ($null -ne (Get-Block)) 'block survives starting the damaged installation'
            Invoke-Setup $bridgeQual @() 'manual repair with v1.8.1 Setup'
            Test-Installation '1.8.1' -label 'manual repair'
            Test-Sentinels 'manual repair'
            Check ($null -ne (Get-Block)) 'block stays until the repaired application has started'
            $t = Invoke-AutomaticUpdate 'seq205-1.8.2' 'after repair' $TerminalStates
            Check ($t -and $t.State -eq 'Committed') 'automatic updates work again after the repair' $(if ($t) { $t.State })
            Check ($null -eq (Get-Block)) 'block cleared by the repair'
            Test-Installation '1.8.2' -label 'after repair'
            Stop-Cadence
            Invoke-Uninstall $root 'S4'

            # A real volume that cannot hold the backup and the new files together: refused before Setup.
            $disk = 'C:\small.vhdx'; $script = Join-Path $env:TEMP 'small.txt'
            Set-Content $script "create vdisk file=$disk maximum=900 type=expandable`nselect vdisk file=$disk`nattach vdisk`ncreate partition primary`nformat fs=ntfs quick`nassign letter=V"
            Log ((& diskpart.exe /s $script | Out-String).Trim())
            if (-not (Test-Path 'V:\')) { Log 'NOT RUN: this sandbox cannot attach a virtual disk; small-volume checks skipped' }
            else {
                $small = 'V:\Cadence Studio'
                Invoke-Setup $bridgeQual @(('/DIR="{0}"' -f $small)) 'v1.8.1 on a small volume'
                $free = (Get-PSDrive V).Free
                if ($free -gt 200MB) { & fsutil.exe file createnew 'V:\filler.bin' ($free - 200MB) | Out-Null }
                Log "V: free $((Get-PSDrive V).Free) of 900 MB"
                $snap = Get-TreeSnapshot $small
                $t = Invoke-AutomaticUpdate 'seq206-1.8.2' 'small volume' $TerminalStates
                Check ($t -and $t.State -eq 'Failed' -and $t.Json.reason -like '*free space*') 'small volume: refused before Setup for lack of space' $(if ($t) { "$($t.State): $($t.Json.reason)" })
                Stop-Cadence
                Compare-Snapshot $snap (Get-TreeSnapshot $small) 'small volume: installation unchanged'

                # Space disappears while Setup runs. Never a silent partial install: either restored, or failed and blocked.
                Remove-Item 'V:\filler.bin' -ErrorAction SilentlyContinue
                $exe = Join-Path $small 'CadenceStudio.exe'
                $t = Start-Interrupted 'seq206-1.8.2' 'disk full'
                & fsutil.exe file createnew 'V:\filler.bin' ((Get-PSDrive V).Free - 1MB) | Out-Null
                Log "V: free $((Get-PSDrive V).Free) during Setup"
                $t = Wait-TransactionState $TerminalStates '' 900
                Wait-NoCadenceUpdater
                Save-Transaction $t 'disk-full'
                Remove-Item 'V:\filler.bin' -ErrorAction SilentlyContinue
                Stop-Cadence
                Log "disk full outcome: $($t.State): $($t.Json.reason)"
                if ($t.State -eq 'RolledBack') { Compare-Snapshot $snap (Get-TreeSnapshot $small) 'disk full: prior state restored' $t }
                elseif ($t.State -eq 'Committed') { Test-Installation '1.8.2' -root $small -label 'disk full (Setup had finished writing)' }
                else { Check ($t.State -eq 'RollbackFailed' -and (Get-Block)) 'disk full: failure reported and updates blocked' $t.State }
            }
        }
        'S5' {
            # ---- waiting for a Windows restart: the themed notice; a restored version that hangs
            $root = $DefaultRoot
            $exe = Join-Path $root 'CadenceStudio.exe'
            Invoke-Setup $bridgeQual @() 'fresh qualification v1.8.1'
            Test-Installation '1.8.1' -label 'S5 start'
            Write-Sentinels

            # Windows is told, while Setup runs, that a file of the installation is replaced at the next restart.
            $t = Start-Interrupted 'seq202-1.8.2' 'restart pending'
            Start-Sleep 3
            $sessionManager = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
            $pending = @((Get-ItemProperty $sessionManager).PSObject.Properties | Where-Object Name -eq 'PendingFileRenameOperations' | ForEach-Object { $_.Value })
            Set-ItemProperty $sessionManager PendingFileRenameOperations ([string[]]($pending + "\??\$root\pending-file.dll" + '')) -Type MultiString
            $t = Wait-TransactionState $TerminalStates '' 600
            Wait-NoCadenceUpdater
            Save-Transaction $t 'restart-pending'
            Check ($t.State -eq 'RebootPending' -and (Get-Block)) 'pending operations stop the update until a restart' $t.State
            Stop-Cadence
            $blockText = Get-Content -Raw (Get-Block).FullName
            $journalText = Get-Content -Raw $t.File
            foreach ($dismiss in 'OkButton', 'CloseButton', 'after the operations are gone') {
                # Without a restart, the disappearance of the pending operations proves nothing.
                if ($dismiss -like 'after*') { Set-ItemProperty $sessionManager PendingFileRenameOperations ([string[]]$pending) -Type MultiString }
                $p = Start-Process $exe -PassThru
                $dialog = $null; $deadline = (Get-Date).AddSeconds(90)
                while (-not $dialog -and (Get-Date) -lt $deadline) {
                    Start-Sleep -Milliseconds 500; $p.Refresh()
                    if ($p.HasExited) { break }
                    if ($p.MainWindowHandle -ne [IntPtr]::Zero) { $dialog = $UIA::FromHandle($p.MainWindowHandle) }
                }
                Check ($null -ne $dialog) "restart notice shown ($dismiss)"
                if (-not $dialog) { continue }
                $message = (Find-Element $dialog 'MessageText' -seconds 15).Current.Name
                Check ($message -eq 'Restart Windows to finish the Cadence Studio update.' -and $dialog.Current.ClassName -ne '#32770') "restart notice is Cadence's own window with the warning ($dismiss)" "$($dialog.Current.ClassName): $message"
                Save-Screenshot $dialog "restart-notice-$($dismiss -replace ' ', '-')"
                $button = Find-Element $dialog $(if ($dismiss -like 'after*') { 'OkButton' } else { $dismiss }) -seconds 15
                $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Check ($p.WaitForExit(20000)) "dismissing the notice ends the start ($dismiss)"
                Start-Sleep 2
                Check (@(Get-CadenceProcesses).Count -eq 0) "nothing else was started ($dismiss)"
                Check ((Get-Content -Raw (Get-Block).FullName) -eq $blockText -and (Get-Content -Raw $t.File) -eq $journalText) "block and journal unchanged ($dismiss)"
            }
            Log 'NOT RUN: completion after a real Windows restart (this sandbox does not survive one)'

            # Fresh start for the second half; only this sandbox's own update state is discarded.
            Invoke-Uninstall $root 'S5 reset'
            Remove-Item -Recurse -Force $UpdatesRoot
            Remove-Item -Force (Get-Block).FullName
            Invoke-Setup $bridgeQual @() 'S5 reinstall v1.8.1'
            Write-Sentinels
            $snap = Get-TreeSnapshot $root

            # 1.8.3 cannot start, so 1.8.1 is restored; its health launch is frozen before it can confirm.
            $t = Start-Interrupted 'seq203-1.8.3-unhealthy' 'hung restored version'
            $frozen = $null; $deadline = (Get-Date).AddMinutes(5)
            while (-not $frozen -and (Get-Date) -lt $deadline) {
                Start-Sleep -Milliseconds 30
                if ((Get-LatestTransaction).State -ne 'RollbackHealthPending') { continue }
                $frozen = Get-Process -Name CadenceStudio -ErrorAction SilentlyContinue | Select-Object -First 1
                if ($frozen) { $null = $frozen.Handle; [GuestInput]::NtSuspendProcess($frozen.Handle) | Out-Null; Log "froze restored version PID $($frozen.Id)" }
            }
            Check ($null -ne $frozen) 'restored version frozen during its health check'
            Wait-NoCadenceUpdater
            $t = Get-LatestTransaction
            Save-Transaction $t 'hung-restored'
            Check ($frozen.WaitForExit(5000)) 'hung restored version was stopped' "PID $($frozen.Id)"
            Check (@(Get-CadenceProcesses).Count -eq 0) 'no Cadence process is left holding files'
            $states = (Get-Journal $t | ForEach-Object { if ($_ -match ' -> \S+ (\w+):') { $Matches[1] } }) -join ' > '
            Check ($t.State -eq 'RollbackHealthPending' -and $states -notlike '*RolledBack*') 'stopping it is not recorded as a rollback' $states
            $block = Get-Block
            Check ($block -and (Get-Content -Raw $block.FullName | ConvertFrom-Json).kind -eq 'RollbackHealthUnconfirmed') 'automatic updates are blocked'
            Check (Test-Path (Join-Path (Split-Path -Parent $t.File) 'backup\snapshot.json')) 'backup retained'
            Compare-Snapshot $snap (Get-TreeSnapshot $root) 'prior files and registration are restored' $t

            # The next start makes the one recovery attempt, and this time the version starts.
            Start-Process $exe | Out-Null
            $t = Wait-TransactionState $TerminalStates '' 300
            Wait-NoCadenceUpdater
            Save-Transaction $t 'hung-restored-recovered'
            Check ($t.State -eq 'RolledBack') 'next start recovers with confirmed health' "$($t.State): $($t.Json.reason)"
            Check ($null -eq (Get-Block)) 'confirmed health releases the block'
            Test-RunningVersion '1.8.1' 'after recovery'
            Stop-Cadence
            Compare-Snapshot $snap (Get-TreeSnapshot $root) 'recovery left the exact prior state' $t
            Test-Sentinels 'after recovery'

            # An update that had started Setup loses its journal: blocked, nothing executed, repaired by Setup.
            $t = Start-Interrupted 'seq204-1.8.2' 'lost journal'
            Get-Process -Name CadenceStudio.Updater -ErrorAction SilentlyContinue | ForEach-Object { & taskkill.exe /F /T /PID $_.Id | Out-Null }
            Get-Process | Where-Object { $_.Name -like 'CadenceStudio-*-Setup*' } | ForEach-Object { try { $_.Kill() } catch {} }
            Start-Sleep 2
            Check ((Get-LatestTransaction).State -eq 'InstallerRunning') 'lost journal: interrupted while Setup was running'
            Save-Transaction $t 'lost-journal-before'
            Remove-Item -LiteralPath $t.File
            Start-Process $exe | Out-Null
            $deadline = (Get-Date).AddSeconds(60)
            while (-not (Get-Block) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
            $block = Get-Block
            Check ($block -and (Get-Content -Raw $block.FullName | ConvertFrom-Json).kind -eq 'RollbackFailed') 'lost journal: automatic updates are blocked'
            Check (@(Get-Process -Name CadenceStudio.Updater -ErrorAction SilentlyContinue).Count -eq 0) 'lost journal: no coordinator was started'
            Copy-Item (Join-Path (Split-Path -Parent $t.File) 'updater.log') (Join-Path $Out 'lost-journal-updater.log')
            Check ((Get-Content (Join-Path $Out 'lost-journal-updater.log') | Select-Object -Last 1) -like '*RollbackFailed: The journal is missing after InstallerRunning*') 'lost journal: recorded in the log'
            Stop-Cadence
            Invoke-Setup $bridgeQual @() 'lost journal repair with v1.8.1 Setup'
            Test-Installation '1.8.1' -label 'lost journal repair'
            Test-Sentinels 'lost journal repair'
            $t = Invoke-AutomaticUpdate 'seq205-1.8.2' 'update after recovery' $TerminalStates
            Check ($null -eq (Get-Block)) 'lost journal: block cleared by the repair and not set again'
            Check ($t -and $t.State -eq 'Committed') 'automatic updates work again' $(if ($t) { $t.State })
            Test-Installation '1.8.2' -label 'S5 final'
            Invoke-Uninstall $root 'S5'
            Test-Sentinels 'S5 after uninstall' -ProfileOnly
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
