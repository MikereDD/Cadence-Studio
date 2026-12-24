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
- **Bridge transition note (important):** Because the initiating updater for a `v1.8.1 → v1.9.0` OTA transition is the already-installed v1.8.1 coordinator, the v1.9.0 correction does **not** retroactively protect the initial v1.8.1-initiated transaction. In v1.8.1, `Install()` invokes the process-quiescence check immediately after Setup exits `0`; therefore, even a normal, uninterrupted `v1.8.1 → v1.9.0` upgrade whose Setup completes successfully can still encounter N-02 if Windows assigns Setup a reused PID matching a protected system process's historical parent. In that rare event, v1.9.0 is installed on disk, but the v1.8.1 updater defers and Cadence may fail to reopen until Windows is restarted. Restarting Windows is the documented recovery procedure (pending actual reboot qualification). While isolated OTA qualification passed (`98/98`), it does not establish the real-world frequency of this residual condition. All subsequent updates initiated *from* v1.9.0 onward execute the corrected v1.9.0 probe.

## Upgrading and distribution status

- **Release candidate status:** This is the remediated release-qualification candidate source. No signed v1.9.0 installer, portable package, GitHub release, or automatic-update feed is published by qualification alone.
- Installed copies of v1.7.0 and v1.8.0 still require a one-time manual migration via verified Windows x64 Setup (as established in v1.8.1); legacy ZIP replacement remains retired for installer-managed installations.
- Automatic update discovery remains unpublished until separate production signing, live HTTPS Stage 2/3 qualification, and publication authorization are granted.

## Known limitations and carried-forward constraints

- **Updater N-02 on initiating v1.8.1 bridge:** Fixed in v1.9.0 for future transactions initiated by v1.9.0+, but **not** retroactively fixed for the initial `v1.8.1 → v1.9.0` OTA transaction executed by the released v1.8.1 coordinator. Because v1.8.1 runs the quiescence check immediately after Setup exits, even a successful, uninterrupted `v1.8.1 → v1.9.0` update may defer recovery and fail to reopen Cadence if Windows assigns Setup a PID matching a protected system process's historical parent. In rare cases Cadence may not reopen after updating from v1.8.1 even though v1.9.0 was installed; restart Windows and open Cadence again (documented recovery procedure, pending actual reboot qualification). Isolated OTA qualification does not measure the frequency of this condition, and no data-loss guarantee is claimed beyond tested scenarios.
- **Unqualified updater gates (carried forward):** Live production HTTPS Stage 2/3 delivery (signed canary & stable activation), actual Windows reboot recovery in a reboot-capable VM guest, physical power-loss durability, and Windows ARM64 build/runtime remain unqualified. Loopback TLS, read-only HTTPS preflight, and process-interruption tests do not substitute for those gates.
- **Obsolete files & temporary Setup files:** Automatic installer-managed updates retire obsolete files only with proof of ownership; manual Setup may leave obsolete files behind, and interrupted Setup recovery preserves unproven `is-*.tmp` files safely.
- **Signing & Authenticode:** Cadence Studio verifies detached ECDSA release signatures (`cadence-release-2026-01`), not Windows Authenticode publisher certificates.
- **External Amazon Music web DOM contract dependency:** Native Amazon Music Now Playing observation and dock/tray/keyboard transport depend on Amazon Music's web origin (`https://music.amazon.com`), `navigator.mediaSession.metadata`, and `MiniPlayer_*` button `data-testid` attributes. If Amazon Music changes its web player DOM structure, Cadence fails closed (refusing unverified clicks and logging non-PII diagnostic reason codes) while the intact in-page WebView2 controls remain usable.
- **Amazon Music visualizer limitations (carried forward from v1.8.0):** Browser process-loopback bars can trail audio slightly (previously measured median 86.9 ms), brief capture resets remain possible, fullscreen refresh rates are bounded by display/rendering limits, and the 10-band equalizer remains local-only.
- **Provider-page styling governance:** Any styling of embedded Amazon Music web pages remains prohibited and tracked as a separate unresolved governance question.
