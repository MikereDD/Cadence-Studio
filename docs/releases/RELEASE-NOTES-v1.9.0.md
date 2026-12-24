# Cadence Studio v1.9.0 — Native Amazon Music listening and refined header

Cadence Studio v1.9.0 brings Amazon Music listening directly into Cadence Studio's native Now Playing experience while keeping the embedded Amazon Music browsing surface intact and unobstructed.

## What's new since v1.8.1

### Native Amazon Music listening (Project Chameleon)

- **Unified Now Playing presentation:** Compact Now Playing, Expanded Now Playing, Insights, and the bottom playback dock follow the active playback source so Amazon Music displays real track artwork, title, artist, album, live progress, and genuine audio-derived spectrum bars without requiring the detached Window Visualizer to be open.
- **Source-aware native transport:** Bottom dock `Previous`, `Play/Pause`, and `Next`, keyboard `Ctrl+Left`/`Ctrl+Right`, and Windows system tray transport (`Previous`, `Play / Pause`, `Next`, plus active-track tooltip) operate the active playback source with explicit capability gating.
- **Source-aware `Space` keyboard routing:** Pressing `Space` consistently toggles the active playback source (Amazon Music or local) even after clicking sidebar tabs, Insights tabs, or dock buttons, ignores held key auto-repeat to prevent accidental multi-toggling, and preserves text entry, Library folder-tree keyboard ownership, Global Search, embedded Amazon Music search typing, and intentional `Tab` keyboard accessibility.
- **Resilient Amazon media selection & browser-loss recovery:** Unmuted media selection prevents decorative muted Canvas videos from shadowing a paused Amazon audio track during dock resume/skip, muted-only snapshots disable dock transport cleanly, and fatal Amazon browser disconnects immediately restore local dock transport and seek controls without requiring keyboard recovery.
- **`Listen to Amazon` navigation:** Clicking **Listen to Amazon** in the Amazon Music header unmutes Amazon Music (if muted), refreshes Now Playing state, and transitions directly into the native Library listening view.
- **Clear local-only action gating:** Local-only controls (`Stop`, `Repeat`, `Shuffle`, seek slider, local volume/mute, enrichment refresh, and Telegram sharing) are visibly disabled during Amazon playback (displaying `—` rather than local volume percent) and restore cleanly when local playback resumes.
- **Intact provider boundary:** The embedded Microsoft Edge WebView2 Amazon Music workspace remains unobstructed and interactive, with zero CSS/script restyling and zero catalog scraping.

### Production title-bar header refinement

- Stable production builds display the application icon and vertically centered **CADENCE STUDIO** without the **AUDIO EXPERIENCE** subtitle or a title-bar version badge.
- Non-production builds (development, qualification, debug, and test) retain a visible header build badge determined by reliable build classification rather than version string comparisons.
- **Settings → About** continues to display the application emblem, full version, and build classification for every build type.

### Updater recovery hardening (N-02)

- **Protected-process PID-reuse resolution (N-02):** `SetupActivityProbe` now reads kernel process creation timestamps via `NtQuerySystemInformation(SystemProcessInformation)` in a single snapshot, allowing recovery to distinguish long-running Protected Process Light (PPL) system processes (such as `csrss.exe` or `winlogon.exe`) whose historical parent PID was reused by Setup without calling `OpenProcess`, while continuing to fail closed on any active or newer unopenable descendant or missing creation timestamp.
- **Updating from v1.8.1 (important):** The first update is run by the updater already installed with v1.8.1, which does not contain this correction. In rare cases it can stall after Setup finishes, even when Setup succeeded: v1.9.0 is installed, but Cadence does not reopen. If Cadence does not reopen after updating from v1.8.1, restart Windows and open Cadence again. This recovery worked in one virtual-machine test with a deliberately triggered stall. How often the stall occurs is not known. Updates started from v1.9.0 or later use the corrected check.

## Upgrading and distribution status

- **From v1.8.1:** use **Settings → Updates → Check for updates → Install update and restart** once the update is offered. Cadence checks only when you ask it to.
- **From v1.8.0 or earlier:** run the Windows x64 Setup manually once, over the existing installation. Do not extract a ZIP over it. Later updates can then be installed from Settings.
- **Verify a manual download** with its detached signature (`cadence-release-2026-01`) before running it.

## Known limitations and carried-forward constraints

- **N-02 when updating from v1.8.1:** see the note above. If Cadence does not reopen after updating from v1.8.1, restart Windows and open Cadence again.
- **Updater testing:** Tested before this Setup was built: one complete automatic update between two development builds of this version over the live GitHub feed with production signatures; isolated v1.8.1 to v1.9.0 updates and rollback; and, in a virtual machine, recovery after real Windows restarts in three interrupted-update cases, including one N-02 stall. Not established: recovery from a Windows restart while Setup is copying files or while files are waiting for a restart (both attempts were inconclusive), Fast Startup, physical power loss, and Windows ARM64. The live v1.8.1 to v1.9.0 update is checked when the stable feed is activated, after this file was written.
- **Obsolete files & temporary Setup files:** Automatic installer-managed updates retire obsolete files only with proof of ownership; manual Setup may leave obsolete files behind, and interrupted Setup recovery preserves unproven `is-*.tmp` files safely.
- **Signing & Authenticode:** Cadence Studio verifies detached ECDSA release signatures (`cadence-release-2026-01`), not Windows Authenticode publisher certificates.
- **External Amazon Music web DOM contract dependency:** Native Amazon Music Now Playing observation and dock/tray/keyboard transport depend on Amazon Music's web origin (`https://music.amazon.com`), `navigator.mediaSession.metadata`, and `MiniPlayer_*` button `data-testid` attributes. If Amazon Music changes its web player DOM structure, Cadence fails closed (refusing unverified clicks and logging non-PII diagnostic reason codes) while the intact in-page WebView2 controls remain usable.
- **Amazon Music visualizer limitations (carried forward from v1.8.0):** Browser process-loopback bars can trail audio slightly (previously measured median 86.9 ms), brief capture resets remain possible, fullscreen refresh rates are bounded by display/rendering limits, and the 10-band equalizer remains local-only.
- **Provider-page styling governance:** Any styling of embedded Amazon Music web pages remains prohibited and tracked as a separate unresolved governance question.
