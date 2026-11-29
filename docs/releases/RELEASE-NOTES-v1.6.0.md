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
