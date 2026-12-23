# Cadence Studio v1.8.1 — Windows x64 installer bridge

**Coming from an installed copy of v1.7.0 or v1.8.0? Run Setup manually once.** Do not use the old updater or extract a ZIP over your installation. The old updater could delete files missing from a ZIP, including the Windows uninstaller. This release puts Inno Setup in charge of installed files, shortcuts and uninstall registration. Portable folders are not installer-managed targets.

## Verify and install

1. From the official v1.8.1 GitHub release download `CadenceStudio-1.8.1-win-x64-Setup.exe`, its `.sha256` and its `.sig` into one folder. Use the [verification script from the build source](https://raw.githubusercontent.com/MikereDD/Cadence-Studio/f014a8e0f297fd7e441e3e36da4611a9fa03e5da/packaging/Verify-CadenceRelease.ps1) saved unchanged in that folder. Confirm its SHA-256 against a trusted copy before running it: `dba3737611c8b9ed97c15613d66982ded2f9de28593dc4ee4909ea7d21f3d17b`. If your organization blocks scripts, do not bypass its policy.
2. In PowerShell, from that folder:

```powershell
Get-FileHash .\Verify-CadenceRelease.ps1 -Algorithm SHA256
Get-FileHash .\CadenceStudio-1.8.1-win-x64-Setup.exe -Algorithm SHA256
.\Verify-CadenceRelease.ps1 -Path .\CadenceStudio-1.8.1-win-x64-Setup.exe
```

Check the script hash **before** the third command. Setup must match the sidecar and `2b0cbedae2e4234a9f0badedd6570ab1eea9c8d84bb6d6d3e2eb193aead9fcaf` (75,384,960 bytes). Require `VERIFIED:` and `cadence-release-2026-01`. Stop on any discrepancy. This is a detached ECDSA signature, not Windows Authenticode publisher verification.

3. Back up important data. Exit Cadence, including the tray icon. Run verified Setup as the same Windows user, in the existing installation directory, without uninstalling first. For a new installation use the per-user default. Open Cadence; confirm version 1.8.1, your library, playlists and settings, and the entry in Windows Installed apps. The bundled README and Start Menu release notes describe v1.8.0; use this page for bridge instructions.

## Later updates

When a compatible release is offered, use **Settings → Updates → Check for updates → Install update and restart**. The bridge itself does not activate the feed. Cadence verifies signed metadata and Setup, snapshots the installation, and checks the new version on restart. If recovery is needed it can restore files, registration and shortcuts and verify the previous version starts. Keep free disk space for rollback. If rollback fails, retain the backups and use verified manual Setup for repair. These protections for automatic updates do not turn a manual installation into a managed transaction.

## Known limitations

- **N-02:** If Windows reuses a process ID, Cadence may not be able to rule out active Setup. It postpones recovery rather than risk overwriting files, user data or backups. Cadence may remain unavailable. Once Setup has finished, restart Windows and reopen Cadence. This is the expected workaround, not an independently tested reboot result. A permanent correction is tracked for v1.8.2.
- Automatic updates retire obsolete files only with proof of ownership. Manual Setup can leave obsolete files behind. Interrupted Setup may leave `is-*.tmp` files; recovery preserves and reports files it cannot attribute safely.
- At bridge qualification, live production HTTPS delivery, actual Windows reboot recovery, physical power loss and Windows ARM64 build/runtime were not tested. Loopback TLS and process interruption tests do not establish those results. Only Windows x64 is covered here. The v1.8.0 visualizer limitations remain unchanged.
