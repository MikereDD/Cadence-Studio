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
