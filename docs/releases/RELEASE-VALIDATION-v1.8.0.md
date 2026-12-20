# Cadence Studio v1.8.0 — Release validation

**Status: local release preparation only.** This record separates acceptance of the implementation from verification of the versioned build. No installer, portable package, deployment, publication or update feed was tested or produced in this phase.

## Versioned build

- Implementation baseline: `049705698c3db52db032c247e3bc30dd7a825835` (accepted cand-07, QS-1).
- Source changes: five version declarations/files and release documentation only. The changelog is embedded in the application. No playback, rendering, browser, preference migration or update logic changed.
- Windows, .NET SDK 8.0.428, net8.0-windows. Restored from the local dependency cache and built `CadenceStudio.sln` in Release from isolated Git source with the approved changes. The validation record itself was added after the build; it is not a build input.
- Build succeeded: 16 project outputs, 0 errors and 211 code-analysis warnings. No test suites or live acceptance sessions were rerun. No claim of a warning-free build or validation of packaged artifacts.
- Native application host and managed application report product 1.8.0 and file version 1.8.0.0. The application assembly is 1.8.0.0. The compiled display version is v1.8.0. The updater reports product 1.8.0; its independent assembly/file version remains 1.0.0.0. The installer source declares 1.8.0.0; no installer was built.
- Product ID `cadence-studio`, channel `stable`, release manifest schema 3, updater protocol 3 and installer identity are unchanged. Embedded changelog verified against source. Automatic update discovery remains unpublished.

## Accepted implementation evidence

The following results belong to cand-07, not a second campaign on the versioned binaries. All 352 source files matched the integration commit after Git line-ending normalization. The accepted 61-file runtime manifest SHA-256 was `b02de7d788161a1fc7cabe261d31bfecedac4fbbf2cf619372e1bcd766465336`. Versioned binaries have a separate identity.

- All 11 offline fidelity checks and eight independent unequal-level cases passed. Both interpretations of the T3 criterion were retained. The same generated material placed 27/27 tones correctly on each path; maximum per-bar difference was 5.8 × 10⁻⁷. The paths share an analyzer, so parity alone does not establish accuracy.
- Local visual onset at 10% stayed within −100 to +45 ms in compact and windowed views at 30, 60 and 120 FPS settings.
- In 323.7 seconds of audible Amazon playback, analysis frames and the monitor’s simulated display showed no qualifying dropout of 100 ms or more. No silent flags in 33,001 packets. This does not resolve the separate reset detector below.
- Windowed rendering at the 60 setting measured 59.9–60.1 updates/s, or 59.6–60.1 with the Amazon page and window. The owner passed Amazon spectrum, local accuracy and sync, compact/immersive operation, themes and customization.

## Owner-accepted exceptions — not passes

| Observation | Evidence and disposition |
|---|---|
| L2 browser synchronization | Generated WebView2 signal: 82.6–111.9 ms behind endpoint loopback, median 86.9 ms vs 45 ms limit. Capture delivery alone was about 54 ms. No microphone measurement. |
| L4b resets | 18 flags vs zero allowed: 15 quiet passages, one track start and two gradual falls in loud music. Cause inconclusive; not confirmed audio dropouts. |
| L5 local CPU | 11.42 vs 10.42% of one core. Ratio 1.096, 95% range 0.92–1.33 spans the 1.20 limit. One candidate launch. No matched Amazon playback comparison; an isolated 21.15% reading with Amazon loaded remains unexplained. |
| Fullscreen | 31.5–33.8 updates/s at the 60 setting, 2560×1440. Bounds not machine-verified. Owner accepted the appearance and smoothness; not a 60 FPS pass. |

## Retained boundaries

Header adoption 13/15 and playlist pilot 11/12 retain three historical baseline-dependent failures. Mute during pause grace was covered offline only. Browser stop showed recovery guidance after sound had already ceased, not during audible playback. Restart Cadence to restore a stopped browser. Local takeover was confirmed by logs, not unobstructed screen evidence. Superseded measurements are excluded from the results. D3 remains frozen; TD-16 remains open.
