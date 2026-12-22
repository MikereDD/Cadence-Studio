# Shared guest helpers for the v1.8.1 updater-bridge Windows Sandbox qualification.
# Runs inside a disposable Windows Sandbox (Windows PowerShell 5.1). Never run on a real machine:
# it installs, updates, kills and uninstalls Cadence Studio for the current user.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'Guest qualification scripts run only inside Windows Sandbox.' }

$Out = 'C:\Out'; $Qual = 'C:\Qual'; $Inputs = 'C:\Inputs'
$LogFile = Join-Path $Out 'guest.log'
$script:Results = New-Object System.Collections.ArrayList
$script:Step = 0
$InnoKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{B63B1A23-41A9-4C5E-A4C7-AD4C82CB34E8}_is1'
$DefaultRoot = Join-Path $env:LOCALAPPDATA 'Programs\Cadence Studio'
$ProfileRoot = Join-Path $env:LOCALAPPDATA 'CadenceStudio'
$UpdatesRoot = Join-Path $ProfileRoot 'updates'
$GroupShortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Cadence Studio\Cadence Studio.lnk'
$DesktopShortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Cadence Studio.lnk'
$TerminalStates = 'Committed', 'Failed', 'RolledBack', 'RollbackFailed', 'RebootPending'

function Log([string]$m) { $line = '[{0:HH:mm:ss}] {1}' -f (Get-Date), $m; Add-Content -LiteralPath $LogFile -Value $line; Write-Host $line }
function Check([bool]$cond, [string]$name, [string]$detail = '') {
    [void]$script:Results.Add([pscustomobject]@{ Check = $name; Pass = $cond; Detail = $detail })
    Log ('{0}: {1}{2}' -f $(if ($cond) { 'PASS' } else { 'FAIL' }), $name, $(if ($detail) { " ($detail)" } else { '' }))
}
function Save-Results([string]$scenario) {
    $failed = @($script:Results | Where-Object { -not $_.Pass }).Count
    [pscustomobject]@{ Scenario = $scenario; Passed = $script:Results.Count - $failed; Failed = $failed; Checks = $script:Results;
        Finished = (Get-Date).ToString('o'); OS = [Environment]::OSVersion.VersionString } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Out 'results.json') -Encoding UTF8
    Log "RESULT $scenario passed=$($script:Results.Count - $failed) failed=$failed"
}

# ---------------------------------------------------------------- installation state
function Get-Registration {
    if (-not (Test-Path $InnoKey)) { return $null }
    Get-ItemProperty -LiteralPath $InnoKey
}
function Get-TreeSnapshot([string]$root) {
    $root = $root.TrimEnd('\')
    $lines = Get-ChildItem -LiteralPath $root -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        $_.FullName.Substring($root.Length + 1) + '|' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
    $reg = Get-Registration
    $regText = if ($reg) { ($reg.PSObject.Properties | Where-Object { $_.Name -notlike 'PS*' } | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join "`n" } else { '<none>' }
    $all = ($lines -join "`n") + "`n--reg--`n" + $regText
    [pscustomobject]@{ Files = $lines.Count; Lines = @($lines) + @('--reg--') + @($regText -split "`n"); Hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($all))).Replace('-', '') }
}
# With -Transaction (a rollback after Setup was killed), the one permitted difference is a partly written
# Inno temporary file: nothing proves who wrote it, so it must be preserved, and updater.log must name it.
function Compare-Snapshot($before, $after, [string]$label, $Transaction) {
    $same = $before.Hash -eq $after.Hash
    $residue = @()
    if (-not $same -and $Transaction) {
        $journal = Get-Content -Raw -LiteralPath (Join-Path (Split-Path -Parent $Transaction.File) 'updater.log')
        $diff = @(Compare-Object $before.Lines $after.Lines)
        $residue = @($diff | Where-Object { $_.SideIndicator -eq '=>' -and $_.InputObject -match '(^|\\)(is-[A-Z0-9]+\.tmp)\|' -and $journal.Contains($Matches[2]) })
        $same = $diff.Count -gt 0 -and $residue.Count -eq $diff.Count
    }
    if (-not $same) {
        $name = $label -replace '[^A-Za-z0-9.-]', '_'
        Compare-Object $before.Lines $after.Lines | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" } |
            Set-Content (Join-Path $Out "snapshot-diff-$name.txt")
    }
    Check $same $label "$($before.Files) files$(if ($residue.Count) { "; preserved and reported: " + (($residue.InputObject) -join ', ') })"
}
function Get-Journal($t) { @(Get-Content -LiteralPath (Join-Path (Split-Path -Parent $t.File) 'updater.log')) }
function Test-RollbackOrder($t, [string]$label) {
    $states = @(Get-Journal $t | ForEach-Object { if ($_ -match ' -> \S+ (\w+):') { $Matches[1] } })
    $restored = [array]::IndexOf($states, 'RollbackHealthPending'); $done = [array]::IndexOf($states, 'RolledBack')
    Check ($restored -ge 0 -and $done -gt $restored) "$label recorded RolledBack only after restored health was confirmed" ($states -join ' > ')
}
function Get-Block { Get-ChildItem -Recurse -Force -Filter 'installer-update-blocked.json' $ProfileRoot -ErrorAction SilentlyContinue | Select-Object -First 1 }
$RetiredFile = 'Microsoft.Web.WebView2.Wpf.xml'
function Test-Installation([string]$version, [string]$root = $DefaultRoot, [string]$label, [switch]$Desktop) {
    $reg = Get-Registration
    Check ($null -ne $reg -and $reg.DisplayVersion -eq $version) "$label registration DisplayVersion $version" $(if ($reg) { $reg.DisplayVersion })
    if ($reg) {
        Check ($reg.InstallLocation.TrimEnd('\') -ieq $root.TrimEnd('\')) "$label InstallLocation is $root" $reg.InstallLocation
        Check ($reg.UninstallString -match 'unins\d{3}\.exe') "$label UninstallString points at Inno uninstaller" $reg.UninstallString
    }
    Check ((Test-Path (Join-Path $root 'unins000.exe')) -and (Test-Path (Join-Path $root 'unins000.dat'))) "$label Inno uninstaller present"
    $exe = Join-Path $root 'CadenceStudio.exe'
    $fv = if (Test-Path $exe) { (Get-Item $exe).VersionInfo.ProductVersion } else { '<missing>' }
    Check ($fv -like "$version*") "$label CadenceStudio.exe product version $version" $fv
    $receiptPath = Join-Path $root 'cadence-install-receipt.json'
    if (Test-Path $receiptPath) {
        $receipt = Get-Content -Raw $receiptPath | ConvertFrom-Json
        $bad = @(); $count = 0
        foreach ($p in $receipt.files.PSObject.Properties) {
            $count++
            $f = Join-Path $root ($p.Name.Replace('/', '\'))
            if (-not (Test-Path -LiteralPath $f) -or (Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash.ToLowerInvariant() -ne $p.Value) { $bad += $p.Name }
        }
        Check ($receipt.version -eq $version -and $bad.Count -eq 0) "$label install receipt $version verifies ($count files)" ($bad -join ',')
    } elseif ($version -in '1.7.0', '1.8.0') {
        Check $true "$label released $version has no install receipt (pre-protocol-4)"
    } else { Check $false "$label install receipt present" }
    Check (Test-Path $GroupShortcut) "$label Start-menu shortcut present"
    if ($Desktop) { Check (Test-Path $DesktopShortcut) "$label desktop shortcut present" }
}
function Write-Sentinels([string]$root = $DefaultRoot) {
    New-Item -ItemType Directory -Force $ProfileRoot | Out-Null
    Set-Content -LiteralPath (Join-Path $ProfileRoot 'qualification-user-data.txt') -Value 'user data must survive every update and uninstall'
    Set-Content -LiteralPath (Join-Path $root 'qualification-foreign-file.txt') -Value 'foreign file in the install directory'
}
function Test-Sentinels([string]$label, [string]$root = $DefaultRoot, [switch]$ProfileOnly) {
    Check ((Get-Content -Raw -LiteralPath (Join-Path $ProfileRoot 'qualification-user-data.txt') -ErrorAction SilentlyContinue) -like 'user data must survive*') "$label user profile data preserved"
    if (-not $ProfileOnly) { Check (Test-Path -LiteralPath (Join-Path $root 'qualification-foreign-file.txt')) "$label foreign install-dir file preserved" }
}

# ---------------------------------------------------------------- Setup / uninstall
function Invoke-Setup([string]$path, [string[]]$extra = @(), [string]$label) {
    $script:Step++
    $log = Join-Path $Out ("setup-{0:00}-{1}.log" -f $script:Step, ($label -replace '[^A-Za-z0-9.-]', '_'))
    $setupArgs = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', "/LOG=$log") + $extra
    Log "Setup: $path $($setupArgs -join ' ')"
    $p = Start-Process -FilePath $path -ArgumentList $setupArgs -PassThru -Wait
    Check ($p.ExitCode -eq 0) "$label Setup exit code 0" "$($p.ExitCode)"
}
function Invoke-Uninstall([string]$root = $DefaultRoot, [string]$label) {
    Stop-Cadence
    $p = Start-Process -FilePath (Join-Path $root 'unins000.exe') -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -PassThru -Wait
    $deadline = (Get-Date).AddMinutes(3)
    while ((Get-Date) -lt $deadline -and ((Test-Path $InnoKey) -or (Test-Path (Join-Path $root 'CadenceStudio.exe')) -or (Test-Path (Join-Path $root 'unins000.exe')))) { Start-Sleep -Milliseconds 500 }
    Start-Sleep 2
    Check (-not (Test-Path $InnoKey)) "$label uninstall removed registration" "exit $($p.ExitCode)"
    Check (-not (Test-Path (Join-Path $root 'CadenceStudio.exe')) -and -not (Test-Path (Join-Path $root 'updater\CadenceStudio.Updater.exe'))) "$label uninstall removed installed program files"
    Check (-not (Test-Path (Join-Path $root 'unins000.exe'))) "$label uninstall removed uninstaller"
    Check (-not (Test-Path $GroupShortcut) -and -not (Test-Path $DesktopShortcut)) "$label uninstall removed shortcuts"
}

# ---------------------------------------------------------------- application processes
function Get-CadenceProcesses { @(Get-Process -Name CadenceStudio, CadenceStudio.Updater -ErrorAction SilentlyContinue) }
function Stop-Cadence {
    foreach ($p in Get-CadenceProcesses) { try { $p.Kill(); $p.WaitForExit(10000) | Out-Null } catch {} }
}
function Wait-NoCadence([int]$seconds = 60) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline -and @(Get-CadenceProcesses).Count -gt 0) { Start-Sleep -Milliseconds 300 }
}

# ---------------------------------------------------------------- UI automation
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class GuestInput {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr process);
  public static void Click(int x, int y) { SetCursorPos(x, y); mouse_event(2,0,0,0,UIntPtr.Zero); mouse_event(4,0,0,0,UIntPtr.Zero); }
}
'@
[GuestInput]::SetProcessDPIAware() | Out-Null
$UIA = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]

function Wait-AppWindow([int]$seconds = 90) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        foreach ($p in @(Get-Process -Name CadenceStudio -ErrorAction SilentlyContinue)) {
            $p.Refresh()
            if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
                Start-Sleep 2
                [GuestInput]::ShowWindow($p.MainWindowHandle, 3) | Out-Null   # maximise for stable layout
                [GuestInput]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
                Start-Sleep 1
                return [pscustomobject]@{ Process = $p; Element = $UIA::FromHandle($p.MainWindowHandle) }
            }
        }
        Start-Sleep -Milliseconds 500
    }
    throw 'Cadence Studio main window did not appear.'
}
function Find-Element($root, [string]$automationId, [string]$name, [int]$seconds = 90) {
    # Full descendant walk filtered here: a UIA FindFirst property condition did not match WPF
    # x:Name automation IDs inside the sandbox, while a TrueCondition walk sees them.
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        $all = $root.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($e in $all) {
            $c = $e.Current
            if ($automationId -and $c.AutomationId -eq $automationId) { return $e }
            if (-not $automationId -and $c.Name -eq $name -and $c.ControlType -eq [System.Windows.Automation.ControlType]::Button) { return $e }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "UI element not found: $automationId$name"
}
function Click-Element($e) {
    $r = $e.Current.BoundingRectangle
    [GuestInput]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep -Milliseconds 600
}
function Open-Updates {
    # The first Settings render after an install can be slow in the sandbox, and a click can land before
    # the window accepts input: re-acquire the window, re-click Settings, and search again.
    $deadline = (Get-Date).AddMinutes(3)
    while ((Get-Date) -lt $deadline) {
        $w = Wait-AppWindow
        try {
            $nav = Find-Element $w.Element 'UpdatesNavigation' -seconds 3
        } catch {
            try { Click-Element (Find-Element $w.Element -name 'Settings' -seconds 10) } catch { Log "Settings not clickable yet: $_" }
            try { $nav = Find-Element (Wait-AppWindow).Element 'UpdatesNavigation' -seconds 15 } catch { $nav = $null }
        }
        if ($nav) {
            $nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep 1
            $w = Wait-AppWindow
            try { Find-Element $w.Element 'UpdateCheckButton' -seconds 30 | Out-Null; return $w } catch { Log "Updates page not shown yet: $_" }
        }
    }
    throw 'Could not open Settings > Updates.'
}
function Get-StatusText($w) { (Find-Element $w.Element 'UpdateStatusText').Current.Name }
function Invoke-UpdateCheck($w, [string]$label) {
    (Find-Element $w.Element 'UpdateCheckButton').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline = (Get-Date).AddSeconds(60)
    do { Start-Sleep -Milliseconds 500; $t = Get-StatusText $w } while ((Get-Date) -lt $deadline -and ($t -like 'Checking*' -or $t -eq 'Not checked yet.'))
    Log "$label status: $t"
    $t
}
function Invoke-UpdateInstall($w) {
    $b = Find-Element $w.Element 'InstallButton'
    if (-not $b.Current.IsEnabled) { throw 'Install button is not enabled.' }
    $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Save-Screenshot($element, [string]$name) {
    try {
        Add-Type -AssemblyName System.Drawing
        $r = $element.Current.BoundingRectangle
        $image = New-Object System.Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
        [System.Drawing.Graphics]::FromImage($image).CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $image.Size)
        $image.Save((Join-Path $Out "$name.png"))
    } catch { Log "Screenshot failed: $_" }
}
function Save-UiDump([string]$name) {
    try {
        $w = Wait-AppWindow 5
        $all = $w.Element.FindAll($Tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $all | ForEach-Object { "{0} | {1} | {2}" -f $_.Current.ControlType.ProgrammaticName, $_.Current.AutomationId, $_.Current.Name } |
            Set-Content (Join-Path $Out "ui-$name.txt")
    } catch { Log "UI dump failed: $_" }
}

# ---------------------------------------------------------------- feed and transactions
function Set-Feed([string]$feedName) {
    if (Test-Path 'C:\CadenceFeed') { Remove-Item -Recurse -Force 'C:\CadenceFeed' }
    Copy-Item -Recurse (Join-Path $Qual "feeds\$feedName") 'C:\CadenceFeed'
    Log "Feed: $feedName"
}
function Get-LatestTransaction {
    if (-not (Test-Path $UpdatesRoot)) { return $null }
    # By directory: the journal itself is a new file after every write.
    $f = Get-ChildItem -LiteralPath $UpdatesRoot -Directory | Sort-Object CreationTimeUtc | ForEach-Object { Join-Path $_.FullName 'transaction.json' } |
        Where-Object { Test-Path $_ } | Select-Object -Last 1
    if (-not $f) { return $null }
    $json = $null
    for ($i = 0; $i -lt 10 -and -not $json; $i++) { try { $json = Get-Content -Raw -LiteralPath $f | ConvertFrom-Json } catch { Start-Sleep -Milliseconds 200 } }
    [pscustomobject]@{ File = $f; Id = (Split-Path -Leaf (Split-Path -Parent $f)); State = $json.state; Json = $json }
}
function Wait-TransactionState([string[]]$states, [string]$afterId, [int]$seconds = 1200) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        $t = Get-LatestTransaction
        if ($t -and $t.Id -ne $afterId -and $t.State -in $states) { return $t }
        Start-Sleep -Milliseconds 250
    }
    $t = Get-LatestTransaction
    throw "Transaction did not reach $($states -join '/'): last $($t.Id) $($t.State)"
}
function Save-Transaction($t, [string]$name) {
    $dest = Join-Path $Out ("tx-" + ($name -replace "[^A-Za-z0-9.-]", "_"))
    New-Item -ItemType Directory -Force $dest | Out-Null
    $dir = Split-Path -Parent $t.File
    foreach ($f in 'transaction.json', 'updater.log', 'setup.log', 'health.json') { if (Test-Path (Join-Path $dir $f)) { Copy-Item (Join-Path $dir $f) $dest } }
    Get-ChildItem -Recurse -Force -Filter 'installer-update-blocked.json' $ProfileRoot -ErrorAction SilentlyContinue | Copy-Item -Destination $dest
}
# Full automatic update through the UI: check, install, wait for the coordinator's terminal state.
function Invoke-AutomaticUpdate([string]$feed, [string]$label, [string[]]$expectStates, [string]$expectStatusLike = '*available*') {
    Set-Feed $feed
    Stop-Cadence
    $before = Get-LatestTransaction
    $exe = Join-Path (Get-Registration).InstallLocation 'CadenceStudio.exe'
    Start-Process $exe | Out-Null
    $w = Open-Updates
    $status = Invoke-UpdateCheck $w $label
    Check ($status -like $expectStatusLike) "$label update check offers the update" $status
    if ($status -notlike $expectStatusLike) { Save-UiDump $label; return $null }
    Invoke-UpdateInstall $w
    $t = Wait-TransactionState $expectStates $(if ($before) { $before.Id })
    Wait-NoCadenceUpdater
    Save-Transaction $t $label
    Check ($t.State -in $expectStates) "$label coordinator outcome $($expectStates -join '/')" $t.State
    $t
}
function Wait-NoCadenceUpdater([int]$seconds = 120) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline -and @(Get-Process -Name CadenceStudio.Updater -ErrorAction SilentlyContinue).Count -gt 0) { Start-Sleep -Milliseconds 300 }
}
function Test-RunningVersion([string]$version, [string]$label) {
    Start-Sleep 3
    $p = @(Get-Process -Name CadenceStudio -ErrorAction SilentlyContinue)
    $v = if ($p.Count -eq 1) { $p[0].MainModule.FileVersionInfo.ProductVersion } else { "$($p.Count) processes" }
    Check ($v -like "$version*") "$label running application is $version after the update" $v
}
