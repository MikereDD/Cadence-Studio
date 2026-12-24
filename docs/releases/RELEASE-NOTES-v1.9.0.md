# Cadence Studio v1.9.0 — Native Amazon Music listening and refined header

Cadence Studio v1.9.0 brings Amazon Music listening directly into Cadence Studio's native Now Playing experience while keeping the embedded Amazon Music browsing surface intact and unobstructed.

## What's new since v1.8.1

### Native Amazon Music listening (Project Chameleon)

- **Unified Now Playing presentation:** Compact Now Playing, Expanded Now Playing, Insights, and the bottom playback dock follow the active playback source so Amazon Music displays real track artwork, title, artist, album, live progress, and genuine audio-derived spectrum bars without requiring the detached Window Visualizer to be open.
- **Source-aware native transport:** Bottom dock `Previous`, `Play/Pause`, and `Next`, keyboard `Ctrl+Left`/`Ctrl+Right`, and Windows system tray transport (`Previous`, `Play / Pause`, `Next`, plus active-track tooltip) operate the active playback source with explicit capability gating.
- **Source-aware `Space` keyboard routing:** Pressing `Space` consistently toggles the active playback source (Amazon Music or local) even after clicking sidebar tabs, Insights tabs, or dock buttons, while preserving text entry, Library folder-tree keyboard ownership, Global Search, embedded Amazon Music search typing, and intentional `Tab` keyboard accessibility.
- **`Listen to Amazon` navigation:** Clicking **Listen to Amazon** in the Amazon Music header unmutes Amazon Music (if muted), refreshes Now Playing state, and transitions directly into the native Library listening view.
- **Clear local-only action gating:** Local-only controls (`Stop`, `Repeat`, `Shuffle`, seek slider, local volume/mute, enrichment refresh, and Telegram sharing) are visibly disabled during Amazon playback (displaying `—` rather than local volume percent) and restore cleanly when local playback resumes.
- **Intact provider boundary:** The embedded Microsoft Edge WebView2 Amazon Music workspace remains unobstructed and interactive, with zero CSS/script restyling and zero catalog scraping.

### Production title-bar header refinement

- Stable production builds display the application icon and vertically centered **CADENCE STUDIO** without the **AUDIO EXPERIENCE** subtitle or a title-bar version badge.
- Non-production builds (development, qualification, debug, and test) retain a visible header build badge determined by reliable build classification rather than version string comparisons.
- **Settings → About** continues to display the application emblem, full version, and build classification for every build type.

## Upgrading and distribution status

- **Release candidate status:** This is the release-qualification candidate source. No signed v1.9.0 installer, portable package, GitHub release, or automatic-update feed is published by qualification alone.
- Installed copies of v1.7.0 and v1.8.0 still require a one-time manual migration via verified Windows x64 Setup (as established in v1.8.1); legacy ZIP replacement remains retired for installer-managed installations.
- Automatic update discovery remains unpublished until separate production signing, live HTTPS qualification, and publication authorization are granted.

## Known limitations and carried-forward constraints

- **Updater N-02 (carried forward from v1.8.1):** If Windows reuses a Setup process ID that a protected system process still records as its historical parent, Cadence postpones recovery rather than risking concurrent modification of files, user data, or backups. Once Setup has finished, restart Windows and reopen Cadence. A permanent correction remains tracked separately.
- **Unqualified updater gates (carried forward):** Live production HTTPS feed delivery, actual Windows reboot recovery in a reboot-capable guest, physical power-loss durability, and Windows ARM64 build/runtime remain unqualified. Loopback TLS and process-interruption tests do not substitute for those gates.
- **Obsolete files & temporary Setup files:** Automatic installer-managed updates retire obsolete files only with proof of ownership; manual Setup may leave obsolete files behind, and interrupted Setup recovery preserves unproven `is-*.tmp` files safely.
- **Signing & Authenticode:** Cadence Studio verifies detached ECDSA release signatures (`cadence-release-2026-01`), not Windows Authenticode publisher certificates.
- **Amazon Music visualizer limitations (carried forward from v1.8.0):** Browser process-loopback bars can trail audio slightly (previously measured median 86.9 ms), brief capture resets remain possible, fullscreen refresh rates are bounded by display/rendering limits, and the 10-band equalizer remains local-only.
- **Provider-page styling governance:** Any styling of embedded Amazon Music web pages remains prohibited and tracked as a separate unresolved governance question.
