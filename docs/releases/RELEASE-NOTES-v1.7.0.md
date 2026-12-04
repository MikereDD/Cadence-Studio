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
