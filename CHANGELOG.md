# Changelog

All notable Cadence Studio changes are recorded here in reverse chronological order. Repeated micro-build entries from the development cycle are consolidated under their final milestone versions for clarity.

## v1.9.0 — Native Amazon Music listening and refined header

### Amazon Music listening experience

- Unify Compact Now Playing, Expanded Now Playing, Insights, and the bottom playback dock on the active playback source so Amazon Music playback renders with source-aware artwork, metadata, live progress, and genuine browser process-loopback spectrum analysis.
- Route native dock transport (`Previous`, `Play/Pause`, `Next`), `Ctrl+Left`/`Ctrl+Right`, and Windows system tray transport to the active playback source with capability gating and non-PII transport diagnostics.
- Make `Space` source-aware after mouse clicks on buttons or tabs (ignoring held auto-repeat) while preserving text entry, Library tree ownership, Global Search, embedded WebView2 search typing, and intentional `Tab` keyboard accessibility.
- Prefer unambiguous unmuted media elements in Amazon Now Playing observation and transport so decorative muted Canvas videos cannot shadow a paused track; disable dock transport when the observed Amazon stream is muted; immediately restore local dock transport and seek controls if the Amazon browser process fails.
- Update **Listen to Amazon** to unmute Amazon Music, refresh Now Playing observation, and transition into the native Library listening view.
- Explicitly gate local-only actions (`Stop`, `Repeat`, `Shuffle`, seek slider, local volume/mute, enrichment refresh, and Telegram sharing) during Amazon ownership and restore them cleanly when local playback resumes.
- Preserve the intact, interactive Amazon Music WebView2 browsing surface with no page restyling or catalog scraping.

### Header and build presentation

- Refine the production title bar to show the application icon and vertically centered **CADENCE STUDIO**, removing the **AUDIO EXPERIENCE** subtitle and hiding the title-bar build badge in stable production releases.
- Retain visible build badges for debug, qualification, development, and test builds via reliable build classification, and retain full version and build-stage identification in **Settings → About**.

### Updater recovery and release constraints

- Resolve updater recovery limitation N-02 in `SetupActivityProbe` for transactions initiated by v1.9.0+ by reading kernel process creation timestamps via `NtQuerySystemInformation(SystemProcessInformation)`, distinguishing pre-existing protected system processes on PID reuse while preserving fail-closed protection for active or newer descendants. (The already-installed v1.8.1 updater retains its original N-02 behavior during the initial `v1.8.1 → v1.9.0` OTA transition, including after a successful Setup; restarting Windows is the documented recovery procedure pending reboot qualification.)
- Preserve the v1.8.1 installer-managed updater trust model and document remaining unqualified gates (live production HTTPS Stage 2/3 delivery, actual Windows reboot recovery, physical power-loss durability, Windows ARM64 exclusion, and external Amazon DOM dependency). See [v1.9.0 release notes](docs/releases/RELEASE-NOTES-v1.9.0.md).

## v1.8.1 — Installer-managed updates

- Migrate installed v1.7.0 and v1.8.0 manually using verified Windows x64 Setup. ZIP replacement is retired for installed updates.
- Later compatible updates use signed installer metadata, Setup, startup checks and verified rollback. See [migration instructions, N-02 restart workaround and qualification limits](docs/releases/RELEASE-NOTES-v1.8.1.md).

## v1.8.0 — Immersive listening and shared spectrum

### Listening and navigation

- Keep folder search visible while browsing the Library. Arrow keys navigate the tree without changing playback when the tree has focus.
- Extend Settings 2.0 typography, colors and interaction states across the header, Library, queue, playlists and player. Retain compatibility aliases for existing Settings resources.
- Redesign Now Playing around artwork and readable track details. Reopen immersive listening without interrupting playback.
- Follow the active playback source for Amazon Music artwork, metadata, timing and transport controls. Clear stale local details during source changes.

### Audio and visualization

- Size local EQ headroom from the combined response of all ten filters.
- Add opt-in Amazon Music spectrum analysis using browser process loopback. Correct FFT scaling and refine frequency mapping, relative levels and transient response for both sources.
- Improve local presentation timing, honor the selected frame limit and stop rendering settled bars. Scale bars to the available space and group visual effects by layer.
- Support playback-triggered auto-open and manual-close suppression, including non-activating fullscreen mirrors.
- Reject frames from retired captures, clear stale bars after failure and treat a deliberate mute differently from a brief loss of the browser audio signal.

### Verification and limitations

- Add design, focus, capture-lifecycle and spectral regression checks. Improve isolated-instance and shutdown diagnostics.
- Amazon visual lag, possible brief resets, local CPU uncertainty and reduced fullscreen update rates remain documented limitations. See the v1.8.0 release notes for measured results.

## v1.7.0 — Settings 2.0 and Amazon Music notifications

- Replaced the legacy settings interface with Settings 2.0 (Appearance, Audio, Notifications, Visualizers, Window & System, Tools, About, Updates).
- Added Amazon Music Now Playing notifications with metadata, artwork, progress and transport controls.
- Added independent Local Music and Amazon Music notification sources under a Master switch.
- Migrated the v1.6.0 notification setting to both sources; v1.7.0 keeps writing the legacy field as the Local preference for downgrade compatibility.
- Now Playing popups no longer take keyboard focus.
- Added bounded retry for Amazon popup artwork.
- Scaled About page text with the selected typography and text size.
- Kept the selected Settings page across tray hide and restore.
- Removed the obsolete About dialog.
- Added notification-preference and v1.6.0 session-compatibility regression suites.
- Documented that the equalizer applies to local playback only.

## v1.6.0 — Amazon Music integration

- Added an optional embedded Amazon Music workspace.
- Added bidirectional local and Amazon Music playback coordination.
- Made hardware media keys and system tray controls source-aware.
- Added independent Amazon Music mute and unmute controls.
- Preserved browser authentication across application restarts.
- Restricted top-level browser navigation and playback script origins.
- Blocked unmanaged popups, external URI launches, downloads, permission requests, and unnecessary native bridges.
- Added a missing-WebView2 Runtime fallback with official download and Retry actions.
- Added persistent fatal-browser recovery guidance and local playback containment.
- Added permanent C# browser-policy and JavaScript pause-bridge regression tests.
- Retained manual-install distribution and disabled stable automatic-update discovery.

## v1.5.0 — Telegram Desktop sharing

- Added native sharing of local tracks through Telegram Desktop.
- Added an icon-only Now Playing Telegram action with an accessible tooltip.
- Added individual track sharing actions in Library and Queue.
- Kept recipient selection and sending inside Telegram Desktop.
- Preserved original music files and existing personal settings.
- Retained manual-install distribution while automatic-update discovery remains inactive.
## v1.4.0 — Library reliability and interface update

- Improved persistent library indexing and recovery behavior.
- Enhanced folder-tree presentation, incremental updates, live search, and filtering.
- Refined Library header, row, viewport, and progress-indicator layouts.
- Corrected asynchronous library-status updates and overlapping initialization ordering.
- Strengthened startup registration isolation for disposable test profiles.
- Refined visual styling and added updated icon resources.
- Updated application and installer version metadata to v1.4.0.
- Removed redundant recursive installer-directory deletion; verified corrected uninstall in Windows Sandbox.
- Retained manual installer and portable ZIP distribution without an automatic-update discovery manifest.

## v1.3.1 — Stable maintenance release

- Removed obsolete Cadence Classic references from the main window, About dialog, diagnostics, and current-facing docs.
- Replaced developer-facing NAudio playback labels with concise user-facing status text.
- Simplified the About dialog's Updates section while retaining checks, verified installation, and optional developer diagnostics.
- Removed repeated lyrics attribution and unavailable-lyrics messaging, preserving source credit when lyrics are present.
- Reduced repeated library track-count status text while retaining scan progress and errors.
- Kept all v1.3 multi-monitor visualizer and playback behavior; no data migration or auto-update manifest.
## v1.3 — Stable release

- Added fullscreen scope controls: Current Display (default), All Displays, and Selected Display.
- Fullscreen now uses the target monitor bounds rather than the combined virtual desktop.
- Added independent monitor-sized render surfaces for mixed display dimensions and aspect ratios.
- Added keyboard monitor navigation and more reliable fullscreen restoration.
- Incorporated the prior transport/theme unification refinements.
- Updated app, updater, installer and release metadata to v1.3.
- Kept stable auto-update discovery unpublished; release is manual installer/portable delivery.
## v1.2 — Stable release

- Unified transport, Library, Queue, utility, playlist and dialog button styling.
- Improved theme-aware hover, pressed, focused and playback-active states.
- Corrected collapsed Music Library row overflow and compact Queue action-button clipping.
- Added Cadence Studio icon fallback for song-change notifications without valid artwork.
- Matched notification popup transport controls to the main player.
- Updated application, updater and installer version metadata to v1.2.

## v1.1 — Stable release

- Promoted the validated v1.1 development line to the second stable Cadence Studio release.
- Added persistent Windows system-tray/background-player behavior and improved single-instance restoration.
- Added global hardware-media-key support and optional per-user Start with Windows integration.
- Improved equalizer headroom, filter state, and player-volume isolation.
- Refined responsive Now Playing and detached visualizer rendering, including waveform direction and horizon-baseline corrections.
- Preserved the signed-update security foundation: schema-3 authenticated manifests, replay protection, strict signed-package validation, startup-health confirmation, rollback, and staged updater runners.
- Kept automatic update discovery intentionally unpublished for v1.1; stable delivery remains installer/portable manual installation.
- Promoted version/channel metadata to `1.1` / `stable`, corrected installer file metadata to `1.1.0.0`, and made packaged update identity derive its channel from the release version.
- Qualified the stable promotion with 0 build errors, 18 manifest security/replay checks, 56 updater transaction checks, 101 signed security/integration checks, and 57 top-level checks.
- Updated README, release notes, changelog, and refreshed application screenshots for the stable release.

## v1.1-dev.7 — Verified staged updater runner

- Stage and hash-check a transaction-specific updater beside the installation before the application exits, allowing installed updater files to be replaced.
- Bind staged-runner location and inventory to the installation and transaction; reject mismatched identities, unexpected files, and modified copies.
- Keep updater protocol 3, transaction format 2, release verification, startup-health confirmation, and rollback behavior.
- Link the new runner-location helper into signed updater fixtures and advance five release version declarations to dev.7.
- Qualify the Release build with manifest security/replay, transaction, and signed-install regression suites; preserve prior Sandbox artifacts separately.


## v1.1-dev.5 — updater trust, replacement and rollback foundation

- Stage selected ZIP and detached signature; enforce exact names/sizes and both SHA-256 digests.
- Verify pinned ECDSA P-256/SHA-256 DER detached signatures independently in the app and updater.
- Validate signed package identity, reject unsafe archives, retain one verified backup, replace and hash-check files, and roll back replacement failures.
- Keep the dry-run workflow and add isolated signed executable fixtures to the existing harness.
- Production trust anchor intentionally unprovisioned pending owner-generated release key. Startup health remains dev.6.

## v1.1-dev.4 — Separate updater and staging transactions

- Added a separate CadenceStudio.Updater executable with a dry-run-only command contract.
- Added randomized local-app-data staging, strict transaction/path validation, process identity checks and already-exited handling.
- Added transaction state logging, exclusive active leases and conservative abandoned-staging cleanup.
- Added the About-dialog test handoff, including an explicitly synthetic offline test when no update is eligible.
- Included updater build/publish wiring and 37 automated regression checks.
- Preserved discovery behavior. No payload download, signature verification, installed-file replacement or rollback is enabled.
- See docs/UPDATER-TRANSACTIONS.md for exact build/runtime tests and validation limits.

## v1.1-dev.3 — Updater discovery foundation

- Added the Typezer∅ release-manifest revision 2 model and strict manifest validation.
- Added canonical numeric Stable and Development version comparison, including multi-part development versions.
- Added validation for Cadence Studio application identity, Windows platform, architecture, release channel, source metadata, updater protocol compatibility, and Windows rollback policy.
- Added canonical release-asset and detached-signature metadata validation.
- Added a pinned approved HTTPS manifest endpoint with a bounded request timeout and 256 KiB manifest-size limit.
- Added a user-initiated **Check for updates** control to the About dialog.
- Added safe handling for an unpublished development manifest without treating the missing manifest as an application failure.
- Kept dev.3 discovery-only: payload download, staging, signature verification, replacement, health confirmation, and rollback remain reserved for later updater increments.

## v1.1-dev.2 — Global media keys and Windows startup

- Added global Previous, Play/Pause, Stop, and Next hardware-media-key handling while Cadence Studio is visible, minimized, or hidden in the system tray.
- Media-key registration is nonfatal per key: if another application already owns a specific key, Cadence Studio leaves that key alone.
- Added an optional **Start Cadence with Windows** preference, disabled by default.
- Added per-user Windows startup registration under the current user's standard Run key with no administrator requirement.
- Startup registration is synchronized to the currently running Cadence Studio executable so installed-path updates can refresh the launch target.
- Bumped the persisted settings schema to version 12 for the new Windows-startup preference.

## v1.1-dev.1 — Background player lifecycle

- Added a persistent Windows system-tray presence using the Cadence Studio application icon.
- Closing the main window now sends Cadence Studio to the tray by default while playback continues.
- Added optional minimize-to-tray behavior and persistent background-player preferences.
- Added tray playback controls for Previous, Play/Pause, and Next, plus explicit Open and Exit actions.
- Added current-track tray tooltip text.
- Improved single-instance behavior so launching Cadence Studio again restores the existing window instead of showing an already-running dialog.
- Moved WPF shutdown control to an explicit application lifecycle so tray/background playback can remain alive safely.

## v1.0 — Stable release

- Adopted the final Cadence Studio application icon across the executable, installer, About UI, and README branding.
- Prepared the standalone public repository for GitHub Releases by removing tracked release binaries and ignoring generated `release/` and `artifacts/` output.
- Updated public project metadata and enrichment user-agent references for the standalone Cadence Studio repository.
- Promoted the validated v1.0 release candidate to the first stable Cadence Studio release.
- Replaced release-candidate interface badges with **Stable Release**.
- Finalized product versioning, README presentation, release notes, installer metadata, and packaging output for v1.0.
- Preserved the complete validated feature set with no new post-RC functionality.

## v1.0-rc.6 — Final compact Queue and presentation polish

- Increased compact Queue title space and reduced artwork and action-control footprints.
- Reserved stable columns for duration, play, and remove actions.
- Added full file-path tooltips to truncated Queue titles.
- Changed the header subtitle to **Audio Experience**.
- Updated About and workspace stage badges for release-candidate validation.
- Simplified the Settings visual-system banner and removed development-era presentation text.

## v1.0-rc.4 — Documentation and release-history polish

- Rewrote the README around the finished Cadence Studio product rather than the old development narrative.
- Added clear installer, portable, source-build, packaging, user-data, privacy, and project-boundary documentation.
- Reorganized and consolidated the changelog into a single reverse-chronological history.
- Preserved the v1.0 feature freeze and all validated runtime and packaging behavior.

## v1.0-rc.3 — Final interface wording cleanup

- Removed the obsolete Now Playing promotional card from the navigation sidebar.
- Renamed the Settings heading from **Premium visual language** to **Visual Language**.
- Preserved the release-candidate feature freeze and validated packaging workflow.

## v1.0-rc.2 — Release-candidate presentation cleanup

- Replaced development-era interface wording with finished-product language.
- Replaced the `DEV BUILD` badge with `RELEASE CANDIDATE`.
- Removed stale milestone references from the Settings visual-system introduction.
- Preserved all features and release-engineering behavior from rc.1.

## v1.0-rc.1 — First release candidate

- Froze the v1.0 feature set for production validation.
- Added automatic Inno Setup discovery through PATH, standard machine-wide locations, and the standard per-user location.
- Added optional `-InnoCompilerPath` support to the complete release command.
- Added post-build artifact and SHA-256 verification.
- Added the dedicated release-candidate test plan.
- Preserved the approved Music Library alignment and packaging fixes.

## v1.0-dev.10.15.1 — Packaging reliability and global search completion

- Fixed portable packaging by preventing `dotnet publish` console output from contaminating the returned publish-directory path.
- Added publish-directory validation and clearer packaging failures.
- Completed the floating global-search overlay for expanded mode.
- Grouped results by artist, album, track, and genre without shifting the main layout.
- Added exact, prefix, and partial-match ranking, click-to-play results, keyboard navigation, clear behavior, and a no-results state.
- Produced self-contained and framework-dependent portable packages, manifests, release notes, and SHA-256 checksums.
- Added the per-user Inno Setup installer with Start Menu integration and an optional desktop shortcut.

## v1.0-dev.10.14.8 — Music Library action alignment

- Moved Library row actions into a consistent far-right column.
- Prevented long folder names from shifting action controls.
- Preserved nested-folder indentation, readable labels, and compact workspace behavior.

## v1.0-dev.10.14.4 — Shared control and action polish

- Rebuilt the global pill system with cleaner borders, restrained highlights, better padding, and consistent hierarchy.
- Added dedicated utility, primary-action, segmented, status, and selected-state treatments.
- Enlarged compact Library, Queue, and Playlist action icons.
- Improved selected-state contrast and rebalanced crowded action groups.
- Replaced stale milestone version text in the Now Playing workspace.

## v1.0-dev.10.14.1 — Secondary workspace polish

- Polished Playlists, Queue, Settings, About, Keyboard Shortcuts, and metadata dialogs.
- Strengthened card hierarchy, title treatments, row readability, spacing, and theme consistency.
- Refined the single-track and album Metadata Workshop surfaces and review tables.

## v1.0-dev.10.14.0 — Compact Now Playing visualizer balance

- Increased the compact spectrum stage height and pulled it closer to the artwork.
- Added subtle album-art ambience behind the compact Now Playing stage.
- Preserved the expanded Now Playing composition.

## v1.0-dev.10.13.1 — Main-workspace balance

- Tightened compact Now Playing composition and reduced dead space.
- Enlarged the compact visualizer stage.
- Widened Insights and Queue for readability.
- Simplified Library header actions while preserving expanded mode behavior.

## v1.0-dev.10.13.0 — Notification shell refinement

- Removed the remaining accent-colored outer halo from the Now Playing notification.
- Kept a single premium card with a restrained neutral shadow.
- Increased edge and taskbar clearance for all notification corners.

## v1.0-dev.10.12.1 — Notification layout and controls

- Refined the song-change notification layout and removed the doubled-shell appearance.
- Added vector previous, play/pause, and next controls.
- Improved long-title handling, progress contrast, album readability, and taskbar clearance.

## v1.0-dev.10.12.0 — Song-change notifications

- Added theme-aware notifications with artwork, metadata, progress, and playback controls.
- Added configurable duration, screen corner, enable state, and focus suppression.
- Added fade-in/fade-out behavior and click-to-return to Cadence Studio.

## v1.0-dev.10.11.8 — Window Visualizer production polish

- Added smooth preset cross-fades and per-preset visual tuning.
- Added distinct paused and idle presentation.
- Added keyboard preset switching and configurable control auto-hide.
- Added reduced-motion behavior and preserved window geometry and last-used preset.
- Prevented duplicate ambient animation startup.

## v1.0-dev.10.11.6 — Window Visualizer preset suite

- Added Aurora Cascade, Glass Horizon, and Infinite Windows alongside Celestial Resonance.
- Added preset selection in Settings and in the detached visualizer.
- Added remembered preset state and live switching while the window remains open.

## v1.0-dev.10.11.5 — Complete theme isolation

- Fixed theme bleed caused by retained gradient colors from the previously selected theme.
- Rebuilt premium cards, buttons, menus, selections, hover gradients, visualizer palettes, and detached-window chrome on every theme change.
- Ensured all six themes independently own app-wide surfaces and controls.

## v1.0-dev.10.11.3 — Theme-aware visualizer architecture

- Added per-theme seven-band visualizer colors, core glow, atmospheric color, and detached-window styling.
- Unified menus, transport, sliders, Queue, Lyrics, and selected states around dynamic theme resources.

## v1.0-dev.10.11.2 — Premium main window and visualizer foundation

- Rebuilt the main-window composition with a stronger title bar, global search, theme identity, playback status, balanced workspace proportions, and an upgraded player dock.
- Enlarged the Now Playing artwork and typography hierarchy.
- Added the layered spectrum stage, energy line, glow bars, particles, pulse rings, and frequency-zone labels.
- Added the detached Window Visualizer foundation with floating, always-on-top, maximized, fullscreen, remembered placement, and hover controls.
- Rebuilt context menus and visualizer menus with theme-aware premium chrome.

## v1.0-dev.10.9.10 — Global search interaction

- Added grouped Artist, Album, Track, and Genre search results.
- Added result selection, direct playback, relevance ordering, and keyboard entry into the results list.

## v1.0-dev.10.9.9 — Premium Settings and typography system

- Completed the six-theme visual catalog and the Cadence, Precision, and Clear typography profiles.
- Added Standard, Large, and Extra Large text-size options.
- Added stronger accessibility, focus, and readability treatments.

## v1.0-dev.10.9 — Premium visual-language foundation

- Began the full-app move beyond strict minimalism toward a richer, cinematic Cadence identity.
- Added the premium shared-resource layer for cards, navigation, pills, buttons, menus, dropdowns, selections, focus, and hover states.
- Added Obsidian Gold and Aurora Pulse.
- Added persistent visualizer-experience settings and advanced the settings schema while preserving existing user state.

## v1.0-dev.10.8.9 — Album release selector

- Added the MusicBrainz release-candidate selector to Album Metadata Workshop.
- Kept the selected edition locked while release metadata and artwork reloaded.
- Updated album, album artist, year, track total, artwork, and batch preview from the selected release.

## v1.0-dev.10.8.8 — Metadata Workshop suite

- Added safe single-track and full-album metadata workflows.
- Added MusicBrainz release ranking and manual release selection.
- Added editable metadata proposals, local and remote artwork review, and selective field application.
- Added timestamped backups before every write.
- Added post-write readback and verification with per-track success and failure reporting.
- Added selective album writes so bonus tracks and unrelated files can be excluded.
- Replaced native ComboBox chrome with a fully themed release selector and loading state.
- Fixed selected-release application, artwork reload behavior, and official-album ranking.
- Fixed queue artwork prefetch confidence and stale negative cache handling.
- Extended tactile button and pill styling across primary actions, toggles, tabs, and Queue controls.

## v1.0-dev.10.7.4 — Next-track reliability

- Rewired visible Next controls through an explicit click path.
- Hardened next-track selection around restored sessions, missing indices, shuffle, repeat-all, and duplicate queue entries.
- Added diagnostic logging for manual Next requests.

## v1.0-dev.10.7.3 — Artwork transition reliability

- Prevented album-art transitions from retriggering on routine playback snapshots.
- Added byte-array identity and SHA-256 checks so visually identical artwork is not animated repeatedly.
- Preserved intentional crossfades when artwork genuinely changes.

## v1.0-dev.10.7.2 — Eye Candy polish

- Redesigned transport controls, sliders, Queue cards, lyrics surfaces, loading overlays, and empty states.
- Added compact/expanded, artwork, insight-tab, and Queue entrance transitions.
- Connected new motion to Reduce Motion.

## v1.0-dev.10.7.1 — Typography startup fix

- Fixed a startup exception caused by a TwoWay binding against read-only typography display properties.
- Changed active typography summary bindings to OneWay.

## v1.0-dev.10.7 — Typography and accessibility

- Added approved typography profiles and adjustable text sizing.
- Standardized medium, semibold, and bold weights for clarity.
- Improved large-text behavior in Lyrics and Now Playing.

## v1.0-dev.10.6.1 — Dialog chrome fix

- Corrected dialog title-bar, border, button, and theme consistency issues.

## v1.0-dev.10.6 — Reliability, diagnostics, About, and shortcuts

- Added About, diagnostics reporting, log/cache/session shortcuts, and the Keyboard Shortcuts reference.
- Added single-instance handling and stronger session-recovery behavior.
- Improved clean shutdown, offline startup, and unavailable-service handling.

## v1.0-dev.10.5.3 — Expanded Queue polish

- Refined expanded Queue spacing, selected state, action placement, and artwork presentation.

## v1.0-dev.10.5.2 — Expanded stage balance

- Rebalanced the expanded artwork, metadata, visualizer, insights, and Queue proportions.

## v1.0-dev.10.5.1 — Expanded Queue layout

- Added the expanded Queue composition and stronger row hierarchy.

## v1.0-dev.10.5 — Now Playing workspace

- Added compact and expanded Now Playing modes.
- Added artwork-led presentation, queue visibility, lyrics and biography insights, and integrated visualizer space.

## v1.0-dev.10.4 — Core interface polish

- Improved shared cards, controls, navigation, spacing, loading states, and theme consistency across the main application.

## v1.0-dev.10.3 — Queue artwork enrichment

- Added background artwork enrichment for queued tracks with caching and rate limiting.

## v1.0-dev.10.2 — Fast Library startup

- Added the persistent Library index and cached startup path for very large collections.
- Preserved real folder hierarchy and rescanning behavior.

## v1.0-dev.10.1 — Online cover art

- Added Cover Art Archive retrieval, caching, fallback behavior, and offline reuse.

## v1.0-dev.10 — Music enrichment

- Added MusicBrainz matching, LRCLIB lyrics, Wikipedia artist biographies, local caching, and rate-limited background enrichment.

## v1.0-dev.9 — Theme presets and Studio UI polish

- Added the original theme-preset architecture and centralized runtime color application.
- Converted theme-dependent brushes to dynamic resources so open windows update immediately.
- Updated window, sidebar, cards, controls, scrollbars, tooltips, and fallback chrome together.

## v1.0-dev.8.2 — Full-spectrum FFT response

- Fixed bass-only response by analyzing channel energy independently instead of summing stereo samples before FFT.
- Prevented phase cancellation from hiding wide stereo vocals, guitars, synths, and cymbals.
- Reworked logarithmic analysis across approximately 30 Hz to 18 kHz.

## v1.0-dev.8.1 — Visualizer presentation patch

- Fixed immediate switching between 24, 32, and 48 spectrum bars.
- Enlarged and polished the Now Playing visualizer presentation.

## v1.0-dev.8 — Real FFT visualizer

- Added a real 2048-point FFT driven by the post-equalizer playback stream.
- Added density, sensitivity, decay, palette, and persistence controls.

## v1.0-dev.7 — Equalizer and audio processing

- Added the real-time 10-band equalizer, preamp, presets, custom profile, and headroom protection.
