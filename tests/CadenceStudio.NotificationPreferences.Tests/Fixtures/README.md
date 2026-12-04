# v1.6.0 session fixtures

| File | Notification switch |
|---|---|
| `v1.6.0-session.enabled.json` | `SongChangePopupEnabled: true` |
| `v1.6.0-session.disabled.json` | `SongChangePopupEnabled: false` |

## Provenance

Both files were written by the real Cadence Studio v1.6.0 application (tag `v1.6.0`, commit `c51ff2a`, Debug build from `git archive v1.6.0`). It ran against a disposable profile seeded with **synthetic** preferences and closed normally, so v1.6.0 loaded, normalised and saved the session itself.

- No personal data: no library roots, queue, track paths or playlist id.
- Sanitisation: the top-level `WindowLeft`/`WindowTop` (the authoring machine's monitor layout) were replaced with `100`/`80`, and line endings were normalised to LF. Every other value is v1.6.0's own output.
- The test suite checks that each fixture's property set matches the v1.6.0 model (`LegacyV160/`), so a fixture that drifts from the v1.6.0 schema fails the suite.
