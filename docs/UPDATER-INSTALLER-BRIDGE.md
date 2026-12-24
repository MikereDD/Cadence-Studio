# Cadence Studio v1.8.1 — Installer-Managed Updater Bridge

Status: **remediated candidate for owner and CD review; release authorization HOLD.** Not signed, not integrated, not published.

## Why

v1.7.0 and v1.8.0 update an Inno Setup installation by replacing its file tree from a ZIP. The ZIP's file list was treated as an ownership inventory, so files it did not contain — Inno's `unins000.exe` / `unins000.dat` and anything else in the directory — were deleted (U1). Refusing those transactions (the earlier containment prototype) stops the damage but delivers no updates. v1.8.1 replaces the mechanism.

## Design (protocol 4)

Shared standard: Typezer∅ *Windows Installer-Managed Update Profile* (`Typezero-Release-Standards`, branch `feat/installer-managed-updates`).

| Concern | Owner |
| --- | --- |
| Consent, discovery, status, startup-health confirmation | Application (`UpdatesView`, `InstallerUpdateService`) |
| Lock, verification, journal, snapshot, recovery, rollback | Out-of-tree coordinator (`CadenceStudio.Updater.exe --install-setup / --recover`, staged under `%LOCALAPPDATA%\CadenceStudio\updates\<id>\runner`) |
| Program files, uninstall registration, shortcuts, uninstaller | Inno Setup |

- **Update document.** `updates/stable/installer-manifest.json` + `.sig`, beside the legacy `release-manifest.json`, which v1.7.0/v1.8.0 keep reading. Same pinned key `cadence-release-2026-01`. Schema/protocol 4. Every field is bound to compiled expectations (`InstallerManifestValidator`): app and Inno AppId, per-user scope, exact Setup name `CadenceStudio-<v>-<arch>-Setup.exe`, GitHub release URL, size, SHA-256, detached signature identity and fingerprint. An Authenticode thumbprint is rejected until one is pinned. Unknown and duplicate properties are rejected.
- **Anti-replay.** One `manifestSequence` counter per channel, shared by both documents and by one local high-water store. The runner re-authenticates the staged document and requires the store to equal exactly this sequence and hash.
- **Install receipt.** `cadence-install-receipt.json` (every installed file → SHA-256) is generated at packaging time and compiled into Setup, so the Setup signature covers it. It drives target verification, runner staging and verification, rollback ownership and obsolete-file retirement. Paths are compared as Windows compares them; an inventory that names one Windows file twice, or a file as a directory, is rejected.
- **Classification.** Before anything changes: exactly one HKCU registration and no HKLM duplicate; `InstallLocation` and `Inno Setup: App Path` equal the running installation; `DisplayVersion` equals the running version; quoted `unins###.exe` + `.dat` inside the root; receipt present and verifying; install root does not overlap the profile.
- **Transaction.** Journal (`transaction.json`, format 3): Prepared → MaterialsVerified → Preflighted → BackupReady → InstallerStarting → InstallerRunning → InstallerExited → InstalledVerified → HealthPending → HealthConfirmed → Committed, or Failed / RollingBack → RollbackHealthPending → RolledBack / RollbackFailed / RebootPending. `RolledBack` is written only after the restored version confirmed its health; every earlier state is recovered on the next start. The snapshot (`backup\`) holds every installed file, the uninstall registration values, and shortcuts. An installation containing a junction or symbolic link is refused before Setup runs. Free space is required for backup and new files together when they share a volume.
- **Setup invocation.** Fixed arguments only: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /SP- /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS /LOG=<staging>\setup.log`; 15-minute bound. The installer is held open read-only (write/delete denied) from verification to exit. `CadenceStudio.iss` adds `AppMutex` and `SetupMutex`.
- **Health.** The existing transaction-scoped health handshake: the new version must confirm a loaded main window within the bound.
- **Setup activity.** Before verifying completion after Setup exits or writing during recovery/rollback, all of Setup must have ended: both Setup mutexes, Setup's stub and worker by name, the recorded process and all its descendants. As of v1.9.0 (N-02 remediation), `SetupActivityProbe` reads kernel process creation timestamps via `NtQuerySystemInformation(SystemProcessInformation)` in a single snapshot so long-running Protected Process Light (PPL) system processes (such as `csrss.exe` or `winlogon.exe`) whose dead parent PID was reused by Setup are distinguished without `OpenProcess`, while any unopenable process started at or after Setup or lacking a valid kernel creation timestamp still fails closed. Note that an already-installed v1.8.1 bridge retains its original probe when initiating a `v1.8.1 → v1.9.0` update, so even a successful Setup run by v1.8.1 can defer recovery and fail to reopen Cadence until Windows restarts if PID reuse collides with an unopenable system process. While any Setup process is active or cannot be established, the transaction is deferred and no recovery attempt is used up.
- **Rollback.** Stops the recorded health launch, removes only what the new Setup provably wrote (destinations in its log, or files whose bytes match the new receipt), never by name pattern and never through a reparse point, restores changed or missing files, registration, and shortcuts, verifies, relaunches the prior version under the health handshake. Files without proof of ownership, including any partly written `is-*.tmp` files of a killed Setup, are kept and listed in `updater.log`. Any failure → `RollbackFailed`, automatic updates blocked (`update-trust\installer-update-blocked.json`), evidence kept. One exception: if the restored version is still running but never confirms its health, only that identity-checked process is stopped, updates are blocked, and the journal stays `RollbackHealthPending`. The next application start makes the one bounded recovery attempt; stopping the process never counts as a successful rollback.
- **Block clearance.** A `RollbackFailed` block is cleared only when Setup has rewritten its uninstall log after the block, the application was started after that, and the installation verifies. A `RollbackHealthUnconfirmed` block (restored version hung) is also cleared when recovery of the same transaction ends in confirmed health. A `RebootPending` block needs a Windows restart (boot identity), no pending renames in the installation, and a completed transaction or a manual Setup run. Verifying files alone never clear a block.
- **Recovery.** On the next start, a non-terminal transaction for this installation is reconciled once by its runner. The runner is trusted only if it is exactly the updater named in the prior release's install receipt, taken from the verified backup or the still unchanged installation; the transaction's own list is only a claim. If a complete installation of another version from a manual Setup is found instead, it is left alone. A second interruption blocks automatic updates. A hung Setup is deferred, never rolled back underneath.
- **Journal writes.** Each write is flushed to a temporary file and then replaces the journal by one rename, so an interruption leaves the old or the new journal, never none. The replay state is written the same way. If a journal is missing anyway and the transaction's log shows that Setup had started, nothing is recovered from it: automatic updates are blocked until Setup is run by hand.
- **Obsolete-file retirement.** See below.
- **Retired.** The ZIP `--install` mode is refused at the argument boundary; `UpdateInstallService` is removed. The signed-install regression suite now asserts the refusal for every protocol-3 handoff.

## Obsolete-file retirement

Inno does not remove files that a newer Setup stops shipping. A file is removed only if **all** of these hold: the new, signed receipt lists it under `retired`; the new release does not ship it; the prior release installed it according to the verified receipt in the backup; and its bytes are still exactly those. Anything else is kept and reported. Directories are removed only when retirement emptied them. This runs after the target verified and before the health check, so an unhealthy release gets its files back.

Publisher side: declare removals in `packaging/retired-payload.json` (cumulative). `New-Installer.ps1` requires `-PriorReceiptPath` after v1.8.1 and refuses to build if a payload file disappeared without a declaration. v1.8.1 itself declares nothing: v1.7.0 and v1.8.0 have no receipt that could prove ownership.

## Manual bridge (v1.7.0 / v1.8.0 → v1.8.1)

v1.7.0 and v1.8.0 cannot authenticate an installer, so v1.8.1 arrives manually:

1. Download `CadenceStudio-1.8.1-win-x64-Setup.exe` and `CadenceStudio-1.8.1-win-x64-Setup.exe.sig` from the v1.8.1 GitHub release.
2. Verify before running (Windows PowerShell 5.1 or 7, no modules):
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Verify-CadenceRelease.ps1 -Path .\CadenceStudio-1.8.1-win-x64-Setup.exe
   ```
   It must print `VERIFIED: … signed by cadence-release-2026-01`. The production key is pinned inside the script.
3. Close Cadence Studio and run the Setup. It installs over the existing installation in place; settings, library, playlists and the uninstaller are kept.
4. Later updates: Settings → Updates → *Check for updates* → *Install update and restart*.

## Publisher rules (release time)

- `release-manifest.json` (legacy) must never carry an actionable entry for v1.8.1 or later: v1.7.0/v1.8.0 would apply it with the defective ZIP path.
- `installer-manifest.json` and `release-manifest.json` share one `manifestSequence` counter per channel; every publication of either document takes the next number.
- Both the Setup and the installer manifest are signed with `cadence-release-2026-01` (owner action). The Setup's `.sig` is published as a release asset.
- If a wrong document was published, publish a newly authorized one with the next higher sequence. Never lower or re-use a sequence; clients reject both.
- Run the cross-manifest check of Typezer∅ Release Standards on both documents before every publication.
- The development channel was verified over production HTTPS on 2026-12-24 (1.9.1-dev.1 to 1.9.1-dev.2). Follow [UPDATER-PRODUCTION-HTTPS-VERIFICATION.md](UPDATER-PRODUCTION-HTTPS-VERIFICATION.md) for the stable feed.
- Do not activate the stable `installer-manifest.json` until the owner authorises publication.

## Qualification builds

`-Qualification` (`Publish-CadenceStudio.ps1`, `New-Installer.ps1`) sets `CadenceQualificationBuild=true`, which substitutes only `ReleaseTrustAnchor.cs` (test-only key `cadence-test-only`) and `InstallerUpdateFeedConfiguration.cs` (local folder `C:\CadenceFeed`). The Updates page shows `QUALIFICATION BUILD (test signing key)`. Production builds are unaffected. `tools/updater-qualification/` builds the qualification set and drives Windows Sandbox scenarios.

## Known limitations

- Update checks are user-initiated; there is no background check.
- Retirement runs in automatic updates only. Running a newer Setup by hand leaves obsolete files in place, as with any Inno over-install.
- A Setup killed while writing can leave one or more `is-*.tmp` files in the installation; both sandbox qualifications of this case observed two. Nothing proves who wrote them, so each is kept unchanged and reported. The number depends on when Setup was killed and is not an acceptance requirement.
- Rollback needs free space on the installation volume. If another program fills the disk during an update, rollback can fail; updates are then blocked until a manual Setup run.
- Production HTTPS delivery is not verified (loopback TLS tests only).
- Evidence is protected against accidents and against files planted in the installation, not against a hostile program running as the same user, which could rewrite any per-user file including the application.
- No Authenticode signing; the detached signature is the release authorization.
