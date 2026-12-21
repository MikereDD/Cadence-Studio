# Cadence Studio v1.8.1 — Installer-Managed Updater Bridge

Status: **candidate for owner and CD review.** Not signed, not integrated, not published.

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
- **Install receipt.** `cadence-install-receipt.json` (every installed file → SHA-256) is generated at packaging time and compiled into Setup, so the Setup signature covers it. It drives target verification, runner staging, and rollback ownership.
- **Classification.** Before anything changes: exactly one HKCU registration and no HKLM duplicate; `InstallLocation` and `Inno Setup: App Path` equal the running installation; `DisplayVersion` equals the running version; quoted `unins###.exe` + `.dat` inside the root; receipt present and verifying; install root does not overlap the profile.
- **Transaction.** Journal (`transaction.json`, format 3): Prepared → MaterialsVerified → Preflighted → BackupReady → InstallerStarting → InstallerRunning → InstallerExited → InstalledVerified → HealthPending → HealthConfirmed → Committed, or Failed / RollingBack → RolledBack / RollbackFailed / RebootPending. The snapshot (`backup\`) holds every installed file, the uninstall registration values, and shortcuts.
- **Setup invocation.** Fixed arguments only: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /SP- /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS /LOG=<staging>\setup.log`; 15-minute bound. The installer is held open read-only (write/delete denied) from verification to exit. `CadenceStudio.iss` adds `AppMutex` and `SetupMutex`.
- **Health.** The existing transaction-scoped health handshake: the new version must confirm a loaded main window within the bound.
- **Rollback.** Waits for the recorded Setup, stops the recorded health launch, removes only files the new Setup owns (new receipt ∪ Setup log destinations), restores changed or missing files, registration, and shortcuts, verifies, relaunches the prior version under the health handshake. Any failure → `RollbackFailed`, automatic updates blocked (`update-trust\installer-update-blocked.json`), evidence kept.
- **Recovery.** On the next start, a non-terminal transaction for this installation is reconciled once by its verified runner. A second interruption blocks automatic updates. A hung Setup is deferred, never rolled back underneath.
- **Retired.** The ZIP `--install` mode is refused at the argument boundary; `UpdateInstallService` is removed. The signed-install regression suite now asserts the refusal for every protocol-3 handoff.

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
- Do not activate the stable `installer-manifest.json` until the owner authorises publication.

## Qualification builds

`-Qualification` (`Publish-CadenceStudio.ps1`, `New-Installer.ps1`) sets `CadenceQualificationBuild=true`, which substitutes only `ReleaseTrustAnchor.cs` (test-only key `cadence-test-only`) and `InstallerUpdateFeedConfiguration.cs` (local folder `C:\CadenceFeed`). The Updates page shows `QUALIFICATION BUILD (test signing key)`. Production builds are unaffected. `tools/updater-qualification/` builds the qualification set and drives Windows Sandbox scenarios.

## Known limitations

- Update checks are user-initiated; there is no background check.
- Files a previous release installed but the new Setup does not include are left in place by Inno (as with any Inno over-install); they are never deleted by the coordinator.
- Disk-full during Setup is covered by the free-space preflight and the generic Setup-failure rollback, not by a live disk-full test.
- No Authenticode signing; the detached signature is the release authorization.
