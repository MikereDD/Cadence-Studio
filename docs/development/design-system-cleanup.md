# V1.1 dead-style cleanup

## Scope and preserved behaviour

This is visual-foundation maintenance, not V1.2 workspace adoption. The cleanup removes 77 shadowed style
definitions in eight families. It preserves winning definitions, Settings 2.0 compatibility aliases, all six
themes, three typography profiles, text-size settings and existing visualizer styling. It does not change the
AV2 capture, rendering, focus or geometry implementation. No thin font weights are introduced.

| Family | Commit |
|---|---|
| Text | `0da0e3e` |
| Search and player slider | `e7c3a45` |
| Lists and trees | `bac6c04` |
| Cards and panels | `123c7c0` |
| Settings card toggles | `aaef339` |
| Chips and tabs | `7956db0` |
| Transport buttons | `7ec70f6` |
| Pill buttons | `0f0270d` |

The preceding action hierarchy is `344cfc1`; the effective-style snapshot utility is `a2d0dd6`. These commits
remain distinct and are not squashed or recreated.

## Why some earlier definitions remain

WPF resolves an application-level key to the winning merged-dictionary definition, but a live style's
`StaticResource`/`BasedOn` chain can still bind an earlier definition at load time. The conservative liveness
analysis therefore retains these three earlier bases:

| Key | Dictionary |
|---|---|
| `DarkListBoxItemStyle` | `Themes/EyeCandy.xaml` |
| `PillButtonStyle` | `Themes/CadenceUniversal.xaml` |
| `TreeActionButtonStyle` | `Themes/CadenceUniversal.xaml` |

Documented intentional overrides and Settings compatibility aliases are not cleanup targets. The eight-family
scope is not a claim that every remaining style-debt site in the application has been eliminated.

## Evidence model

- The design-system suite has 40 top-level checks, including rendered action-label colour/contrast and layout.
- `--dump-effective-styles <file>` serializes each effective global resource, including expanded `BasedOn`
  chains. The pre-cleanup repeated dumps are deterministic, and every cleanup-family dump is byte-identical:
  **244 keys**, SHA-256 `db9261961b6ac3043fba65b9986ca2ee21c2cc1f29f18b79743b28179de2c999`.
- Each committed export has a gallery. All 2,460 existing images are identical for each cleanup step and for
  `344cfc1` to `0f0270d` as a whole. This is decoded-pixel equivalence, not merely matching file counts.
- New primary/destructive styles have dedicated six-theme enabled/disabled review sheets and rendered-label
  tests; existing-gallery identity alone would not qualify styles that no workspace yet uses.
- Mutation controls are retained for alias purity, action-label colour/contrast and removing a live inherited
  base. A passing snapshot or comparator is not accepted without its relevant negative control.

## Lint ratchet reductions

These are rule totals including each entry's recorded multiplicity, not just the number of JSON entries.
Transparent colours are excluded from the named-colour debt rule.

| Rule | Before cleanup | After cleanup |
|---|---:|---:|
| Duplicate keys | 44 | 13 |
| Font-size literals | 113 | 93 |
| Hex colours | 226 | 110 |
| Named colours | 6 | 4 |
| Native message boxes | 12 | 12 |

Removed sites are removed from the ratchet; surviving identities retain their reviewed categories. This is
not permission to rewrite intentional visualizer/artwork colours or remove fatal-error native fallbacks.

## Content differences and limits

The action-hierarchy changelog bullet changes six Standard-size UpdatesView captures between `667207b` and
`344cfc1`. The existing bullet wraps identically and theme/typography stay unchanged; the added content moves
the following qualification footer below the fixed gallery viewport. The footer remains in CHANGELOG.md.
The raw unexpected-difference receipt is preserved and is not rewritten into a zero-diff result. Final
qualification records any further documentation-only UpdatesView differences separately and path by path.

Offscreen rendering does not exercise hover, press, keyboard-focus interactions, OS chrome, WebView2 or the
full player composition. Trigger structure and state-colour contrast are automated checks, not live-state
pixel proof. V1.2 adoption and separately authorized interactive checks remain future work.

Qualification evidence lives outside the repository under `G:/logs/Cadence-v1.8.0-Phase2/V1/`, with final
status in `Checkpoint-V1-03`. No version promotion, main merge or public release is implied.
