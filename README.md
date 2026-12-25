<p align="center">
  <img src="src/CadenceStudio.App/Assets/cadence-studio-icon-256.png" width="116" alt="Cadence Studio icon">
</p>

<h1 align="center">Cadence Studio</h1>

<p align="center">
  A polished, local-first Windows music player built with C#, WPF, XAML, MVVM, NAudio, and TagLibSharp.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-1.9.0-b8872c" alt="Version 1.9.0">
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-555b66" alt="Windows 10 and 11">
  <img src="https://img.shields.io/badge/.NET-8-555b66" alt=".NET 8">
  <img src="https://img.shields.io/badge/audio-NAudio%202.3.0-555b66" alt="NAudio 2.3.0">
  <img src="https://img.shields.io/badge/metadata-TagLibSharp%202.3.0-555b66" alt="TagLibSharp 2.3.0">
  <img src="https://img.shields.io/badge/UI-WPF%20%2B%20XAML-2d2d2d" alt="WPF and XAML">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache--2.0-b8872c" alt="License: Apache-2.0"></a>
</p>

<p align="center">
  <a href="https://github.com/MikereDD/Cadence-Studio/releases"><strong>GitHub Releases</strong></a>
  ·
  <a href="RELEASE-NOTES.md">Release notes</a>
  ·
  <a href="CHANGELOG.md">Changelog</a>
  ·
  <a href="ROADMAP.md">Roadmap</a>
  ·
  <a href="LICENSE">Apache-2.0 License</a>
</p>

---

## Cadence Studio v1.9.0

Browse your local music by folder, search without losing your place, and listen to both local tracks and Amazon Music through Cadence Studio's shared native Now Playing stage, live spectrum analyzer, bottom playback dock, and Windows system tray controls.

Amazon Music plays through an intact, interactive Microsoft Edge WebView2 workspace with no page restyling or catalog scraping. Optional Amazon Music visualization uses the same spectrum analysis as local playback via browser process loopback. See the [v1.9.0 release notes](docs/releases/RELEASE-NOTES-v1.9.0.md) for features, updater constraints, and known limitations.

**Installer-managed updates (v1.8.1 bridge).** [Release notes and limitations](RELEASE-NOTES.md) · [v1.8.1 validation scope](docs/releases/RELEASE-VALIDATION-v1.8.1.md)

## Screenshots

<p align="center">
  <img src="docs/images/cadence-library.png" width="100%" alt="Cadence Studio Library and Now Playing workspace">
</p>

<p align="center"><em>Library, Now Playing, lyrics, queue, visualizer, and transport controls in one focused workspace.</em></p>

<p align="center">
  <img src="docs/images/cadence-amazonmusic.png" width="100%" alt="Cadence Studio integrated Amazon Music workspace">
</p>

<p align="center"><em>Integrated Amazon Music streaming with coordinated local playback, source-aware media controls, and independent Amazon audio controls.</em></p>

<p align="center">
  <img src="docs/images/cadence-visualizer.png" width="100%" alt="Cadence Studio detached Window Visualizer">
</p>

<p align="center"><em>The detached Window Visualizer with responsive live audio, cinematic presets, and fullscreen support.</em></p>

<p align="center">
  <img src="docs/images/cadence-settings.png" width="100%" alt="Cadence Studio Visual Language and typography settings">
</p>

<p align="center"><em>Visual Language, theme isolation, typography profiles, and independent text sizing.</em></p>

<p align="center">
  <img src="docs/images/cadence-update.png" width="100%" alt="Cadence Studio Updates page with signed update status and changelog">
</p>

<p align="center"><em>Signed, installer-managed updates with the full changelog in Settings → Updates.</em></p>

<p align="center">
  <img src="docs/images/cadence-about.png" width="100%" alt="Cadence Studio About page with version, diagnostics, and credits">
</p>

<p align="center"><em>Version, release status, diagnostics, and third-party credits in Settings → About.</em></p>

## Highlights

### Amazon Music

- Embedded Amazon Music workspace powered by Microsoft Edge WebView2.
- Playback coordination between local audio and Amazon Music.
- Source-aware hardware media keys and system tray controls.
- Independent Amazon Music mute and unmute controls.
- Persistent browser profile and authentication between application launches.
- Restricted browser navigation and disabled unnecessary native bridges.
- Guided recovery when WebView2 Runtime is unavailable or the browser stops unexpectedly.
- Local music playback remains available independently of the embedded browser.

### Playback and library

- Share local audio tracks to Telegram Desktop, with recipient selection and final sending controlled by Telegram.

- Local music-library indexing with real folder hierarchy and fast cached startup.
- NAudio playback with seek, volume, shuffle, repeat, queue management, and clean shutdown.
- Persistent queue, playlists, playback position, workspace, window state, and appearance settings.
- Background playback through the Windows system tray with Open, Exit, Previous, Play/Pause, and Next controls.
- Global hardware-media-key support while Cadence Studio is visible, minimized, or hidden in the tray.
- Optional per-user **Start Cadence with Windows** integration.
- M3U and M3U8 playlist import and export.
- Global Library search across artists, albums, tracks, and genres.

### Audio and visualization

- Real-time 10-band equalizer for local playback with presets, preamp, custom profiles, and headroom protection.
- Player-volume isolation and filter-state improvements introduced during the v1.1 cycle.
- Optional Amazon Music visualization analyzes the embedded browser’s audio, not the entire system mix.
- Full-spectrum FFT visualizers with multiple densities, palettes, response controls, and reduced-motion support.
- Compact and expanded Now Playing workspaces with responsive layout behavior.
- Detached Window Visualizer with **Celestial Resonance**, **Aurora Cascade**, **Glass Horizon**, and **Infinite Windows** presets.
- Configurable fullscreen on the current, all, or a selected display, independently adapted to each monitor.
- Corrected mirrored waveform direction and horizon baseline behavior.
- Song-change notifications with artwork, progress, and playback controls.

### Metadata and enrichment

- Embedded and folder artwork support.
- MusicBrainz matching and Cover Art Archive retrieval.
- LRCLIB lyrics and Wikipedia artist information.
- Single-track and full-album Metadata Workshops.
- Reviewable edits, backups, selective writes, artwork embedding, and post-write verification.

### Visual language and accessibility

- Six isolated themes: **Dark Monochrome**, **OLED Black**, **Graphite**, **Midnight Indigo**, **Obsidian Gold**, and **Aurora Pulse**.
- Three typography profiles: **Cadence**, **Precision**, and **Clear**.
- Standard, Large, and Extra Large text sizing independent of Windows display scaling.
- Built-in About, diagnostics, logs, cache locations, and Keyboard Shortcuts reference.

## Install and run

### Download a release

Use [GitHub Releases](https://github.com/MikereDD/Cadence-Studio/releases) for published binaries. For v1.8.0 and earlier installations, **verify and run the latest Windows x64 Setup manually** once, over the existing installation. Do not use a ZIP. Follow the [verification instructions and recovery notes](RELEASE-NOTES.md). Setup installs per user under `%LOCALAPPDATA%\Programs\Cadence Studio` by default. Portable copies are not eligible for installer-managed updates. From v1.8.1 onward, use Settings → Updates to install compatible releases when they are offered.

### Amazon Music requirements

The optional Amazon Music workspace requires an internet connection,
Microsoft Edge WebView2 Evergreen Runtime, and an eligible Amazon account.

The WebView2 Runtime is separate from the .NET runtime and is not bundled
with the installer or portable packages, including the self-contained
variant.

If WebView2 is unavailable, Cadence provides an official Microsoft
download link and Retry action. Local playback does not require WebView2
or an Amazon account.

Amazon Music availability depends on Amazon's service, region, account,
and subscription requirements.

### Build from source

Requirements:

- Windows 10 or Windows 11
- .NET 8 SDK

```powershell
.\build.ps1 -Run
```

Debug output is written to:

```text
src\CadenceStudio.App\bin\Debug\net8.0-windows\CadenceStudio.exe
```

## Release packaging

These are developer build options, not the v1.8.1 upload list. The bridge is Setup-only. Never publish a legacy ZIP offer for this or a later release.

Create portable packages only:

```powershell
.\packaging\New-Release.ps1 -SkipInstaller
```

Create the complete release set, including the Inno Setup installer:

```powershell
.\packaging\New-Release.ps1
```

The release script detects Inno Setup 6 from PATH, standard machine-wide locations, and the standard per-user location under `%LOCALAPPDATA%`. An explicit compiler path can also be supplied:

```powershell
.\packaging\New-Release.ps1 `
    -InnoCompilerPath "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
```

Generated packages, manifests, release notes, and SHA-256 checksums are written beneath:

```text
artifacts\release\<version>
```

See [Packaging Documentation](docs/PACKAGING.md) for the complete workflow.

## User data and privacy

Cadence Studio is local-first. Its local music functionality requires no account, subscription, telemetry, or mandatory cloud service. Optional online services operate under their respective provider terms and privacy policies.

```text
%LOCALAPPDATA%\CadenceStudio
├── session.json
├── playlists.json
├── cache
│   ├── library-index.json
│   ├── enrichment\<track-hash>.json
│   └── artwork\<musicbrainz-id>-500.jpg
└── logs\cadence-studio.log
```

Online enrichment is optional. Local playback, indexing, playlists,
local metadata, and cached content remain available offline.

The optional Amazon Music workspace connects to Amazon and uses a
persistent WebView2 browser profile under
`%LOCALAPPDATA%\CadenceStudio\browser\amazon-music`.
This profile may contain authentication cookies and browser storage.
Amazon handles account authentication and streaming. Do not distribute
or share the browser profile as part of diagnostics or release packages.

Cadence Studio is an independent application and is not affiliated with
or endorsed by Amazon.

## License

Cadence Studio is licensed under the [Apache License 2.0](LICENSE).

Third-party components and services retain their own licenses and terms. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for details.
## Design principles

Cadence Studio aims for **controlled spectacle rather than clutter**: layered depth, tactile controls, expressive visualizers, strong typography, and clear hierarchy without sacrificing reliability, performance, or accessibility.

Stable releases are quality gates, not schedule targets. v1.1 was promoted only after Release-build qualification, manifest/replay security checks, updater transaction regression tests, signed integration tests, and manual packaged-application validation of the preceding development build.

## Documentation

- [GitHub Releases](https://github.com/MikereDD/Cadence-Studio/releases)
- [Testing Notes](TESTING.md)
- [Architecture](ARCHITECTURE.md)
- [Packaging Documentation](docs/PACKAGING.md)
- [Roadmap](ROADMAP.md)
- [Changelog](CHANGELOG.md)
- [Release Notes](RELEASE-NOTES.md)
- [Third-Party Notices](THIRD-PARTY-NOTICES.md)
- [Apache-2.0 License](LICENSE)

---

<p align="center">
  <strong>Reliable. Functional. Polished. Eye Candy.</strong>
</p>
