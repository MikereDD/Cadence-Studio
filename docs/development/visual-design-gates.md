# Visual design gates (V1.1 qualification; V1.4a gate foundation)

Cadence Studio's visual foundation work (V1) is guarded by two gates. Both must pass before any shared
resource, style or theme change is committed.

## 1. In-repository suite: `tests/CadenceStudio.VisualDesign.Tests`

```
dotnet run -c Release --project tests/CadenceStudio.VisualDesign.Tests
dotnet run -c Release --project tests/CadenceStudio.VisualDesign.Tests -- --lint-only
```

The suite loads the real `App.xaml` dictionaries into a generic test `Application` on an STA thread. It
does not start Cadence, read or write a profile, play audio or check for updates. Nothing is shown;
element trees are hosted in windows that never receive a window handle.

### Effective-resource checks

All checks read values the way WPF resolves them (`FindResource`, or rendered elements), not by counting
definitions.

- **Theme switching:** for all six themes, all 27 palette `…Color`/`…Brush` pairs resolve to
  `ThemeManager`'s palette. The ten intentional CadenceUniversal solid overrides stay solid and follow the
  theme. The WPF system brushes (selection, control, window) follow the theme, so native selection never
  turns white.
- **Typography switching:** for all three profiles × three text sizes, the 13 size tokens and three font
  families resolve to `TypographyManager`'s tables.
- **Live consumers:** `DynamicResource` consumers hosted in a `Window` update when the theme, profile or
  text size changes.
- **Resource scopes:** `Apply` never rewrites a window- or view-local resource, and a local override still
  wins in its own scope.
- **Settings 2.0:** `SettingsControls.xaml` defines no theme- or typography-managed key.
- **Resource precedence:**
  - A merged dictionary added after all others redefines a Color, a frozen brush, a size and a font family.
    After `Apply`, every one still resolves to the selected theme, profile and size.
  - The PremiumFoundation gradients beneath the ten CadenceUniversal solid overrides are never rewritten.
  - The managers write managed values to the `Application.Resources` root. `ResourceDictionary.Contains` also
    searches merged dictionaries, so the first match is always the root. WPF resolves the root before any merged
    dictionary.
  - The XAML copies in `Colors.xaml` and `Typography.xaml` are startup defaults. After the first switch they are
    stale but never resolved. Do not remove them, and do not read managed values from a specific dictionary.
- **Contrast:** for every theme, text on window/sidebar/surface/raised/hover/selection is at least 4.5:1,
  on-accent text (`CadenceOnAccentBrush` = Window colour on Accent) is at least 4.5:1, and the accent
  indicator against window/surface is at least 3:1.
  `AccentTextBrush` on `AccentBrush` fails in Obsidian Gold (2.08:1) and Aurora Pulse (1.85:1) (audit V19).
  Those two exceptions are listed explicitly. A separate guard fails if any referenced style renders
  `AccentTextBrush`.
- **Live switch:** every sampled keyed style referenced from XAML or defined by Settings 2.0 (98 hosted
  sample cells in the V1.1 gallery) re-renders on a theme change. Every cell must also change on a text-size change unless it is listed in
  `ScaleIndependentCells` with a reason. The two known non-scaling styles (V24) are listed as defects.
  If a listed style starts scaling, the check fails until its entry is removed.

### Design lint ratchet

The lint scans `src/CadenceStudio.App` XAML and C# for these sites:

- font-size literals
- hex colours
- named colours
- `MessageBox.Show` calls
- duplicate keys across the global dictionaries

Each site is identified by rule, file and normalised source line, with its multiplicity. It is not an
aggregate count.

- `design-lint-baseline.json` lists every pre-existing site with a documented category:
  - `visualizer-art`
  - `artwork-presentation`
  - `depth-effect`
  - `icon-art`
  - `shadowed-style`
  - `styling-debt`
  - `theme-swatch-debt`
  - `native-dialog-debt`
  - `fatal-fallback`
  - `intentional-override`
  - `duplicate-debt`
- **New site:** a site that is not in the baseline fails, even if another site was removed in the same
  change.
- **Fixed site:** a baselined site that disappears also fails until it is removed from the baseline, so the
  baseline only shrinks.
- **Zero tolerance (never baselined):**
  - thin font weights (Thin, ExtraLight, Light, SemiLight)
  - `StaticResource` references to theme- or typography-managed keys
  - local copies of managed keys
  - duplicates of a managed key other than the ten documented CadenceUniversal overrides

No view currently overrides a managed key locally. A future deliberate local override must be added to the
lint as a documented exception in the same change. The resource-scope check already guarantees that
`Apply` leaves such overrides alone.

The categories mark intentional visualizer colours, artwork presentation and fixed geometry. They are not
debt to restyle away, and no unrelated visual change should be made just to shrink the baseline.

`--update-lint-baseline` rewrites the file from the current source. Existing categories are kept; new
sites are written as `unreviewed`, which the suite rejects until a reviewer assigns a category.

`--dump-effective-resources <file>` writes the effective value of every managed key for all
6 × 3 × 3 combinations. This is before/after evidence for any resolution change.

## 2. External pixel gallery

The golden gallery for `f2b85c7` covers:

- every referenced style in every theme × text size
- Settings, About, Updates and three dialogs
- live-switch captures

In total, 2,100 images are compared. Contact sheets are excluded.

It lives outside the repository under the V1 qualification evidence folder, with:

- `tools/render_candidate.sh <commit> <name>`: renders an exact `git archive` export of a commit with an
  isolated build directory.
- `tools/compare_gallery.py <golden> <candidate> --expect <list>`: compares the decoded RGBA bytes of each
  image. It fails on any difference not listed in the expectations file, and on any listed path that did not
  change. `Image.getbbox()` is not used on its own, because for RGBA images it only checks alpha.

Shared resource changes that must preserve appearance (Settings 2.0 aliases, dead-duplicate removal) need
an empty expectations list. Intended visual changes are listed path by path and reviewed in the diff
images.

## V1.1 action and cleanup qualification

The action hierarchy adds tests for semantic theme tokens, enabled-state contrast, layout identity across
three typography profiles and three text sizes, non-layout focus-ring structure, and actual rendered label
foreground/pixels. See [design system](design-system.md). Rendered plain-string and access-key content need
coverage: setting Button.Foreground alone does not override an application-level implicit TextBlock style.

```
dotnet run -c Release --project tests/CadenceStudio.VisualDesign.Tests -- --dump-effective-styles <file>
```

This 244-key snapshot expands the effective resource values and BasedOn chains. Repeated baseline dumps
must be byte-identical before using it to justify removing a shadowed definition. Each cleanup-family dump
must equal that baseline; a live-base removal mutant must differ. All eight accepted family snapshots are
identical. The primary/destructive styles remain unadopted, so their dedicated six-theme action sheets and
rendered-label tests supplement rather than replace the existing gallery.

The V1.1 existing-image gallery contains **2,460 images** (the prior 2,100 plus 360 neutral-style cells).
Each cleanup step and the complete `344cfc1` to `0f0270d` range have zero pixel differences. Contact sheets
and newly generated diff images are not counted as acceptance images. Six Standard UpdatesView captures
changed at the action commit because of its new changelog bullet. Those content changes, including the
following footer moving below the fixed-height crop, are recorded separately; the raw failing comparison
is preserved. Final candidate comparisons require explicit path-specific content expectations and reject
stale expectations.

The ratchet totals after cleanup are duplicate keys 13, font-size literals 93, hex colours 110, named colours
4 and native message boxes 12. These totals use entry multiplicities; they are not JSON entry counts or the
external audit's count of every global dictionary collision. See [cleanup notes](design-system-cleanup.md).

Final qualification uses an exact committed export, the complete console/bridge/Python matrix, Release and
Debug builds, the final gallery comparison and independent review including the action commit. Keep all
source/artifact manifests, command exit records and negative controls outside the repository. Do not stage
`scripts/__pycache__/`. Preserve earlier evidence and do not begin V1.2 adoption before owner review.

The gallery is representative, not exhaustive. `RenderTargetBitmap` does not capture hover or press
states, window chrome, WebView2 content or the MainWindow composition. Those surfaces need separately
approved, isolated desktop checks.
