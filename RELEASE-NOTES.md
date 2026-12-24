# Cadence Studio v1.9.0 — Native Amazon Music listening and refined header

Cadence Studio v1.9.0 brings Amazon Music listening directly into Cadence Studio's native Now Playing experience while keeping the embedded Amazon Music browsing surface intact and unobstructed.

## What's new since v1.8.1

- **Native Amazon Music Now Playing & dock:** Compact Now Playing, Expanded Now Playing, Insights, and the bottom playback dock follow the active playback source with real artwork, metadata, live progress, and genuine audio-derived spectrum bars across all six themes.
- **Source-aware transport & tray controls:** Dock `Previous`, `Play/Pause`, and `Next`, `Ctrl+Left`/`Ctrl+Right`, and system tray transport (`Previous`, `Play / Pause`, `Next`, plus active-track tooltip) route to the active playback source with explicit capability gating.
- **Source-aware `Space` routing & browser-loss recovery:** `Space` toggles the active playback source even after mouse-clicking buttons or tabs (ignoring held key auto-repeat while preserving text entry, Library tree ownership, Global Search, Amazon web search typing, and intentional `Tab` accessibility), paused Amazon tracks remain controllable beside decorative muted Canvas videos, and fatal Amazon browser loss immediately restores local dock transport and seek controls.
- **`Listen to Amazon` navigation:** Clicking **Listen to Amazon** unmutes Amazon Music and transitions directly into the native Library listening view.
- **Clear local-only action gating:** `Stop`, `Repeat`, `Shuffle`, seek, local volume/mute, enrichment refresh, and Telegram sharing are clearly disabled during Amazon playback and restored cleanly when local playback resumes.
- **Refined production title bar:** Production builds display the application icon and vertically centered **CADENCE STUDIO** without the **AUDIO EXPERIENCE** subtitle or header version badge; full version and build classification remain in **Settings → About**.
- **Updater N-02 recovery hardening:** `SetupActivityProbe` reads kernel process creation timestamps via `NtQuerySystemInformation(SystemProcessInformation)` so PID reuse with long-running protected system processes no longer stalls recovery for updates initiated by v1.9.0+.

## Distribution and known limitations

This is the remediated release-qualification candidate source. Production signing, release publication, and automatic-update feed activation remain separately authorized gates. N-02 is corrected in v1.9.0 for transactions initiated by v1.9.0+, but does not retroactively protect the initial `v1.8.1 → v1.9.0` OTA transaction run by the already-installed v1.8.1 updater: in rare cases, even after a successful v1.9.0 Setup, Cadence may defer recovery and fail to reopen until Windows is restarted (documented recovery procedure, pending actual reboot qualification; isolated OTA tests do not establish residual frequency). Unqualified gates (live production HTTPS Stage 2/3 delivery, actual Windows reboot recovery in a reboot-capable guest, physical power-loss durability, Windows ARM64, and non-Authenticode detached ECDSA signing), external Amazon DOM contract dependency, and v1.8.0 visualizer limitations remain explicitly documented. See [v1.9.0 release notes](docs/releases/RELEASE-NOTES-v1.9.0.md) for complete details.

---

# Historical release notes — not current installation instructions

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

---

# Cadence Studio v1.8.0 — Immersive listening and shared spectrum

Cadence Studio now follows the active music source in immersive listening. Local tracks and optional Amazon Music visualization share the same spectrum analysis.

## What’s new since v1.7.0

- Browse a calmer folder-based Library with pinned search, clearer playback indicators and more consistent keyboard navigation. The header, queue, playlists and player now use the Settings 2.0 design language.
- See larger artwork and more readable track information in Now Playing. Open immersive listening in a separate window or fullscreen and reopen it without interrupting playback.
- Follow the active source in immersive listening. Amazon Music can show track, artist, album, artwork and timing when the embedded player supplies them. Switching back restores the local presentation.
- Enable Amazon Music visualization to use the same frequency analysis as local playback. The spectrum gives quieter instruments more proportionate weight, follows transients more closely and avoids carrying old bars across capture failures and source changes. Sensitivity, decay, themes and visual styles remain adjustable.
- Local playback also benefits from improved visual timing and equalizer headroom. The equalizer remains local-only. Amazon Music still plays through its embedded website and depends on WebView2 and service availability.

## Known limitations

- **Amazon visual timing:** Bars can trail the sound. In a generated-signal WebView2 test, visible onset lagged the audio endpoint by 82.6–111.9 ms (median 86.9 ms), beyond the 45 ms target. This measures browser playback, not the acoustic delay of a particular speaker or headset. Local playback met the timing target in the tested modes.
- **Brief spectrum resets:** During 323.7 seconds of Amazon playback, monitoring found no qualifying dropout lasting 100 ms or more. A separate detector flagged 18 possible resets. Their cause was inconclusive; these are not 18 confirmed audio interruptions.
- **Processor use:** Local playback used about 10% more CPU relative to the comparison build in the measured sample. The estimated ratio was 1.096, with a 95% range of 0.92–1.33, so an increase beyond the 20% target cannot be ruled out. No matched Amazon playback CPU comparison was established.
- **Fullscreen:** At 2560×1440 with the 60 FPS setting, fullscreen delivered about 32–34 visualizer updates per second. Windowed playback was near 60 on the test system. The setting is a limit, not a guaranteed refresh rate.
- If the embedded Amazon browser process stops, restart Cadence Studio to restore it.

## Requirements

Local listening does not require an Amazon account. Amazon Music requires internet access, an eligible account and Microsoft Edge WebView2 Evergreen Runtime. Browser audio visualization also requires Windows process-loopback support.

## Distribution

This is the release-preparation source. No v1.8.0 installer, portable package or automatic update is available from this step. Automatic update discovery remains unpublished.

# Cadence Studio v1.7.0 — Settings 2.0 and Amazon Music Notifications

Cadence Studio v1.7.0 replaces the legacy settings interface with a
redesigned Settings experience and adds Now Playing notifications for
Amazon Music playback.

## What's new

- **Settings 2.0** — A redesigned settings workspace with dedicated
  Appearance, Audio, Notifications, Visualizers, Window & System, Tools,
  About and Updates pages. The selected page is kept while Cadence runs,
  including across tray hide and restore.
- **Amazon Music notifications** — Theme-aware Now Playing popups for
  Amazon Music with track metadata, album artwork, live progress and
  transport controls.
- **Per-source notification preferences** — Independent Local Music and
  Amazon Music notification switches under a Master switch, plus display
  duration, screen placement and suppress-while-focused options.
- **Focus-safe popups** — Now Playing popups no longer take keyboard
  focus from the application you are using.
- **Reliable popup artwork** — Amazon popup artwork is retried a bounded
  number of times after a transient failure.
- **Typography-aware About page** — About text now follows the selected
  text size and typography.

## Upgrading from v1.6.0

Your existing "Now Playing notifications" setting carries over. If
notifications were on in v1.6.0, both **Local Music** and **Amazon Music**
notifications are on in v1.7.0. If they were off, both are off. All other
preferences are kept.

## Returning to v1.6.0 (downgrade)

v1.6.0 has a single notification switch, which controls local-music
popups only.

- v1.6.0 follows your v1.7.0 **Local Music** notification setting.
- v1.6.0 does not understand the separate Amazon Music setting and
  discards it when it saves its settings. Your Local Music choice, and any
  change you make to the notification switch in v1.6.0, is kept.
- If you later return to v1.7.0, **Amazon Music notifications will follow
  the Local Music setting**. If you had chosen different settings for the
  two sources, check *Settings → Notifications* after upgrading again.

All other preferences (theme, typography, text size, Reduce Motion, tray
behaviour, equalizer, visualizer, notification duration and placement)
survive a downgrade and re-upgrade.

## Distribution

- Windows x64 per-user installer.
- Self-contained portable ZIP.
- Framework-dependent portable ZIP.
- SHA-256 verification files and detached release signatures.

Manual installation remains the supported release method.
Stable automatic-update discovery remains unpublished.

## Verification

The qualified candidate completed 12 executable C# regression suites and
two JavaScript suites: 936 passing checks with zero failures, including
323 notification-preference and v1.6.0 session-compatibility checks
against real v1.6.0-authored settings files.

Live acceptance covered the Settings 2.0 pages, typography scaling,
per-source notification switches for local and Amazon Music playback,
Amazon/local playback hand-off, focus-safe popups and system-tray
hide/restore.

Installer qualification covered a fresh per-user installation, an
upgrade from v1.6.0 with existing user data, application startup and
uninstallation with user data retained.

## Known limitations

- The equalizer applies to local playback only. Amazon Music audio is
  played by the embedded browser and is not processed by the Cadence
  equalizer or visualizers.
- Amazon Music remains an optional embedded website, not a native
  streaming service implementation; compatibility depends on Amazon and
  Microsoft WebView2.
- Custom theme editing is not included in this release.

Cadence Studio is an independent application and is not affiliated with
or endorsed by Amazon.

---

# Cadence Studio v1.6.0 — Amazon Music Integration

Cadence Studio expands its local-first music experience with an
integrated Amazon Music workspace, bringing local music and online
streaming together in one Windows desktop application.

## What's new

- **Amazon Music workspace** — Browse your Amazon Music library,
  playlists, and streaming catalog directly within Cadence Studio.
- **Playback coordination** — Coordinate local and Amazon Music
  playback to minimize competing audio.
- **Source-aware media controls** — Hardware media keys and system
  tray controls respect the active playback source.
- **Independent Amazon audio controls** — Mute or unmute Amazon Music
  without changing local player volume.
- **Persistent authentication** — Reuse the existing Amazon browser
  profile between application launches.
- **Browser security hardening** — Restricted top-level navigation,
  blocked unmanaged popups, external URI launches, downloads, permission
  requests, and unnecessary native bridges.
- **Graceful browser failure recovery** — Clear restart instructions
  and continued local playback when the embedded browser fails.
- **WebView2 Runtime detection** — Guided recovery when the required
  browser runtime is unavailable.

## Requirements

The optional Amazon Music workspace requires an internet connection,
Microsoft Edge WebView2 Evergreen Runtime, and an eligible Amazon
account. Streaming availability depends on Amazon's service, region,
and subscription requirements.

The WebView2 Runtime is not bundled with Cadence Studio, including
the self-contained distribution.

Local music functionality remains available without an Amazon account
or WebView2 Runtime.

## Distribution

- Windows x64 per-user installer.
- Self-contained portable ZIP.
- Framework-dependent portable ZIP.
- SHA-256 verification files.

Manual installation remains the supported release method.
Stable automatic-update discovery remains unpublished.

## Verification

The qualified development candidate completed 10 executable C#
regression suites and one JavaScript suite, producing 467 PASS markers
with zero failures or skips. The adjusted marker count is 365 after
removing known duplicate and parent markers.

Live qualification included Amazon authentication, playback
coordination, controlled browser failure, 10 recovery UI checks,
and seven post-crash restart checks.

Release packaging, artifact verification, and installer qualification
must be completed before publication.

## Known limitations

- Amazon Music is an optional embedded website, not a native streaming
  service implementation.
- Browser compatibility depends on Amazon and Microsoft WebView2.
- Genuine Runtime-free Windows installation has not yet been verified;
  missing-Runtime behavior was tested using an isolated simulation.
- Renderer-specific recovery and live negative browser-event enforcement
  have not been independently exercised.
- Already-dispatched browser JavaScript cannot be recalled.

Cadence Studio is an independent application and is not affiliated with
or endorsed by Amazon.

---

# Cadence Studio v1.5.0 — Telegram Desktop Sharing

Cadence Studio v1.5.0 introduces native sharing of locally stored music tracks through Telegram Desktop.

## Highlights

- Share the current song using an icon-only Telegram button in Now Playing.
- Hover over the icon to see "Share to Telegram".
- Share individual Library and Queue tracks using their context menus.
- Open Telegram Desktop with the selected audio file prepared for recipient selection.
- Preserve original audio files, tags, artwork, and personal library data.
- No Telegram bot token, separate account authorization, or automatic sending.

## Distribution

Windows x64 per-user installer and self-contained/framework-dependent portable ZIPs.

Manual installation remains the supported release path. Stable automatic-update discovery is not activated.

## Verification

Development Debug build and live Telegram Desktop handoff have been observed, including successful audio delivery.

Release packaging, signed-artifact verification, installed-upgrade validation, and the final release qualification record must be completed before publication.
# Cadence Studio v1.4.0 — Library Reliability and Interface Update

Cadence Studio v1.4.0 improves library responsiveness, indexing reliability, and the music browsing experience while retaining the existing playback and visualizer capabilities.

## Highlights

- Improved library indexing, persistent state, and recovery safeguards.
- Refined the Library folder tree, live search, filtering, and clear-search controls.
- Improved layout behavior in narrow windows, with larger text, and while scanning.
- Improved cache-loading, scan-progress, and failure-status presentation.
- Fixed asynchronous UI status updates and overlapping library initialization.
- Refined icon styling and theme-aware interface presentation.
- Strengthened isolated-profile startup handling to protect production settings.

## Distribution

Manual Windows release with a per-user installer and portable ZIP variants for self-contained and framework-dependent deployment. SHA-256 checksums accompany the packages.

No stable automatic-update discovery manifest is included.

## Verification

Release solution build, Library V1/V2/M3, Library UI, audio, startup-isolation, and manifest-security regression checks have passed.

Windows x64 packaged startup and Windows Sandbox installation, Settings, About, and corrected uninstall smoke tests passed. Online updater integration testing was deferred because its current test harness uses the production per-user update directory. No stable automatic-update discovery manifest is published. The full native GUI acceptance matrix remains outside the verified smoke-test scope.

# Cadence Studio v1.3.1 — Stable Maintenance Release

Cadence Studio v1.3.1 is a focused interface-copy and usability refinement of v1.3. It retains the monitor-aware fullscreen visualizer, playback engine, library, and settings compatibility.

## Highlights

- Removed Cadence Classic messaging from the app and current-facing documentation.
- Simplified playback status labels and reduced duplicated library count text.
- Cleaned up lyrics empty states and repeated source attribution; credits remain visible when lyrics exist.
- Made the About dialog's Updates section more compact, with updater test controls under developer diagnostics.
- Show the update-install action only when a valid, eligible update is identified.

## Distribution

Manual-install stable release: per-user Windows installer and both portable ZIP variants, each accompanied by a SHA-256 checksum. The signed-updater foundation remains in place, but no stable online automatic-update discovery manifest is being published.

## Verification

Release build, audio/security/updater tests, package checksum verification, and a manual packaged application/installer smoke test are required before publication.

---
# Cadence Studio v1.3 — Stable Release

Cadence Studio v1.3 brings flexible multi-monitor fullscreen rendering to the detached Window Visualizer, preserving the interface and transport refinements from the v1.2 cycle.

## Highlights

- **Current Display** (default): fullscreen on the monitor hosting the visualizer.
- **All Displays**: one independently sized visualizer per connected screen, using the same audio-driven view model.
- **Selected Display**: target an explicitly chosen Windows monitor.
- Better framing on mixed resolutions and aspect ratios, including 16:9 and 16:10 layouts.
- Fullscreen monitor navigation and window restoration controls.

## Distribution

Manual-install stable release: self-contained and framework-dependent portable ZIPs plus per-user Windows installer, each with a SHA-256 sidecar. The signed-updater foundation remains present; the stable online automatic-update discovery manifest is intentionally not published.

## Verification

Build, audio, manifest security, updater regression, signed integration, and release artifact checks are required before publication. Install/launch and multi-monitor fullscreen behavior are manually smoke-tested before publishing.

---
# Cadence Studio v1.2 — Stable Release

This release focuses on interface consistency, button behavior, layout corrections and improved song-change notifications.

## Highlights

- Unified themed transport, Library, Queue, playlist and dialog controls.
- Improved responsive Music Library and compact Queue layouts.
- Cadence Studio icon fallback when album artwork is unavailable.
- Song-change notification controls matching the main player.

## Release qualification

Release build verified with zero compilation errors. Audio regression: 7 passed, 0 failures. Manifest security: 18 passed. Updater transactions: 56 passed. Signed integration: 101 passed. Top-level checks: 57 passed.
v1.2 is distributed through manual installer and portable packages. No stable automatic-update discovery manifest is published.

---

# Cadence Studio v1.1 — Stable Release

Cadence Studio v1.1 is the second stable release of the Windows music player. It keeps the local-first playback and library workflow of v1.0 while adding a stronger Windows background-player experience, refined audio and visual behavior, and a hardened signed-update foundation.

## Release model

v1.1 is a **manual-install stable release**.

The updater foundation remains present and fully regression-tested, but the stable online discovery manifest is intentionally **not published**. Automatic updating is therefore not an approved production delivery path for this release. Users should install or upgrade v1.1 through the published installer or portable packages.

## Highlights

### Windows background player

- Persistent system-tray presence using the Cadence Studio application icon.
- Closing the main window can send Cadence Studio to the tray while playback continues.
- Optional minimize-to-tray behavior.
- Tray controls for Open, Exit, Previous, Play/Pause, and Next.
- Current-track tray tooltip text.
- Improved single-instance behavior so relaunching Cadence Studio restores the existing window.

### Media keys and startup

- Global Previous, Play/Pause, Stop, and Next hardware-media-key handling while Cadence Studio is visible, minimized, or hidden.
- Nonfatal registration when another application already owns an individual media key.
- Optional **Start Cadence with Windows** preference.
- Per-user Windows startup registration with no administrator requirement.

### Audio and visual refinements

- Improved equalizer headroom and filter-state behavior.
- Player-volume isolation from unrelated audio state.
- Responsive Now Playing and visualizer layout improvements.
- Corrected mirrored waveform direction and horizon baseline behavior.
- Refreshed public screenshots representing the current v1.1 interface.

### Update-security foundation

The v1.1 development cycle established and qualified:

- Authenticated schema-3 release manifests.
- Positive manifest sequencing with retained replay protection.
- Pinned Cadence release signing identity and detached ECDSA signatures.
- Independent application/updater release verification.
- Strict package identity, path, archive, hash, and signature validation.
- One known-good backup.
- Bounded startup-health confirmation.
- Rollback on failed replacement or failed health confirmation.
- Transaction-specific staged updater runners with copied-file SHA-256 verification.

These mechanisms remain dormant for public delivery until a stable online discovery manifest is intentionally published and the live automatic-update path is separately approved.

## Packages

The stable v1.1 release pipeline produces:

- `CadenceStudio-1.1-win-x64-self-contained-portable.zip`
- `CadenceStudio-1.1-win-x64-framework-dependent-portable.zip`
- `CadenceStudio-1.1-win-x64-Setup.exe`

SHA-256 checksum sidecars are produced and verified by the packaging workflow.

The self-contained portable package includes the .NET runtime. The framework-dependent package requires the .NET 8 Windows Desktop Runtime. The installer is per-user and preserves `%LOCALAPPDATA%\CadenceStudio` across upgrades and uninstall.

## Qualification

The stable-promotion Release qualification on NETZACH on October 25, 2026 completed with:

- 100 analyzer warnings and **0 build errors**.
- **18/18** manifest security and replay checks.
- **56/56** updater transaction regression checks.
- **101/101** signed security/integration checks.
- **57/57** top-level updater checks.

The negative updater cases intentionally produced rejection messages for tampered hashes, signatures, identities, paths, packages, version transitions, reparse points, and protocol mismatches. Those expected rejections are part of the passing security suite.

Before stable promotion, the packaged v1.1-dev.7 self-contained portable build and per-user installer were also manually exercised on NETZACH. The packaged application launched correctly, restored the existing library and queue, rendered artwork and visualizers, played audio, preserved user state, and the installer ran from the expected `%LOCALAPPDATA%\Programs\Cadence Studio` path.

Final stable `1.1` packages are produced only after this promotion metadata and documentation are in place, then receive the final package smoke test before publication.

## Automatic updates

No `updates/stable/release-manifest.json` is published for v1.1.

The About-dialog update check therefore remains a safe no-manifest path rather than initiating an automatic update. This is intentional for the v1.1 stable release.

## User data

Cadence Studio user data remains under:

```text
%LOCALAPPDATA%\CadenceStudio
```

Uninstalling or upgrading the application intentionally preserves this directory.

---

# Cadence Studio v1.0 — Stable Release

Cadence Studio v1.0 was the first stable standalone release of the modern Windows music player. It established the local-first library, queue and playlist workflow, metadata tools, visualizer suite, theme system, equalizer, notifications, packaging pipeline, and per-user installer that v1.1 builds upon.
