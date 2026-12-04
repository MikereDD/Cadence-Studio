# Cadence Studio v1.7.0 — Release Validation

## Release identity

- Version: 1.7.0
- Channel: stable
- Release title: Settings 2.0 and Amazon Music Notifications
- Target tag: v1.7.0
- Distribution: GitHub Releases only
- Installation: manual
- Stable automatic-update discovery: unpublished
- Qualified development commits: fc519c45e197edd3341d5c9c59376a39e0126e8f,
  5ce58941ab09d6d09b52689c9183b769323073e7
- Development branch: feat/settings-redesign

## Development qualification

- Qualified source manifest: 39/39 entries match the committed source.
- Final regression on the release-preparation source: 12 executable C#
  suites and two JavaScript suites.
- Passing checks: 936.
- Failures: 0.
- Notification-preference and v1.6.0 session compatibility: 323 checks
  using real v1.6.0-authored session fixtures (upgrade, round-trip,
  downgrade, missing and corrupt session handling).
- Independent audit findings remediated and re-qualified before acceptance.

## Live acceptance

Performed on the qualified candidate with a disposable profile.

- Settings 2.0 navigation, About page and typography scaling: PASS.
- Notification placement, duration and focus-safe popups: PASS.
- Local Music and Amazon Music notification sources, independently and
  under the Master switch: PASS.
- Amazon to local and local to Amazon playback hand-off: PASS.
- System-tray hide and restore, retaining the selected Settings page: PASS.
- Production user data unchanged by acceptance testing: PASS.

Checks that depend on human perception were attested by the owner.

## Observations retained for future investigation

- On two occasions during automated acceptance, a single synthetic click
  on a notification switch was followed about one second later by a
  second toggle of the same switch. Both happened while foreground
  ownership was contested. The behaviour was not reproduced in targeted
  repetition and was not observed during owner interaction.
- One Amazon Music popup appeared near the top of the screen instead of
  the configured bottom-right placement. All other popups used the
  configured placement.

## Known limitations

- The equalizer and visualizers process local playback only. Amazon Music
  audio is rendered by the embedded browser and bypasses them. Amazon
  Music equalizer and visualizer support are deferred.
- Custom theme editing is deferred.

## Evidence

Development and release qualification evidence retained on NETZACH:

- Cadence-M716-v1.7.0-Release-20261204
- Cadence-M715c-ManualAcceptance
- M7.15b remediation and M7.14 audit records

Evidence directories are retained outside the public repository.
Browser profiles, authentication state, and private diagnostic data
must not be included in release artifacts.
